using RedCompute.Node.Workspaces;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Workspaces;
using Xunit;

namespace RedCompute.Node.Tests;

public sealed class WorkspaceCommitterTests
{
    [Fact]
    public async Task Lost_commit_reply_leaves_exact_bytes_that_can_be_replayed_after_reopen()
    {
        using var fixture = new ScratchFixture();
        var (operation, scope) = CreateDraft();
        var content = "synthetic replacement"u8.ToArray();
        operation = operation with { Length = content.Length };
        var writes = 0;
        var attempts = 0;
        async Task<WorkspaceProjectionReply> Exchange(WorkspaceProjectionRequest sent, ReadOnlyMemory<byte> body,
            CancellationToken ct)
        {
            await Task.Yield();
            attempts++;
            Assert.Equal(operation, sent);
            Assert.Equal(content, body.ToArray());
            Assert.Equal(sent.PageId, fixture.Open().Read(scope, sent.OperationId!.Value)?.PageId);
            if (attempts == 1)
            {
                writes++;
                throw new IOException("Fixture dropped the link after commit.");
            }

            return new(new(200, Revision: 43, WorkspaceId: scope.WorkspaceId), []);
        }

        var initial = await new WorkspaceCommitter(fixture.Open(), Exchange).CommitAsync(operation, content, default);
        Assert.False(initial.Committed);
        Assert.Equal("workspace_save_unconfirmed", initial.Error);
        var reopened = fixture.Open();
        Assert.Equal(content, reopened.Read(scope, operation.OperationId!.Value)?.Content);

        var replay = await new WorkspaceCommitter(reopened, Exchange).CommitAsync(operation, content, default);
        Assert.True(replay.Committed);
        Assert.Equal(43u, replay.Revision);
        Assert.Equal(1, writes);
        Assert.Null(reopened.Read(scope, operation.OperationId!.Value));
    }

    [Theory]
    [InlineData(409, "workspace_revision_conflict")]
    [InlineData(503, "workspace_unavailable")]
    public async Task Failed_save_preserves_the_candidate(int status, string error)
    {
        using var fixture = new ScratchFixture();
        var (operation, scope) = CreateDraft();
        var store = fixture.Open();
        var committer = new WorkspaceCommitter(store, (_, _, _) =>
            Task.FromResult(WorkspaceProjectionReply.Error(status, error)));

        var outcome = await committer.CommitAsync(operation, ReadOnlyMemory<byte>.Empty, default);
        Assert.False(outcome.Committed);
        Assert.Equal(error, outcome.Error);
        Assert.NotNull(store.Read(scope, operation.OperationId!.Value));
    }

    private static (WorkspaceProjectionRequest Operation, WorkspaceRecoveryScope Scope) CreateDraft()
    {
        var agent = Guid.NewGuid();
        var root = Guid.NewGuid();
        var binding = new WorkspaceMountBinding(new SessionRuntimeScope("node", "runtime", "session", 7, "owner",
            $"workspace:{agent:D}"), agent);
        return (new(binding, WorkspaceProjectionOperation.Commit, "memory/file.md",
            OperationId: Guid.NewGuid(), PageId: Guid.NewGuid(), BaseRevision: 42, WorkspaceId: root),
            new(agent, root, binding.Scope.LogicalSessionId, binding.Scope.Generation, binding.Scope.OwnerId, binding.Scope.RuntimeId));
    }

    private sealed class ScratchFixture : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("workspace-committer-").FullName;
        private readonly Guid _installation = Guid.NewGuid();

        internal WorkspaceWriteRecoveryStore Open()
            => new(NodePaths.Resolve(name => name == NodePaths.HomeVariable ? _folder : null,
                _ => _folder, OperatingSystem.IsWindows()), _installation, "node");

        public void Dispose() => Directory.Delete(_folder, recursive: true);
    }
}
