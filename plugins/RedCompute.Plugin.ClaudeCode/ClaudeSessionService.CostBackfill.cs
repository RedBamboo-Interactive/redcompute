using RedCompute.Core.Sessions;
using RedCompute.PluginSdk.Hosting;

namespace RedCompute.Plugin.ClaudeCode;

public partial class ClaudeSessionService
{
    internal sealed record CostBackfillResult(int Raised, int Checked, int WithoutTranscript, int WithoutPricing, double AddedUsd);

    /// <summary>How long after the suite mirror is installed the backfill starts: the model pricing loads first.</summary>
    internal TimeSpan CostBackfillDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Runs <see cref="BackfillCostsFromTranscripts"/> once in the background after startup. The marker
    /// file records that it ran, so a later boot does nothing.
    /// </summary>
    internal void ScheduleCostBackfill(string markerPath) => _whenMirrorInstalled(() => _ = Task.Run(async () =>
    {
        await Task.Delay(CostBackfillDelay);
        try { BackfillCostsFromTranscripts(markerPath); }
        catch (Exception ex) { _log($"[Claude] Cost backfill failed: {ex.Message}", null); }
    }));

    /// <summary>
    /// Raises the stored cost of each session whose CLI transcripts price higher
    /// (<see cref="ClaudeTranscriptCost"/>); never lowers one. Before 810f238 every CLI restart replaced
    /// the cost with the new process's total, so older sessions lost what they spent before their last
    /// restart. Idempotent: a cost already raised is not lower than its transcript. Only the transcript
    /// of the session's current CLI id (and its subagents') is found: one written under an earlier id
    /// is not counted. A session without a transcript or without model pricing is skipped, and the
    /// read-time token floor stays its fallback. Returns null when <paramref name="markerPath"/> says
    /// it already ran, and when the session host offers no files (a remote node) it logs and does nothing;
    /// the marker is written unless no session could be priced (pricing not loaded yet).
    /// </summary>
    internal CostBackfillResult? BackfillCostsFromTranscripts(string? markerPath = null)
    {
        try { return Backfill(markerPath); }
        catch (RemoteOperationNotAllowedException ex)
        {
            // A host that offers no files (a remote Leaf Node's) has no transcripts to read from here.
            _log($"[Claude] Cost backfill skipped: {ex.Message}", null);
            return null;
        }
    }

    private CostBackfillResult? Backfill(string? markerPath)
    {
        if (markerPath is not null && _host.Files.FileExists(_host.Path(markerPath))) return null;
        int raised = 0, priced = 0, withoutTranscript = 0, withoutPricing = 0;
        var added = 0d;
        foreach (var record in _sessionStore.GetRecentSessions([], int.MaxValue, includeDismissed: true))
        {
            if (string.IsNullOrEmpty(record.ClaudeSessionId) || string.IsNullOrEmpty(record.ProjectPath)) continue;
            if (record.Model is not { Length: > 0 } model || _qualityModes.GetModelPricing(BareModel(model)) is not { } rates)
            {
                withoutPricing++;
                continue;
            }
            priced++;
            try
            {
                if (TranscriptCost(record, rates) is not { } cost)
                {
                    withoutTranscript++;
                    continue;
                }
                if (RaiseCost(record.Id, cost) is { } previous)
                {
                    raised++;
                    added += cost - previous;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                           or InvalidOperationException)
            {
                withoutTranscript++;
                _log($"[Claude] Cost backfill: session {record.Id}'s transcript could not be read: {ex.Message}", null);
            }
        }
        _log($"[Claude] Cost backfill: raised {raised} of {priced} priced session(s) from their transcripts (+${added:0.00}); "
             + $"{withoutTranscript} without a transcript, {withoutPricing} without model pricing", null);
        if (markerPath is not null && (priced > 0 || withoutPricing == 0))
            _host.Files.ReplaceAtomically(_host.Path(markerPath), DateTimeOffset.UtcNow.ToString("O"));
        return new(raised, priced, withoutTranscript, withoutPricing, added);
    }

    // The CLI's 1M-context suffix ("claude-opus-4-6[1m]") is not part of the model id the pricing knows.
    private static string BareModel(string model) => model.IndexOf('[') is > 0 and var i ? model[..i] : model;

    private double? TranscriptCost(ClaudeSessionRecord record, ModelTokenPricing sessionRates)
    {
        var transcript = ClaudeTranscriptPaths.FindTranscript(_host, record.ProjectPath, record.ClaudeSessionId!,
            ProjectsRootOverride);
        if (transcript is null) return null;
        var files = new List<string> { transcript };
        // The CLI writes each subagent's replies to <session id>/subagents/agent-*.jsonl.
        var subagents = _host.PathRules.Combine(transcript[..^".jsonl".Length], "subagents");
        if (_host.Files.DirectoryExists(_host.Path(subagents)))
            files.AddRange(_host.Files.EnumerateFiles(_host.Path(subagents), "*.jsonl", SearchOption.TopDirectoryOnly)
                .Select(file => file.Value));
        return ClaudeTranscriptCost.Compute(files.Select(file => _host.Files.ReadLines(_host.Path(file))),
            model => _qualityModes.GetModelPricing(BareModel(model)), sessionRates);
    }

    /// <summary>
    /// Persists <paramref name="cost"/> when it is above the session's cost, through the path every cost
    /// takes (the store, which publishes the RedLeaf mirror). Returns the cost it replaced, or null when
    /// nothing changed. A live session is raised in memory too, or its next save would put the old cost
    /// back; its process keeps adding only its growth on top.
    /// </summary>
    private double? RaiseCost(string sessionId, double cost)
    {
        if (_sessions.TryGetValue(sessionId, out var live))
        {
            var current = live.Info.CostUsd;
            if (current >= cost) return null;
            live.Info.CostUsd = cost;
            PersistSessionRecord(live.Info);
            return current ?? 0;
        }
        if (_sessionStore.FindSession(sessionId) is not { } record || record.CostUsd >= cost) return null;
        var previous = record.CostUsd ?? 0;
        record.CostUsd = cost;
        _sessionStore.SaveSession(record);
        return previous;
    }
}
