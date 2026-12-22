using Xunit;

namespace RedCompute.App.Tests;

// Callback retries and node reports depend on timely scheduling of real background work.
// Keep the concurrency within each test, without contention from unrelated fixtures.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimingCollection
{
    public const string Name = "Timing";
}
