using Xunit;

namespace RedCompute.Node.Tests;

// Exclusive file holds and concurrent range transfers exercise real scheduling deadlines.
// Keep the concurrency within each test, without contention from unrelated fixtures.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimingCollection
{
    public const string Name = "Timing";
}
