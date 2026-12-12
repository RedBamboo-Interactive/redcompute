using RedCompute.App.Services;
using RedCompute.Core.Sessions;
using RedCompute.PluginSdk.Hosting;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class WorkspaceSaveParticipationTests
{
    [Fact]
    public void Local_writer_must_match_exact_contained_process_and_agent()
    {
        var agent = Guid.NewGuid();
        var notice = new WorkspaceSaveNotice(Guid.NewGuid(), agent, Guid.NewGuid(), DateTimeOffset.UtcNow,
            "workspace_save_unconfirmed");
        var writer = new LocalWorkspaceWriter(21, 120);
        var exact = Session(agent, 10);
        var foreign = Session(Guid.NewGuid(), 10);
        var writerTree = new FixtureTree(10, writer);

        UnifiedSessionInfo? Find(LocalWorkspaceWriter supplied, params UnifiedSessionInfo[] candidates)
            => WorkspaceSaveParticipation.FindLocalWriter(notice, supplied, candidates,
                root => root == 10 ? writerTree : null);

        Assert.Same(exact, Find(writer, foreign, exact));
        Assert.Null(Find(writer with { CreatedUtcTicks = 121 }, exact));
        Assert.Null(Find(writer, foreign));
        Assert.Null(Find(writer, exact, Session(agent, 10)));
        exact.Status = SessionStatus.Idle;
        Assert.Null(Find(writer, exact));
    }

    private static UnifiedSessionInfo Session(Guid agent, int root) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Provider = "fixture",
        ProjectName = "Fixture",
        ProjectPath = "fixture",
        UserId = "owner",
        OwnerAgentId = agent.ToString(),
        WorkspaceWriterRootPid = root,
        Status = SessionStatus.Active,
    };

    private sealed class FixtureTree(int root, LocalWorkspaceWriter writer) : IContainedTree
    {
        public string Owner => "fixture";
        public int RootPid => root;
        public long RootCreatedUtcTicks => 1;
        public bool IsReaped => false;
        public bool IsKept => false;
        public DateTimeOffset? LastExitAt => null;
        public IReadOnlyList<(int Pid, long CreatedUtcTicks)> LiveProcesses => [(writer.ProcessId, writer.CreatedUtcTicks)];
        public IReadOnlyList<(int Pid, long CreatedUtcTicks)> Escapees => [];
        public IReadOnlyList<(int Pid, long CreatedUtcTicks)> Refresh() => LiveProcesses;
        public bool Tracks(int pid, long createdUtcTicks) => pid == writer.ProcessId && createdUtcTicks == writer.CreatedUtcTicks;
        public void Reap() => throw new NotSupportedException();
        public void Release(bool deleteLedger) => throw new NotSupportedException();
        public event Action<IContainedTree>? Reaped { add { } remove { } }
    }
}
