using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using RedCompute.Plugin.VoicePipeline;
using RedCompute.PluginSdk;
using Xunit;
using static RedCompute.App.Tests.VoicePipeline.VoicePipelineTestKit;

namespace RedCompute.App.Tests.VoicePipeline;

[Collection("VoicePipeline")]
public sealed class RoomVoiceMediaTests
{
    [Fact(Timeout = 30_000)]
    public async Task Two_turns_from_room_media_use_the_regular_voice_session_and_return_pcm()
    {
        var calls = new FakeCalls();
        var events = new EventLog();
        var provider = NewProvider(Config(), _ => { }, calls, _ => throw new InvalidOperationException("Room requested a device peer."));
        await provider.StartAsync();
        var session = await provider.CreateVoiceSessionAsync(Request() with { OfferSdp = "", RoomAgentName = "Nova" }, events.Sink, default);
        using var socket = new MediaSocket();
        var media = provider.RunRoomMediaAsync(session.ProviderSessionId, socket, default);
        try
        {
            await events.WaitForType("session.started");
            socket.Send(new { type = "roster", participants = new[] { new { key = "caller", name = "Caller" } } });
            var ids = new List<string>();
            for (var turn = 0; turn < 2; turn++)
            {
                await FeedTurnAsync(socket);
                var delegation = await events.WaitAsync(item => item.Type == "session.delegation.created"
                    && item.DelegationId is { } id && !ids.Contains(id));
                ids.Add(delegation.DelegationId!);
                await provider.SendDelegationUpdateAsync(session.ProviderSessionId, delegation.DelegationId!,
                    Update($"answer-{turn}", "commentary", $"I heard turn {turn + 1}."), default);
                await events.WaitAsync(item => item.Type == "session.output_transcript.delta"
                    && item.DelegationId == delegation.DelegationId);
            }
            var turns = events.Of("session.input_transcript.delta");
            Assert.Equal(2, turns.Length);
            Assert.All(turns, turn => Assert.Equal(new VoiceProviderSpeaker("caller", "Caller"), turn.Speaker));
            Assert.Equal(2, turns.Select(turn => turn.UtteranceId).Distinct().Count());
            Assert.True(await UntilAsync(() => socket.Output.Count(item => item.Type == WebSocketMessageType.Binary) >= 20));
            Assert.All(socket.Output.Where(item => item.Type == WebSocketMessageType.Binary),
                item => Assert.Equal(1920, item.Bytes.Length));
            Assert.Contains(socket.Output, item => item.Type == WebSocketMessageType.Binary && item.Bytes.Any(b => b != 0));
        }
        finally
        {
            await provider.CloseVoiceSessionAsync(session.ProviderSessionId, default);
            Assert.True(await media);
        }
    }

    internal static async Task FeedTurnAsync(MediaSocket socket)
    {
        var voiced = new byte[640];
        for (var i = 0; i < 320; i++) System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(voiced.AsSpan(i * 2), 6000);
        var silence = new byte[640];
        for (var i = 0; i < 65; i++)
        {
            socket.Send(new { type = "audio", speaker = "caller", pcm = i < 20 ? voiced : silence });
            if (i % 20 == 19) await Task.Delay(5);
        }
    }

    internal sealed class MediaSocket : WebSocket
    {
        private readonly Channel<byte[]> _input = Channel.CreateUnbounded<byte[]>();
        public ConcurrentQueue<(WebSocketMessageType Type, byte[] Bytes)> Output { get; } = new();
        public override WebSocketState State => WebSocketState.Open;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;
        public void Send<T>(T data) => _input.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(data));

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var bytes = await _input.Reader.ReadAsync(cancellationToken);
            bytes.CopyTo(buffer.AsSpan());
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
            bool endOfMessage, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Output.Enqueue((messageType, buffer.ToArray()));
            return Task.CompletedTask;
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public override void Abort() => _input.Writer.TryComplete();
        public override void Dispose() => _input.Writer.TryComplete();
    }
}
