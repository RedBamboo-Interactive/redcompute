using System.IO;
using RedCompute.App.Services;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class WorkspaceSaveToolNoticesTests
{
    [Fact]
    public void AResultClaimsOnlyTheOriginalTurnsMatchingPath()
    {
        var agent = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var root = Path.Combine(Path.GetTempPath(), "workspace-fixture");
        var now = DateTimeOffset.UtcNow;
        var notices = new WorkspaceSaveToolNotices();
        var query = new WorkspaceSaveToolQuery("session", agent, "user", "native", "tool", "Write", root,
            Path.Combine(root, "memory", "note.md"));

        Assert.True(notices.Retain(new(operation, agent, workspace, now, "workspace_save_unconfirmed", "memory/note.md"),
            query.SessionId, "turn", query.NativeSessionId, now));
        Assert.Empty(notices.Claim(query, root, "later-turn", now));
        Assert.Empty(notices.Claim(query with { NativeSessionId = "other-native" }, root, "turn", now));
        Assert.Empty(notices.Claim(query with { FilePath = Path.Combine(root, "..", "note.md") }, root, "turn", now));
        Assert.Empty(notices.Claim(query with { FilePath = Path.Combine(root, "memory", "other.md") }, root, "turn", now));

        Assert.Equal(operation, Assert.Single(notices.Claim(query, root, "turn", now)));
        Assert.Equal(operation, Assert.Single(notices.Claim(query, root, "turn", now)));
        Assert.Empty(notices.Claim(query with { ToolUseId = "next-tool" }, root, "turn", now));
        Assert.Empty(notices.Claim(query, root, "turn", now.AddMinutes(10)));
    }
}
