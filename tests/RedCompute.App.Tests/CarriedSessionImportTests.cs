using Microsoft.Data.Sqlite;
using RedCompute.Core.Configuration;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.ClaudeCode;
using RedCompute.Plugin.Codex;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;

namespace RedCompute.App.Tests;

/// <summary>
/// Transfer ownership, slice 1b (doc section 10.4): the session worker a former node zero's leaf-node runs takes that
/// RedCompute's Claude Code and Codex sessions over from its data root. The old database is only read; the new row has
/// the worker's runtime id, the owner and the access the controller gives, and keeps the old folder, native thread,
/// model, title and developer instructions.
/// </summary>
[Collection("Plugin database path")]
public sealed class CarriedSessionImportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "redcompute-carried-import", Guid.NewGuid().ToString("N"));
    private readonly string _claudePath = ClaudeDbContext.DbPath;
    private readonly string _codexPath = CodexDbContext.DbPath;

    public CarriedSessionImportTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        ClaudeDbContext.DbPath = _claudePath;
        CodexDbContext.DbPath = _codexPath;
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Claude_takes_over_a_session_of_the_old_data_root_under_the_runtime_id()
    {
        var oldRoot = Path.Combine(_root, "old");
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        ClaudeDbContext.DbPath = Db(oldRoot, "claude-code", "claude.db");
        using (var db = new ClaudeDbContext()) db.Initialize();
        var old = new ClaudeSessionStore();
        old.SaveSession(new ClaudeSessionRecord
        {
            Id = "old-session", ProjectName = "Project", ProjectPath = project, Status = "Idle",
            StartedAt = DateTimeOffset.Parse("2026-11-01T10:00:00Z"), ClaudeSessionId = "claude-native", Model = "opus",
            Title = "Old work", MessageCount = 12, DeveloperInstructions = "stay in the folder", UserId = "owner",
            AccessLevel = SessionAccessLevels.Full, MaxAccessLevel = SessionAccessLevels.Full,
        });
        old.SaveSession(new ClaudeSessionRecord
        {
            Id = "gone-folder", ProjectName = "Gone", ProjectPath = Path.Combine(_root, "gone"), Status = "Idle",
            StartedAt = DateTimeOffset.UtcNow, ClaudeSessionId = "gone-native", UserId = "owner",
        });
        SqliteConnection.ClearAllPools();
        var oldBytes = File.ReadAllBytes(ClaudeDbContext.DbPath);

        ClaudeDbContext.DbPath = Path.Combine(_root, "worker", "claude.db");
        Directory.CreateDirectory(Path.GetDirectoryName(ClaudeDbContext.DbPath)!);
        var provider = new ClaudeCodeProvider(new ProviderConfig { Type = "ClaudeCode" }, "ai-session",
            new ClaudeDeveloperInstructionsTests.MemoryJobTracker(), new ClaudeDeveloperInstructionsTests.NullQualityModes(),
            (_, _) => { }, LocalExecutionHost.Shared, null);

        var results = Outcomes(provider, oldRoot, "claude-native", "gone-native");
        Assert.Equal(CarriedSessionImportResult.Imported, results.Imported);
        Assert.Equal(CarriedSessionImportResult.AlreadyImported, results.Again);
        AssertRefusals(results);

        var session = provider.GetSessionInfo("binding-carried")!;
        Assert.Equal((project, "claude-native", "owner", "instance"), (session.ProjectPath, session.ProviderSessionId, session.UserId, session.ProviderEntity));
        Assert.Equal((RedCompute.Core.Sessions.SessionStatus.Stopped, SessionStopReasons.UserStopped), (session.Status, session.StopReason));
        Assert.Equal((SessionAccessLevels.Ask, SessionAccessLevels.Ask), (session.AccessLevel, session.MaxAccessLevel));
        var row = new ClaudeSessionStore().FindSession("binding-carried")!;
        Assert.Equal(("opus", "Old work", 12, "stay in the folder"), (row.Model, row.Title, row.MessageCount, row.DeveloperInstructions));
        Assert.Equal(Path.Combine(_root, "scratch"), row.ScratchDirectory);
        Assert.Null(new ClaudeSessionStore().FindSession("old-session"));
        SqliteConnection.ClearAllPools();
        Assert.Equal(oldBytes, File.ReadAllBytes(Db(oldRoot, "claude-code", "claude.db")));
    }

    [Fact]
    public void Codex_takes_over_a_session_of_the_old_data_root_under_the_runtime_id()
    {
        var oldRoot = Path.Combine(_root, "old");
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        CodexDbContext.DbPath = Db(oldRoot, "codex", "codex.db");
        using (var db = new CodexDbContext()) db.Initialize();
        var old = new CodexSessionStore(null);
        old.SaveSession(new CodexSessionRecord
        {
            Id = "old-session", ProjectName = "Project", ProjectPath = project, Status = "Idle",
            StartedAt = DateTimeOffset.Parse("2026-11-01T10:00:00Z"), ThreadId = "codex-native", Model = "gpt",
            Title = "Old work", MessageCount = 7, DeveloperInstructions = "stay in the folder", UserId = "owner",
            HistoryMode = "native",
        });
        old.SaveSession(new CodexSessionRecord
        {
            Id = "gone-folder", ProjectName = "Gone", ProjectPath = Path.Combine(_root, "gone"), Status = "Idle",
            StartedAt = DateTimeOffset.UtcNow, ThreadId = "gone-native", UserId = "owner",
        });
        SqliteConnection.ClearAllPools();

        CodexDbContext.DbPath = Path.Combine(_root, "worker", "codex.db");
        Directory.CreateDirectory(Path.GetDirectoryName(CodexDbContext.DbPath)!);
        var provider = new CodexProvider(new ProviderConfig { Type = "Codex" }, "ai-session",
            new ClaudeDeveloperInstructionsTests.MemoryJobTracker(), new ClaudeDeveloperInstructionsTests.NullQualityModes(),
            (_, _) => { }, LocalExecutionHost.Shared, null);

        var results = Outcomes(provider, oldRoot, "codex-native", "gone-native");
        Assert.Equal(CarriedSessionImportResult.Imported, results.Imported);
        Assert.Equal(CarriedSessionImportResult.AlreadyImported, results.Again);
        AssertRefusals(results);

        var session = provider.GetSessionInfo("binding-carried")!;
        Assert.Equal((project, "codex-native", "owner", "instance"), (session.ProjectPath, session.ProviderSessionId, session.UserId, session.ProviderEntity));
        Assert.Equal(RedCompute.Core.Sessions.SessionStatus.Stopped, session.Status);
        var row = new CodexSessionStore(null).FindSession("binding-carried")!;
        Assert.Equal(("gpt", "Old work", 7, "stay in the folder", "native"),
            (row.Model, row.Title, row.MessageCount, row.DeveloperInstructions, row.HistoryMode));
    }

    private (CarriedSessionImportResult Imported, CarriedSessionImportResult Again, CarriedSessionImportResult OtherRuntime,
        CarriedSessionImportResult WrongNative, CarriedSessionImportResult Stranger, CarriedSessionImportResult Missing,
        CarriedSessionImportResult NoRoot, CarriedSessionImportResult GoneFolder)
        Outcomes(ICarriedSessionProvider provider, string oldRoot, string native, string goneNative)
    {
        var import = new CarriedSessionImport(oldRoot, "old-session", native, "binding-carried", "owner", "instance",
            SessionAccessLevels.Ask, SessionAccessLevels.Ask, Path.Combine(_root, "scratch"));
        var wrongNative = provider.ImportCarriedSession(import with { RuntimeSessionId = "binding-wrong", NativeSessionId = "other" });
        var stranger = provider.ImportCarriedSession(import with { RuntimeSessionId = "binding-stranger", OwnerId = "stranger" });
        var missing = provider.ImportCarriedSession(import with { RuntimeSessionId = "binding-missing", CarriedSessionId = "unknown" });
        var noRoot = provider.ImportCarriedSession(import with { RuntimeSessionId = "binding-noroot", DataRoot = Path.Combine(_root, "none") });
        var gone = provider.ImportCarriedSession(import with { RuntimeSessionId = "binding-gone", CarriedSessionId = "gone-folder", NativeSessionId = goneNative });
        var imported = provider.ImportCarriedSession(import);
        var again = provider.ImportCarriedSession(import);
        var otherRuntime = provider.ImportCarriedSession(import with { NativeSessionId = "another" });
        return (imported, again, otherRuntime, wrongNative, stranger, missing, noRoot, gone);
    }

    private static void AssertRefusals((CarriedSessionImportResult Imported, CarriedSessionImportResult Again,
        CarriedSessionImportResult OtherRuntime, CarriedSessionImportResult WrongNative, CarriedSessionImportResult Stranger,
        CarriedSessionImportResult Missing, CarriedSessionImportResult NoRoot, CarriedSessionImportResult GoneFolder) results)
    {
        Assert.Equal(CarriedSessionImportResult.NativeMismatch, results.OtherRuntime);
        Assert.Equal(CarriedSessionImportResult.NativeMismatch, results.WrongNative);
        Assert.Equal(CarriedSessionImportResult.OwnerMismatch, results.Stranger);
        Assert.Equal(CarriedSessionImportResult.NotFound, results.Missing);
        Assert.Equal(CarriedSessionImportResult.NotFound, results.NoRoot);
        Assert.Equal(CarriedSessionImportResult.ProjectPathMissing, results.GoneFolder);
    }

    private static string Db(string root, string plugin, string file)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "plugins", plugin)).FullName;
        return Path.Combine(folder, file);
    }
}
