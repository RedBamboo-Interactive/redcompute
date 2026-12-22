// Snapshot tests open a live SQLite database while other fixtures may clear all
// pools on this process. Keep the real backup and its concurrent writers together.
// The existing path collection also exercises snapshots during storage moves.
using Xunit;

namespace RedCompute.App.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class JobSnapshotCollection
{
    public const string Name = "Job database snapshots";
}

[CollectionDefinition("Plugin database path", DisableParallelization = true)]
public sealed class PluginDatabasePathCollection;
