using System.Net;
using System.Security.Claims;

namespace RedCompute.App.Services.Nodes;

internal sealed partial class ControllerRemoteSessions
{
    private static readonly TimeSpan ScratchRetryInterval = TimeSpan.FromMinutes(5);
    private DateTimeOffset ScratchNow => (time ?? TimeProvider.System).GetUtcNow();

    private async Task EnsureScratchNotFinalizedAsync(string id, CancellationToken ct)
    {
        if (await queue.ReadScratchRetirementAsync(id, ct) is not null)
            throw new ControllerRemoteSessionException(409, "scratch_finalization_started");
    }

    internal async Task<ControllerScratchRetirementState> FinalizeScratchAsync(ClaimsPrincipal caller, string id,
        long generation, string key, int retentionHours, SessionTranscriptPipeline transcript, CancellationToken ct)
    {
        var (_, binding) = await ReadOwnedAsync(caller, id, ct);
        if (generation != binding.Scope.Generation || binding.ActivationPending)
            throw new ControllerRemoteSessionException(409, "binding_changed");
        if (!Identifier(key) || retentionHours is < 1 or > 2160)
            throw new ControllerRemoteSessionException(422, "invalid_scratch_retirement");
        if (scratchPin is null || retireScratch is null)
            throw new ControllerRemoteSessionException(503, "scratch_finalization_unavailable");
        if (await queue.ReadScratchRetirementAsync(id, ct) is { } existing)
        {
            if (existing.Request.RequestId != key || existing.Request.RetentionHours != retentionHours || !existing.Request.Matches(binding))
                throw new ControllerRemoteSessionException(409, "scratch_finalization_conflict");
            return existing;
        }

        var pin = scratchPin(binding.Scope);
        if (await queue.GetHeadAsync(id, ct) is not null)
            throw new ControllerRemoteSessionException(409, "scratch_binding_has_pending_input");
        var replay = await PollTranscriptAsync(caller, id, transcript, ct);
        if (!replay.CaughtUp)
            replay = await PollTranscriptAsync(caller, id, transcript, ct);
        if (!replay.CaughtUp)
            throw new ControllerRemoteSessionException(409, "scratch_transcript_not_settled");

        var request = new ControllerScratchRetirement(binding.Scope, binding.Thread.RuntimeSessionId,
            binding.Thread.NativeThreadId, pin, key, retentionHours);
        var retryAt = ScratchNow;
        var state = new ControllerScratchRetirementState(request, retryAt, false, false);
        await queue.ReserveScratchRetirementAsync(request, retryAt, ct);
        return await IssueScratchRetirementAsync(state, ct);
    }

    internal async Task RetryScratchRetirementAsync(string id, CancellationToken ct)
    {
        var state = await queue.ReadScratchRetirementAsync(id, ct);
        if (retireScratch is null || state?.RetryAt is not { } due || due > ScratchNow)
            return;
        await IssueScratchRetirementAsync(state, ct);
    }

    private async Task<ControllerScratchRetirementState> IssueScratchRetirementAsync(ControllerScratchRetirementState state,
        CancellationToken ct)
    {
        var request = state.Request;
        // Keep the barrier on lost replies. Only a definitive pre-fence worker refusal may release it.
        var claimed = state with { RetryAt = ScratchNow.Add(ScratchRetryInterval) };
        if (!await queue.UpdateScratchRetirementAsync(state, claimed, ct))
            return await queue.ReadScratchRetirementAsync(request.Scope.LogicalSessionId, ct)
                ?? throw new ControllerRemoteSessionException(409, "scratch_finalization_released");
        if (!request.Matches((await queue.ReadBindingSnapshotAsync(request.Scope.LogicalSessionId, ct))?.Active.Native.Remote))
            throw new ControllerRemoteSessionException(409, "binding_changed");
        var (status, body) = await retireScratch!(request, ct);
        if (status is not (HttpStatusCode.OK or HttpStatusCode.Accepted))
        {
            var code = Read<RuntimeError>(body)?.Code ?? "invalid_remote_runtime_reply";
            if (!state.Confirmed && status == HttpStatusCode.Conflict
                && code is "scratch_binding_not_terminal" or "scratch_allocation_unproven")
                await queue.ReleaseUnconfirmedScratchRetirementAsync(claimed, CancellationToken.None);
            throw new ControllerRemoteSessionException((int)status, code);
        }
        if (Read<ScratchRetirementReply>(body)?.Expired is not { } expired || expired != (status == HttpStatusCode.OK))
            throw new ControllerRemoteSessionException(502, "invalid_scratch_retirement_receipt");
        var result = claimed with
        {
            RetryAt = expired ? null : state.Confirmed ? claimed.RetryAt : ScratchNow.AddHours(request.RetentionHours),
            Confirmed = true,
            Expired = expired,
        };
        if (await queue.UpdateScratchRetirementAsync(claimed, result, CancellationToken.None)) return result;
        return await queue.ReadScratchRetirementAsync(request.Scope.LogicalSessionId, ct)
            ?? throw new ControllerRemoteSessionException(409, "scratch_finalization_released");
    }

    private sealed record ScratchRetirementReply(bool? Expired);
}
