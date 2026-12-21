using System.Text.Json;
using RedCompute.Plugin.VoicePipeline;
using RedCompute.PluginSdk;
using Xunit;
using static RedCompute.App.Tests.VoicePipeline.VoicePipelineTestKit;

namespace RedCompute.App.Tests.VoicePipeline;

/// <summary>The fast reply knows what time it is and how old the seeded history is (Trial 1: the voice layer's clock).</summary>
[Collection("VoicePipeline")]
public sealed class VoiceClockTests
{
    private static readonly TimeZoneInfo Zurich = TimeZoneInfo.FindSystemTimeZoneById("Europe/Zurich");

    private sealed class ZonedClock(DateTimeOffset start) : TimeProvider
    {
        private readonly ManualClock _inner = new(start);
        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();
        public override long GetTimestamp() => _inner.GetTimestamp();
        public override long TimestampFrequency => _inner.TimestampFrequency;
        public override TimeZoneInfo LocalTimeZone => Zurich;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => _inner.CreateTimer(callback, state, dueTime, period);
        public void Advance(TimeSpan by) => _inner.Advance(by);
    }

    private static readonly DateTimeOffset CallStart = new(2026, 12, 21, 19, 16, 45, TimeSpan.Zero); // 20:16 Zurich

    private static async Task<(string System, IReadOnlyList<VoiceHistoryMessage> Messages)> TurnAsync(
        PipelineConversation conversation, FakeCalls calls, string text = "How is it going?")
    {
        IReadOnlyList<VoiceHistoryMessage>? seen = null;
        calls.Decide = (messages, _) => { seen = messages; return Task.FromResult<VoiceConversationDecision?>(null); };
        await conversation.ChooseAsync(text, 0, CancellationToken.None);
        return (calls.SystemPrompts[^1], seen!);
    }

    private static PipelineConversation Make(FakeCalls calls, ZonedClock clock, DateTimeOffset? endedAt,
        IReadOnlyList<VoiceHistoryMessage>? history = null)
        => new(calls, new VoiceSessionCreateRequest("vs_test", "offer", "pipeline", "tts-test/Serena", "Be Nova.", null!, history)
        {
            CallAuthorization = new FakeAuthorization(),
            ParallelConversation = true,
            TalkHistoryEndedAt = endedAt,
        }, VoicePipelineSettings.From(Config()), null, clock);

    [Fact]
    public async Task The_clock_is_fresh_each_turn()
    {
        var calls = new FakeCalls();
        var clock = new ZonedClock(CallStart);
        await using var conversation = Make(calls, clock, CallStart.AddMinutes(-100).AddSeconds(-22));
        var (first, _) = await TurnAsync(conversation, calls);
        clock.Advance(TimeSpan.FromMinutes(7));
        var (second, _) = await TurnAsync(conversation, calls);
        Assert.Contains("Now: Monday 21 December 2026, 20:16 (local time). This call started at 20:16. "
            + "The discussion before this call ended at 18:36, 1 h 40 min earlier.", first);
        Assert.Contains("Now: Monday 21 December 2026, 20:23 (local time). This call started at 20:16. "
            + "The discussion before this call ended at 18:36, 1 h 40 min earlier.", second);
        Assert.Contains("Everything before this call is 1 h 40 min old. Treat it as the past: what the person said they were about "
            + "to do has most likely happened since. Never talk about it as if it were happening now; ask how it went, or leave it.", second);
        Assert.DoesNotContain("Europe/", second);
    }

