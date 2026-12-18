namespace RedCompute.Plugin.ClaudeCode;

/// <summary>
/// A Claude session's API-equivalent cost across all of its CLI processes.
/// </summary>
/// <remarks>
/// The CLI's <c>total_cost_usd</c> is the running total of the process that writes it: it grows
/// from one result to the next and starts again at zero in every new process (the
/// claude-background run4 fixture: process A ends at 0.00406, resumed process B reports 0, 0,
/// then 0.00067). Taken as is, the session's cost fell back to the latest process's spend at
/// every resume. The session keeps its whole cost (persisted as <c>CostUsd</c>) and the last total
/// of the current process, and adds only the growth.
/// </remarks>
internal static class ClaudeSessionCost
{
    /// <summary>
    /// The session's cost after a result that reported <paramref name="processTotal"/>, and the
    /// process total to compare the next result with.
    /// </summary>
    /// <param name="sessionCost">The session's cost so far (all earlier processes, and this one
    /// up to <paramref name="processSeen"/>).</param>
    /// <param name="processSeen">The last total this process reported; 0 for a new process.</param>
    /// <param name="processTotal">The total the result reports.</param>
    public static (double? SessionCost, double ProcessSeen) Accumulate(
        double? sessionCost, double processSeen, double processTotal)
    {
        if (!double.IsFinite(processTotal) || processTotal < 0)
            return (sessionCost, processSeen);
        // A total below the last one means the CLI's counter started again inside the process:
        // everything it reports now is new.
        var growth = processTotal >= processSeen ? processTotal - processSeen : processTotal;
        return ((sessionCost ?? 0) + growth, processTotal);
    }
}
