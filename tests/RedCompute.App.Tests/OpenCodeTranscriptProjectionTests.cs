using System.Text.Json;
using Microsoft.Data.Sqlite;
using RedCompute.App.Api.Endpoints;
using RedCompute.Plugin.OpenCode;
using RedCompute.PluginSdk.Hosting.Local;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class OpenCodeTranscriptProjectionTests
{
    [Fact]
    public void ConfiguredDataHomeSelectsTheNativeDatabaseAndOverridesCallerEnvironment()
    {
        var dataHome = Path.Combine(Path.GetTempPath(), $"opencode-data-{Guid.NewGuid():N}");
        Assert.Equal(Path.Combine(dataHome, "opencode", "opencode.db"),
            OpenCodeNativeSessionReader.ResolveDbPath(dataHome));

        var environment = OpenCodeSessionService.NewEnvironment(LocalExecutionHost.Shared);
        environment["XDG_DATA_HOME"] = Path.Combine(Path.GetTempPath(), "caller-data");
        OpenCodeSessionService.ApplyConfiguredDataHome(LocalExecutionHost.Shared, environment, dataHome);
        Assert.Equal(Path.GetFullPath(dataHome), environment["XDG_DATA_HOME"]);
    }

    [Fact]
    public void MissingConfiguredDataHomePreservesTheExistingResolution()
    {
        var inherited = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var expected = string.IsNullOrWhiteSpace(inherited)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share", "opencode", "opencode.db")
            : Path.Combine(inherited, "opencode", "opencode.db");

        Assert.Equal(expected, OpenCodeNativeSessionReader.ResolveDbPath());
    }

    [Fact]
    public void ConfiguredDataHomeMustBeAbsolute()
    {
        Assert.Throws<ArgumentException>(() => OpenCodeNativeSessionReader.ResolveDbPath("relative-data"));
        Assert.Throws<ArgumentException>(() =>
            OpenCodeSessionService.ApplyConfiguredDataHome(LocalExecutionHost.Shared,
                OpenCodeSessionService.NewEnvironment(LocalExecutionHost.Shared), "relative-data"));
    }

    [Fact]
    public async Task ConfiguredHostDataHomeRejectsDockerBeforeLaunchingAProcess()
    {
        var service = new OpenCodeSessionService(
            new OpenCodeConfig { OpenCodeDataHome = Path.GetTempPath() },
            null!, new EmptyStore(), (_, _) => { });

        var result = await service.ExecuteAsync(
            "unused", "container", null, null, 1, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("OpenCodeDataHome is not supported for Docker execution", result.Error);
    }

    [Fact]
    public void ExecuteJobParserProjectsNativeOpenCodeThinkingToolsAndResults()
    {
        var stream = string.Join('\n',
            """{"type":"reasoning","timestamp":1790191505474,"part":{"text":"Check memory first."}}""",
            """{"type":"tool_use","timestamp":1790191506474,"part":{"tool":"bash","state":{"status":"completed","input":{"command":"curl /discover"},"output":"roleplay routes"}}}""",
            """{"type":"text","timestamp":1790191508474,"part":{"text":"Final proposal."}}""");

        var events = GlobalEndpoints.ParseStreamOutputToEvents(stream, DateTimeOffset.UnixEpoch);

        Assert.Collection(events,
            thinking =>
            {
                Assert.Equal("thinking", thinking.EventType);
                Assert.Equal("Check memory first.", thinking.Content);
            },
            tool =>
            {
                Assert.Equal("tool_use", tool.EventType);
                Assert.Equal("bash", tool.ToolName);
                Assert.Equal("{\"command\":\"curl /discover\"}", tool.ToolInput);
                Assert.Equal("roleplay routes", tool.ToolResult);
            },
            text =>
            {
                Assert.Equal("text", text.EventType);
                Assert.Equal("Final proposal.", text.Content);
            });
    }

    [Fact]
    public void ExecuteJobParserPreservesNativeOpenCodeToolErrors()
    {
        const string stream = """{"type":"tool_use","timestamp":1790191506474,"part":{"tool":"roleplay_message_edit","state":{"status":"error","input":{"messageUid":"message-1"},"error":"Roleplay API 422: segmentId is required"}}}""";

        var tool = Assert.Single(GlobalEndpoints.ParseStreamOutputToEvents(stream, DateTimeOffset.UnixEpoch));

        Assert.Equal("tool_use", tool.EventType);
        Assert.Equal("roleplay_message_edit", tool.ToolName);
        Assert.Equal("{\"messageUid\":\"message-1\"}", tool.ToolInput);
        Assert.Equal("Error: Roleplay API 422: segmentId is required", tool.ToolResult);
    }

    [Fact]
    public void NativeReaderReturnsCompletedBuildPartsAndSuppressesCompactionAndIncompleteMessages()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"opencode-native-{Guid.NewGuid():N}.db");
        try
        {
            CreateNativeDb(dbPath);
            var reader = new OpenCodeNativeSessionReader(dbPath);

            var parts = reader.GetCompletedAssistantParts("session-1");

            Assert.Collection(parts,
                reasoning =>
                {
                    Assert.Equal("reasoning-1", reasoning.Id);
                    Assert.Equal("reasoning", reasoning.Type);
                    Assert.Equal("Think once.", reasoning.Text);
                },
                text =>
                {
                    Assert.Equal("text-1", text.Id);
                    Assert.Equal("text", text.Type);
                    Assert.Equal("Answer once.", text.Text);
                },
                tool =>
                {
                    Assert.Equal("tool-1", tool.Id);
                    Assert.Equal("tool", tool.Type);
                    Assert.Equal("read", tool.ToolName);
                    Assert.Equal("call-1", tool.CallId);
                    Assert.Equal("{\"filePath\":\"README.md\"}", tool.ToolInput);
                    Assert.Equal("contents", tool.ToolResult);
                    Assert.False(tool.ToolFailed);
                });

            Assert.All(parts, part => Assert.False(part.IsTerminalMessage));

            Assert.Equal(OpenCodeNativeMessageVisibility.Visible,
                reader.GetMessageVisibility("session-1", "build-message"));
            Assert.Equal(OpenCodeNativeMessageVisibility.Compaction,
                reader.GetMessageVisibility("session-1", "compaction-message"));
            Assert.Equal(OpenCodeNativeMessageVisibility.Missing,
                reader.GetMessageVisibility("session-1", "absent"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(dbPath);
        }
    }

    [Theory]
    [InlineData("complete answer", "complete ", "answer")]
    [InlineData("complete answer", "complete answer", "")]
    [InlineData("complete answer", "wrong", null)]
    public void LateChunkReconciliationOnlyEmitsAnAuthoritativeSuffix(
        string authoritative, string delivered, string? expected) =>
        Assert.Equal(expected, OpenCodeSessionService.MissingLiveSuffix(authoritative, delivered));

    [Fact]
    public void ProjectFilesystemBoundaryAllowsContainedPathsAndRejectsEscapes()
    {
        var root = Path.Combine(Path.GetTempPath(), $"opencode-root-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            OpenCodeSessionService.EnsureProjectPathAllowed(root, Path.Combine(root, "nested", "file.txt"));

            Assert.Throws<UnauthorizedAccessException>(() =>
                OpenCodeSessionService.EnsureProjectPathAllowed(root,
                    Path.Combine(root, "..", "outside.txt")));
            Assert.Throws<UnauthorizedAccessException>(() =>
                OpenCodeSessionService.EnsureProjectPathAllowed(root, "relative.txt"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NativePromptCacheUsesWeightedStepCountsAndKeepsUnknownRequestsOut()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"opencode-cache-{Guid.NewGuid():N}.db");
        try
        {
            CreateNativeDb(dbPath);
            var reader = new OpenCodeNativeSessionReader(dbPath);
            Assert.Null(reader.ReadPromptCache("session-1"));

            using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            connection.Open();
            Insert(connection, "part", "cache-1", "session-1", "build-message", 9,
                """{"type":"step-finish","tokens":{"input":20,"cache":{"read":30,"write":50}}}""");
            Insert(connection, "part", "cache-2", "session-1", "build-message", 10,
                """{"type":"step-finish","tokens":{"input":110,"output":2,"reasoning":3,"total":205,"cache":{"read":80,"write":10}}}""");
            Insert(connection, "part", "cache-other", "unrelated", "build-message", 11,
                """{"type":"step-finish","tokens":{"input":0,"cache":{"read":500,"write":0}}}""");
            Insert(connection, "part", "cache-invalid", "session-1", "build-message", 12,
                """{"type":"step-finish","tokens":{"input":100,"cache":{"read":20}}}""");

            var cache = Assert.IsType<RedCompute.Core.Sessions.PromptCacheUsage>(reader.ReadPromptCache("session-1"));
            Assert.True(cache.Partial);
            Assert.Equal(new RedCompute.Core.Sessions.PromptCacheCounts(300, 110), cache.Session);
            Assert.Null(cache.LatestRequest);

            // A restored thread can append another request. Re-reading the cumulative
            // snapshot neither loses prior steps nor counts them twice.
            Insert(connection, "part", "cache-resume", "session-1", "build-message", 13,
                """{"type":"step-finish","tokens":{"input":25,"cache":{"read":5,"write":0}}}""");
            var resumed = Assert.IsType<RedCompute.Core.Sessions.PromptCacheUsage>(reader.ReadPromptCache("session-1"));
            Assert.Equal(new RedCompute.Core.Sessions.PromptCacheCounts(330, 115), resumed.Session);
            Assert.Equal(new RedCompute.Core.Sessions.PromptCacheCounts(30, 5), resumed.LatestRequest);

            Insert(connection, "part", "cache-ambiguous", "session-1", "build-message", 14,
                """{"type":"step-finish","tokens":{"input":1000,"cache":{"read":0,"write":0}}}""");
            var latestUnknown = Assert.IsType<RedCompute.Core.Sessions.PromptCacheUsage>(reader.ReadPromptCache("session-1"));
            Assert.Equal(resumed.Session, latestUnknown.Session);
            Assert.Null(latestUnknown.LatestRequest);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(dbPath);
        }
    }

    [Fact]
    public void NativeCompactionCountIsEveryCompletedCompactionWithoutAnError()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"opencode-compactions-{Guid.NewGuid():N}.db");
        try
        {
            Assert.Null(new OpenCodeNativeSessionReader(dbPath).ReadCompactionCount("session-1"));
            CreateNativeDb(dbPath);
            var reader = new OpenCodeNativeSessionReader(dbPath);
            // The fixture's one completed compaction message.
            Assert.Equal(1, reader.ReadCompactionCount("session-1"));
            Assert.Equal(0, reader.ReadCompactionCount("unrelated"));

            using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            connection.Open();
            Insert(connection, "message", "compaction-2", "session-1", "compaction-2", 20,
                """{"role":"assistant","mode":"compaction","summary":true,"finish":"stop","time":{"created":20,"completed":21}}""");
            // Failed (carries an error), still running, a user message whose summary is an object, another session's.
            Insert(connection, "message", "compaction-failed", "session-1", "compaction-failed", 22,
                """{"role":"assistant","mode":"compaction","summary":true,"error":{"name":"APIError"},"time":{"created":22,"completed":23}}""");
            Insert(connection, "message", "compaction-running", "session-1", "compaction-running", 24,
                """{"role":"assistant","mode":"compaction","summary":true,"time":{"created":24}}""");
            Insert(connection, "message", "user-summary", "session-1", "user-summary", 25,
                """{"role":"user","summary":{"diffs":[]},"time":{"created":25}}""");
            Insert(connection, "message", "other-compaction", "unrelated", "other-compaction", 26,
                """{"role":"assistant","mode":"compaction","summary":true,"time":{"created":26,"completed":27}}""");

            Assert.Equal(2, reader.ReadCompactionCount("session-1"));
            Assert.Equal(1, reader.ReadCompactionCount("unrelated"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(dbPath);
        }
    }

    private static void CreateNativeDb(string dbPath)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE message (id TEXT PRIMARY KEY, session_id TEXT NOT NULL, time_created INTEGER NOT NULL, data TEXT NOT NULL);
            CREATE TABLE part (id TEXT PRIMARY KEY, session_id TEXT NOT NULL, message_id TEXT NOT NULL, time_created INTEGER NOT NULL, data TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();

        Insert(connection, "message", "build-message", "session-1", "build-message", 1,
            """{"role":"assistant","mode":"build","finish":"tool-calls","time":{"created":1,"completed":9}}""");
        Insert(connection, "message", "compaction-message", "session-1", "compaction-message", 2,
            """{"role":"assistant","mode":"compaction","summary":true,"time":{"created":2,"completed":9}}""");
        Insert(connection, "message", "incomplete-message", "session-1", "incomplete-message", 3,
            """{"role":"assistant","mode":"build","time":{"created":3}}""");

        Insert(connection, "part", "reasoning-1", "session-1", "build-message", 4,
            """{"type":"reasoning","text":"Think once.","time":{"start":4,"end":5}}""");
        Insert(connection, "part", "text-1", "session-1", "build-message", 5,
            """{"type":"text","text":"Answer once.","time":{"start":5,"end":6}}""");
        Insert(connection, "part", "tool-1", "session-1", "build-message", 6,
            """{"type":"tool","tool":"read","callID":"call-1","state":{"status":"completed","input":{"filePath":"README.md"},"output":"contents","title":"README.md","time":{"start":6,"end":7}}}""");
        Insert(connection, "part", "compaction-text", "session-1", "compaction-message", 7,
            """{"type":"text","text":"## Objective"}""");
        Insert(connection, "part", "incomplete-text", "session-1", "incomplete-message", 8,
            """{"type":"text","text":"not final"}""");
    }

    private static void Insert(SqliteConnection connection, string table, string id, string sessionId,
        string messageId, long created, string data)
    {
        using var command = connection.CreateCommand();
        command.CommandText = table == "message"
            ? "INSERT INTO message(id,session_id,time_created,data) VALUES($id,$session,$created,$data)"
            : "INSERT INTO part(id,session_id,message_id,time_created,data) VALUES($id,$session,$message,$created,$data)";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$message", messageId);
        command.Parameters.AddWithValue("$created", created);
        command.Parameters.AddWithValue("$data", data);
        command.ExecuteNonQuery();
    }

    private sealed class EmptyStore : IOpenCodeSessionStore
    {
        public void AddMessage(OpenCodeMessageRecord message) { }
        public void AddMessages(List<OpenCodeMessageRecord> messages) { }
        public OpenCodeSessionRecord? FindSession(string sessionId) => null;
        public OpenCodeSessionRecord? FindSessionByJobId(Guid jobId) => null;
        public List<OpenCodeSessionRecord> GetActiveSessions() => [];
        public List<OpenCodeMessageRecord> GetMessages(string sessionId, int limit = 50_000) => [];
        public List<OpenCodeSessionRecord> GetRecentSessions(
            HashSet<string> excludeIds, int limit = 20, bool includeDismissed = false) => [];
        public Dictionary<Guid, string> GetSessionStatusesByJobIds(IEnumerable<Guid> jobIds) => [];
        public void SaveSession(OpenCodeSessionRecord record) { }
        public void DismissSession(string sessionId) { }
    }
}
