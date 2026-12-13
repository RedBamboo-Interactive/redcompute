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

    [Fact]
    public async Task A_close_only_save_commits_once_and_keeps_the_losing_handle_bytes()
    {
        using var fixture = new ScratchFixture();
        var (operation, scope) = CreateDraft();
        var original = "original"u8.ToArray();
        var server = original;
        uint revision = 42;
        var attempts = 0;
        var recovery = fixture.Open();
        var committer = new WorkspaceCommitter(recovery, (sent, content, _) =>
        {
            attempts++;
            Assert.Equal(content.ToArray(), fixture.Open().Read(scope, sent.OperationId!.Value)?.Content);
            if (sent.BaseRevision != revision)
                return Task.FromResult(WorkspaceProjectionReply.Error(409, "workspace_revision_conflict"));
            server = content.ToArray();
            return Task.FromResult(new WorkspaceProjectionReply(new(200, Revision: ++revision, WorkspaceId: scope.WorkspaceId), []));
        });

        var first = new WorkspaceBufferedWrite(committer, operation, original);
        Assert.True(first.Replace("intermediate"u8.ToArray()));
        Assert.True(first.Replace("winning UTF-8 ü"u8.ToArray()));
        Assert.Equal("winning UTF-8 ü"u8.ToArray(), fixture.Open().Read(scope, operation.OperationId!.Value)?.Content);
        Assert.Equal(original, server);

        Assert.Equal(43u, (await first.FlushAsync(default)).Revision);
        Assert.True((await first.FlushAsync(default)).Committed);
        Assert.Equal(1, attempts);
        Assert.Equal("winning UTF-8 ü"u8.ToArray(), server);
        Assert.Null(recovery.Read(scope, operation.OperationId!.Value));

        var competing = operation with { OperationId = Guid.NewGuid() };
        var second = new WorkspaceBufferedWrite(committer, competing, original);
        var losing = "losing UTF-8 é"u8.ToArray();
        Assert.True(second.Replace(losing));
        var failure = await second.FlushAsync(default);
        Assert.Equal("workspace_revision_conflict", failure.Error);
        Assert.Equal(failure, await second.FlushAsync(default));
        Assert.False(second.Replace("unexpected change"u8.ToArray()));
        Assert.Equal(2, attempts);
        Assert.Equal("winning UTF-8 ü"u8.ToArray(), server);
        Assert.Equal(losing, fixture.Open().Read(scope, competing.OperationId!.Value)?.Content);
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
