using System.Security.Cryptography;
using RedCompute.Node.Workspaces;
using Xunit;

namespace RedCompute.Node.Tests;

public sealed class WorkspaceWriteRecoveryStoreTests
{
    [Fact]
    public void A_failed_save_remains_readable_after_reopening_the_store_until_matching_receipt()
    {
        using var fixture = new ScratchFixture();
        var installation = Guid.NewGuid();
        var binding = new WorkspaceRecoveryScope(Guid.NewGuid(), Guid.NewGuid(), "session", 1, "owner", "runtime");
        var draft = new WorkspaceWriteDraft(Guid.NewGuid(), binding, "memory/note.md", 42, "pending text"u8.ToArray(), Guid.NewGuid());
        var store = new WorkspaceWriteRecoveryStore(fixture.Paths, installation, "node_test");
        store.Stage(draft);
        store.Stage(draft with { Content = (byte[])draft.Content.Clone() });
        Assert.Throws<InvalidOperationException>(() => store.Stage(draft with { Content = "other"u8.ToArray() }));

        var reopened = new WorkspaceWriteRecoveryStore(fixture.Paths, installation, "node_test");
        var retained = Assert.IsType<WorkspaceWriteDraft>(reopened.Read(binding, draft.OperationId));
        Assert.Equal(draft.RelativePath, retained.RelativePath);
        Assert.Equal(draft.BaseRevision, retained.BaseRevision);
        Assert.Equal(draft.Content, retained.Content);
        var wrongGeneration = binding with { Generation = binding.Generation + 1 };
        Assert.Null(reopened.Read(wrongGeneration, draft.OperationId));

        var digest = Convert.ToHexString(SHA256.HashData(draft.Content));
        Assert.False(reopened.ConfirmCommitted(wrongGeneration, draft.OperationId, digest));
        Assert.False(reopened.ConfirmCommitted(binding, draft.OperationId, new string('0', 64)));
        Assert.NotNull(reopened.Read(binding, draft.OperationId));
        Assert.True(reopened.ConfirmCommitted(binding, draft.OperationId, digest));
        Assert.Null(reopened.Read(binding, draft.OperationId));
    }

    [Fact]
    public void Bad_paths_and_oversized_candidates_do_not_create_a_recovery_file()
    {
        using var fixture = new ScratchFixture();
        var store = new WorkspaceWriteRecoveryStore(fixture.Paths, Guid.NewGuid(), "node_test");
        var scope = new WorkspaceRecoveryScope(Guid.NewGuid(), Guid.NewGuid(), "session", 1, "owner", "runtime");
        var draft = new WorkspaceWriteDraft(Guid.NewGuid(), scope, "../invalid.md", 1, [], Guid.NewGuid());

        Assert.Throws<ArgumentException>(() => store.Stage(draft));
        Assert.Throws<ArgumentException>(() => store.Stage(draft with
        {
            RelativePath = "memory/file.md",
            Content = new byte[WorkspaceWriteRecoveryStore.MaxContentBytes + 1],
        }));
        Assert.Null(store.Read(scope, draft.OperationId));
    }

    private sealed class ScratchFixture : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("workspace-recovery-").FullName;
        public NodePaths Paths => NodePaths.Resolve(name => name == NodePaths.HomeVariable ? _folder : null,
            _ => _folder, OperatingSystem.IsWindows());

        public void Dispose() => Directory.Delete(_folder, recursive: true);
    }
}
