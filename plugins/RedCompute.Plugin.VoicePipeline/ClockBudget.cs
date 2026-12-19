namespace RedCompute.Plugin.VoicePipeline;

/// <summary>
/// A cancellation linked to the caller's that also fires once a bound has passed on a <see cref="TimeProvider"/>. The
/// pipeline's response budgets (a model decision, a work classification, a first sentence's audio) run on the provider's
/// clock: the system's in production, one the test controls in tests, where a loaded machine must not end a call whose
/// budget is not what the test is about.
/// </summary>
internal sealed class ClockBudget : IDisposable
{
    private readonly CancellationTokenSource _deadline;
    private readonly CancellationTokenSource _linked;

    public ClockBudget(CancellationToken ct, TimeSpan bound, TimeProvider time)
    {
        _deadline = new CancellationTokenSource(bound, time);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _deadline.Token);
    }

    public CancellationToken Token => _linked.Token;

    public bool IsCancellationRequested => _linked.IsCancellationRequested;

    /// <summary>Starts the bound again from now (a deadline kept on progress).</summary>
    public void Restart(TimeSpan bound) => _deadline.CancelAfter(bound);

    public void Dispose()
    {
        _linked.Dispose();
        _deadline.Dispose();
    }
}