    [Theory]
    [InlineData(20, "moments")]
    [InlineData(300, "5 min")]
    [InlineData(6_000, "1 h 40 min")]
    [InlineData(7_200, "2 h")]
    [InlineData(86_400, "1 day")]
    [InlineData(86_400 + 21 * 3_600 + 600, "1 day 21 h")]
    [InlineData(3 * 86_400, "3 days")]
    public void Gaps_are_formatted_for_speech(int seconds, string expected)
        => Assert.Equal(expected, PipelineConversation.FormatGap(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public async Task A_gap_over_a_day_names_the_date_and_time_of_the_last_turn()
    {
        var calls = new FakeCalls();
        var clock = new ZonedClock(CallStart);
        // Saturday 19 December 22:37 Zurich = 21:37 UTC; call at Monday 20:16 Zurich: 1 day 21 h 39 min.
        await using var conversation = Make(calls, clock, new(2026, 12, 19, 21, 37, 0, TimeSpan.Zero));
        var (system, _) = await TurnAsync(conversation, calls);
        Assert.Contains("ended on Saturday 19 December at 22:37, 1 day 21 h earlier.", system);
    }

    [Fact]
    public async Task A_gap_that_crosses_midnight_names_the_date()
    {
        var calls = new FakeCalls();
        var clock = new ZonedClock(new(2026, 12, 21, 0, 10, 0, TimeSpan.Zero)); // 01:10 Zurich
        await using var conversation = Make(calls, clock, new(2026, 12, 20, 22, 50, 0, TimeSpan.Zero)); // 23:50 Zurich
        var (system, _) = await TurnAsync(conversation, calls);
        Assert.Contains("ended on Sunday 20 December at 23:50, 1 h 20 min earlier.", system);
    }

    [Fact]
    public async Task Seconds_apart_reads_as_moments_earlier()
    {
        var calls = new FakeCalls();
        await using var conversation = Make(calls, new(CallStart), CallStart.AddSeconds(-20));
        var (system, _) = await TurnAsync(conversation, calls);
        Assert.Contains("ended at 20:16, moments earlier.", system);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_a_usable_end_time_there_is_no_gap_sentence(bool future)
    {
        var calls = new FakeCalls();
        await using var conversation = Make(calls, new(CallStart), future ? CallStart.AddMinutes(5) : null);
        var (system, _) = await TurnAsync(conversation, calls);
        Assert.Contains("Now: Monday 21 December 2026, 20:16 (local time). This call started at 20:16.", system);
        Assert.DoesNotContain("The discussion before this call ended", system);
    }

    private const string MildRule = "Activities mentioned in earlier turns may already be over. Do not assume they are still happening.";
    private static readonly VoiceHistoryMessage[] Seed =
    [
        new("user", "Thank you, Nova. I'm going to start cooking."),
        new("assistant", "Hope cooking feels easier than wrestling that tree."),
    ];

    [Fact]
    public async Task An_old_history_gets_one_boundary_marker_between_the_seed_and_the_first_call_turn()
    {
        var calls = new FakeCalls();
        await using var conversation = Make(calls, new(CallStart), CallStart.AddMinutes(-100).AddSeconds(-22), Seed);
        conversation.Remember("user", "Hello Nova.");
        var (system, messages) = await TurnAsync(conversation, calls);
        Assert.Equal(
        [
            "Thank you, Nova. I'm going to start cooking.",
            "Hope cooking feels easier than wrestling that tree.",
            "[Earlier conversation above, last message at 18:36. This voice call started at 20:16, 1 h 40 min later.]",
            "Hello Nova.",
            "How is it going?",
        ], messages.Select(m => m.Content));
        Assert.Equal("user", messages[2].Role);
        Assert.DoesNotContain(MildRule, system);
    }

    [Fact]
    public async Task The_marker_names_the_date_when_the_history_is_from_another_day()
    {
        var calls = new FakeCalls();
        await using var conversation = Make(calls, new(CallStart), new(2026, 12, 19, 21, 37, 0, TimeSpan.Zero), Seed);
        var (_, messages) = await TurnAsync(conversation, calls);
        Assert.Equal("[Earlier conversation above, last message on Saturday 19 December at 22:37. This voice call started at 20:16, 1 day 21 h later.]",
            messages[2].Content);
    }

    [Theory]
    [InlineData(14)]
    [InlineData(-1)] // no end time
    public async Task A_recent_or_unknown_history_has_no_marker_and_keeps_the_mild_rule(int minutes)
    {
        var calls = new FakeCalls();
        await using var conversation = Make(calls, new(CallStart), minutes < 0 ? null : CallStart.AddMinutes(-minutes), Seed);
        var (system, messages) = await TurnAsync(conversation, calls);
        Assert.Equal(3, messages.Count);
        Assert.DoesNotContain(messages, m => m.Content.StartsWith("[Earlier conversation", StringComparison.Ordinal));
        Assert.Contains(MildRule, system);
        Assert.DoesNotContain("old. Treat it as the past", system);
    }

    [Fact]
    public async Task The_marker_is_not_work_context_nor_the_prior_recap_turn()
    {
        var calls = new FakeCalls();
        IReadOnlyList<VoiceHistoryMessage>? classified = null;
        calls.Decide = (messages, _) => { classified = messages; return Task.FromResult<VoiceConversationDecision?>(null); };
        await using var conversation = Make(calls, new(CallStart), CallStart.AddHours(-2), Seed);
        await conversation.ChooseWorkAsync(["Check the weather."], null, CancellationToken.None);
        Assert.NotNull(classified);
        Assert.DoesNotContain(classified!, m => m.Content.StartsWith("[Earlier conversation", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"talkHistoryEndedAt":"2026-12-21T17:36:23.0000000+00:00"}""", "2026-12-21T17:36:23.0000000+00:00")]
    [InlineData("""{"talkHistoryEndedAt":"2026-12-21T18:36:23+01:00"}""", "2026-12-21T17:36:23.0000000+00:00")]
    [InlineData("""{"talkHistoryEndedAt":"yesterday evening"}""", null)]
    [InlineData("""{"talkHistoryEndedAt":12}""", null)]
    [InlineData("""{"talkHistoryEndedAt":null}""", null)]
    [InlineData("""{}""", null)]
    public void The_endpoint_parses_the_field_or_treats_it_as_absent(string json, string? expected)
    {
        using var document = JsonDocument.Parse(json);
        var parsed = RedCompute.App.Api.Endpoints.VoiceSessionEndpoints.HistoryEndedAt(document.RootElement);
        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected), parsed);
    }

    /// <summary>Writes the exact fast-reply prompt of the 21 Dec 2026 call so it can be replayed against the live fast model.</summary>
    [Fact]
    public async Task The_20_16_call_fixture_is_written_for_replay()
    {
        var calls = new FakeCalls();
        var clock = new ZonedClock(CallStart);
        IReadOnlyList<VoiceHistoryMessage> history =
        [
            new("user", "Thank you, Nova. I'm going to start cooking."),
            new("assistant", "Hope cooking feels easier than wrestling that tree."),
        ];
        await using var conversation = Make(calls, clock, new(2026, 12, 21, 17, 36, 23, TimeSpan.Zero), history);
        var (system, messages) = await TurnAsync(conversation, calls);
        Assert.Equal(4, messages.Count);
        Assert.StartsWith("[Earlier conversation above, last message at 18:36.", messages[2].Content);
        var directory = Path.Combine(AppContext.BaseDirectory, "voice-clock-fixture");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "fast-reply-2026-12-21T2016.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            system,
            messages = messages.Select(m => new { role = m.Role, content = m.Content }),
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Contains("ended at 18:36, 1 h 40 min earlier.", system);
        Console.WriteLine("FIXTURE " + path);
    }
}
