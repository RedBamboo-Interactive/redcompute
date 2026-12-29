using System.Diagnostics;
using System.Text.Json;
using RedCompute.Core.Jobs;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.ClaudeCode;
using RedCompute.PluginSdk;
using Xunit;

namespace RedCompute.App.Tests;

// Claude Code reports context compaction on `system` lines: status "compacting" (repeated while it
// works), then status null with compact_result "success" or "failed" (+ compact_error), then a
// compact_boundary carrying the token counts. Status null and "requesting" also arrive outside
// compaction. Like Codex's contextCompaction item, one compaction must surface as exactly one
// ContextCompaction tool_use/tool_result pair inside the running turn, never as a terminal status.
public sealed class ClaudeCompactionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("REDLEAF_SCRATCH_DIR") ?? Path.GetTempPath(),
        "redcompute-claude-compaction", Guid.NewGuid().ToString("N"));
    private readonly List<Process> _processes = [];

    public ClaudeCompactionTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task Auto_compaction_is_one_pair_in_the_running_turn_settled_by_its_boundary()
    {
        var (service, store, live, id) = await StartTurn();
        Feed(service, id,
            Status("requesting"),
            Status("compacting"),
            Status("compacting"),
            Status(null, compactResult: "success"));

        // Open immediately; the keepalive repeat and the success status add nothing.
        var open = Assert.Single(live, e => e.ToolName == ClaudeSessionService.ContextCompactionToolName);
        Assert.Equal("tool_use", open.Type);
        Assert.NotNull(open.MessageId);
        Assert.NotNull(open.MessageUid);
        Assert.DoesNotContain(live, e => e.Type is "tool_result" or "status");

        Feed(service, id, Boundary("auto", 269294, 17181), TextDelta("Back to work."),
            Result());

        var result = Assert.Single(live, e => e.Type == "tool_result");
        Assert.Equal(open.MessageId, result.MessageId);
        Assert.Equal(open.MessageUid, result.MessageUid);
        Assert.Equal("Context compacted (auto): 269,294 -> 17,181 tokens", result.Content);
        Assert.Equal(open.MessageUid, Assert.Single(live, e => e.Type == "text").MessageUid);
        Assert.Equal("idle", live[^1].Content);

        var records = store.Messages.Where(m => m.MessageId == open.MessageId).ToList();
        Assert.Equal(["tool_use", "tool_result"], records.Select(r => r.EventType));
        Assert.Equal(ClaudeSessionService.ContextCompactionToolName, records[0].ToolName);
        Assert.All(records, r => Assert.Equal(open.MessageUid, r.MessageUid));
    }

    [Fact]
    public async Task Failed_compaction_settles_with_the_cli_error()
    {
        var (service, _, live, id) = await StartTurn();
        Feed(service, id, Status("compacting"), Status(null, compactResult: "failed", compactError: "prompt too long"));

        var open = Assert.Single(live, e => e.Type == "tool_use");
        var result = Assert.Single(live, e => e.Type == "tool_result");
        Assert.Equal(open.MessageId, result.MessageId);
        Assert.Equal("Context compaction failed: prompt too long", result.Content);
    }

    [Fact]
    public async Task Boundary_without_a_compacting_status_is_still_one_settled_pair()
    {
        var (service, _, live, id) = await StartTurn();
        Feed(service, id, Boundary("manual", 50000, null));

        Assert.Equal(["tool_use", "tool_result"], live.Select(e => e.Type));
        Assert.Equal(live[0].MessageId, live[1].MessageId);
        Assert.Equal(live[0].MessageUid, live[1].MessageUid);
        Assert.Equal("Context compacted (manual): 50,000 tokens before", live[1].Content);
    }

    [Fact]
    public async Task Status_outside_compaction_emits_nothing()
    {
        var (service, store, live, id) = await StartTurn();
        Feed(service, id, Status("requesting"), Status(null), Status(null, permissionMode: "plan"));

        Assert.Empty(live);
        Assert.DoesNotContain(store.Messages, m => m.Role == "assistant");
    }

    [Fact]
    public async Task Turn_ending_mid_compaction_settles_it_before_idle()
    {
        var (service, _, live, id) = await StartTurn();
        Feed(service, id, Status("compacting"), Result());

        Assert.Equal(["tool_use", "tool_result", "status"], live.Select(e => e.Type));
        Assert.Equal("Context compaction ended with the turn", live[1].Content);
        Assert.Equal(live[0].MessageUid, live[1].MessageUid);
    }

    [Fact]
    public async Task Killed_session_mid_compaction_persists_the_settlement()
    {
        var (service, store, _, id) = await StartTurn();
        Feed(service, id, Status("compacting"));
        await service.ForceKill(id);

        var records = store.Messages.Where(m => m.ToolName == ClaudeSessionService.ContextCompactionToolName
            || m.EventType == "tool_result").ToList();
        Assert.Equal(["tool_use", "tool_result"], records.Select(r => r.EventType));
        Assert.Equal(records[0].MessageId, records[1].MessageId);
    }

    [Fact]
    public async Task A_second_compaction_in_the_same_turn_is_a_new_pair()
    {
        var (service, _, live, id) = await StartTurn();
        Feed(service, id,
            Status("compacting"), Status(null, compactResult: "success"), Boundary("auto", 200000, 20000),
            Status("compacting"), Status(null, compactResult: "success"), Boundary("auto", 210000, 21000));

        var uses = live.Where(e => e.Type == "tool_use").ToList();
        var results = live.Where(e => e.Type == "tool_result").ToList();
        Assert.Equal(2, uses.Count);
        Assert.NotEqual(uses[0].MessageId, uses[1].MessageId);
        Assert.Equal(uses.Select(u => u.MessageId), results.Select(r => r.MessageId));
        Assert.Single(live.Select(e => e.MessageUid).Distinct());
    }

    // --- compaction count and prompt cache invalidation (session metadata only) ---

    [Fact]
    public async Task Each_boundary_counts_once_a_failed_compaction_never_and_the_count_is_persisted_at_once()
    {
        var (service, store, _, id) = await StartTurn();
        Assert.Equal(0, service.GetSessionInfo(id)!.CompactionCount);

        Feed(service, id, Status("compacting"), Status(null, compactResult: "failed", compactError: "prompt too long"));
        Assert.Equal(0, service.GetSessionInfo(id)!.CompactionCount);

        var first = Boundary("auto", 200000, 20000);
        Feed(service, id, Status("compacting"), Status(null, compactResult: "success"), first);
        Assert.Equal(1, service.GetSessionInfo(id)!.CompactionCount);
        // Saved with the boundary, not only at the end of the turn: a crash mid-turn keeps it.
        Assert.Equal(1, store.FindSession(id)!.CompactionCount);

        // The same boundary delivered again is not a second compaction.
        Feed(service, id, first);
        Assert.Equal(1, service.GetSessionInfo(id)!.CompactionCount);

        Feed(service, id, Boundary("auto", 210000, 21000), Result());
        Assert.Equal(2, service.GetSessionInfo(id)!.CompactionCount);
        Assert.Equal(2, store.FindSession(id)!.CompactionCount);
    }

    [Fact]
    public async Task A_subagent_boundary_is_not_the_sessions_compaction()
    {
        var (service, _, _, id) = await StartTurn();
        Feed(service, id, Json(new
        {
            type = "system", subtype = "compact_boundary", session_id = "c1", parent_tool_use_id = "toolu_agent",
            uuid = Guid.NewGuid().ToString(), compact_metadata = new { trigger = "auto", pre_tokens = 1000 },
        }));

        Assert.Equal(0, service.GetSessionInfo(id)!.CompactionCount);
        Assert.Null(service.GetSessionInfo(id)!.PromptCache?.InvalidatedBy);
    }

    [Fact]
    public async Task Compaction_invalidates_the_cache_until_the_next_main_request_starts()
    {
        var (service, _, _, id) = await StartTurn();
        Feed(service, id, MessageStart(read: 0, written: 5000, fiveMinute: 5000));
        var warm = service.GetSessionInfo(id)!.PromptCache!;
        Assert.Null(warm.InvalidatedBy);

        Feed(service, id, Boundary("auto", 200000, 20000));
        Assert.Equal(PromptCacheInvalidations.Compacted, service.GetSessionInfo(id)!.PromptCache!.InvalidatedBy);
        Assert.Equal(warm.LastRequestAt, service.GetSessionInfo(id)!.PromptCache!.LastRequestAt);

        // A subagent's request is not the next request of this prefix.
        Feed(service, id, MessageStart(read: 100, written: 0, parentToolUseId: "toolu_agent"));
        Assert.Equal(PromptCacheInvalidations.Compacted, service.GetSessionInfo(id)!.PromptCache!.InvalidatedBy);

        Feed(service, id, MessageStart(read: 0, written: 20000, oneHour: 20000));
        var next = service.GetSessionInfo(id)!.PromptCache!;
        Assert.Null(next.InvalidatedBy);
        Assert.Equal(3600, next.TtlSeconds);
        Assert.True(next.LastRequestAt >= warm.LastRequestAt);
    }

    // 2026-12-29 (91d050e21bc3): the badge said the next message would rewrite 412k tokens, the size
    // before the compaction, and still said it half an hour and dozens of requests later.
    [Fact]
    public async Task A_compaction_drops_the_old_context_size_and_the_next_request_stores_and_publishes_the_new_one()
    {
        var (service, store, live, id) = await StartTurn();
        Feed(service, id, MessageStart(read: 408_000, written: 3_621, oneHour: 3_621));
        Assert.Equal(411_624, service.GetSessionInfo(id)!.ContextTokens);

        Feed(service, id, Status("compacting"), Status(null, compactResult: "success"), Boundary("auto", 419_241, 31_558));
        Assert.Null(service.GetSessionInfo(id)!.ContextTokens);
        Assert.Null(store.FindSession(id)!.ContextTokens);
        Assert.Equal(PromptCacheInvalidations.Compacted, store.FindSession(id)!.PromptCache!.InvalidatedBy);

        var published = new List<(int? ContextTokens, string? InvalidatedBy)>();
        service.SessionUpdated += info => published.Add((info.ContextTokens, info.PromptCache?.InvalidatedBy));
        var events = live.Count;

        // A subagent's request says nothing of this context.
        Feed(service, id, MessageStart(read: 100, written: 0, parentToolUseId: "toolu_agent"));
        Assert.Empty(published);
        Assert.Null(store.FindSession(id)!.ContextTokens);

        Feed(service, id, MessageStart(read: 21_180, written: 57_917, oneHour: 57_917));
        Assert.Equal((79_100, null), Assert.Single(published));
        Assert.Equal(79_100, store.FindSession(id)!.ContextTokens);
        Assert.Null(store.FindSession(id)!.PromptCache!.InvalidatedBy);

        // Later requests of the turn wait for its result, as before.
        Feed(service, id, MessageStart(read: 79_097, written: 5_779, oneHour: 5_779));
        Assert.Single(published);
        // Metadata only: no transcript event.
        Assert.Equal(events, live.Count);
    }

    [Fact]
    public void A_transcript_counts_its_main_chain_boundaries_only()
    {
        string[] lines =
        [
            """{"type":"user","message":{"role":"user","content":"go"},"uuid":"u1"}""",
            """{"parentUuid":null,"logicalParentUuid":"a","isSidechain":false,"type":"system","subtype":"compact_boundary","content":"Conversation compacted","compactMetadata":{"trigger":"auto","preTokens":419039},"uuid":"b1"}""",
            // A subagent's own compaction (sidechain) and the words quoted inside a message are not boundaries.
            """{"parentUuid":null,"isSidechain":true,"agentId":"a7","type":"system","subtype":"compact_boundary","content":"Conversation compacted","uuid":"b2"}""",
            """{"type":"assistant","message":{"content":[{"type":"text","text":"{\"type\":\"system\",\"subtype\":\"compact_boundary\"}"}]},"uuid":"x"}""",
            """{"parentUuid":null,"isSidechain":false,"type":"system","subtype":"compact_boundary","content":"Conversation compacted","compactMetadata":{"trigger":"manual"},"uuid":"b3"}""",
            "",
        ];

        Assert.Equal(2, ClaudeSessionService.CountCompactBoundaries(lines));
        Assert.Equal(0, ClaudeSessionService.CountCompactBoundaries([]));
    }

    [Fact]
    public void An_older_session_is_counted_once_from_its_transcript_and_left_null_without_one()
    {
        var projects = Path.Combine(_root, "projects");
        var project = Path.Combine(_root, "work");
        Directory.CreateDirectory(project);
        var folder = Path.Combine(projects, "anything");
        Directory.CreateDirectory(folder);
        File.WriteAllLines(Path.Combine(folder, "native-1.jsonl"),
        [
            """{"type":"user","uuid":"u1"}""",
            """{"parentUuid":null,"isSidechain":false,"type":"system","subtype":"compact_boundary","uuid":"b1"}""",
            """{"parentUuid":null,"isSidechain":false,"type":"system","subtype":"compact_boundary","uuid":"b2"}""",
            """{"parentUuid":null,"isSidechain":false,"type":"system","subtype":"compact_boundary","uuid":"b3"}""",
        ]);
        var service = new ClaudeSessionService(new ClaudeConfig { ClaudePath = Path.Combine(_root, "claude.exe") },
            new ClaudeBackgroundWorkTests.MemoryJobTracker(), new ClaudeBackgroundWorkTests.RecordingStore(),
            new ClaudeBackgroundWorkTests.NullQualityModes(), () => null, (_, _) => { }, action => action())
        {
            ProjectsRootOverride = projects,
        };

        var older = Record("older", "native-1", project, messages: 40);
        service.EnsureCompactionCount(older);
        Assert.Equal(3, older.CompactionCount);

        // Counted already: the transcript is not read again, whatever it now says.
        older.CompactionCount = 7;
        service.EnsureCompactionCount(older);
        Assert.Equal(7, older.CompactionCount);

        var unreachable = Record("gone", "native-missing", project, messages: 40);
        service.EnsureCompactionCount(unreachable);
        Assert.Null(unreachable.CompactionCount);

        var empty = Record("empty", null, project, messages: 0);
        service.EnsureCompactionCount(empty);
        Assert.Equal(0, empty.CompactionCount);
    }

    [Fact]
    public async Task A_resumed_older_session_gets_its_count_from_the_transcript_before_its_cli_starts()
    {
        var projects = Path.Combine(_root, "projects");
        var project = Path.Combine(_root, "work");
        Directory.CreateDirectory(Path.Combine(projects, "slug"));
        Directory.CreateDirectory(project);
        File.WriteAllLines(Path.Combine(projects, "slug", "native-2.jsonl"),
        [
            """{"parentUuid":null,"isSidechain":false,"type":"system","subtype":"compact_boundary","uuid":"b1"}""",
            """{"parentUuid":null,"isSidechain":false,"type":"system","subtype":"compact_boundary","uuid":"b2"}""",
        ]);
        var (service, store) = Service();
        service.ProjectsRootOverride = projects;
        store.SaveSession(Record("older", "native-2", project, messages: 12, status: "Stopped"));

        var resumed = await service.ResumeSessionAsync("older", JobProvenance.DirectRedCompute(
            "POST", "/ai-session/sessions/{id}/resume", new JobBeneficiary("user", "owner"), "request-2", null));

        Assert.True(resumed is not null, service.LastStartError);
        Assert.Equal(2, resumed!.CompactionCount);
        Assert.Equal(2, store.FindSession("older")!.CompactionCount);
        // Counting continues from the backfilled total.
        Feed(service, "older", Boundary("auto", 300000, 30000));
        Assert.Equal(3, store.FindSession("older")!.CompactionCount);
    }

    [Fact]
    public async Task Compaction_pair_records_are_unchanged_by_the_count()
    {
        var (service, store, live, id) = await StartTurn();
        Feed(service, id,
            Status("requesting"), Status("compacting"), Status("compacting"), Status(null, compactResult: "success"),
            Boundary("auto", 269294, 17181, uuid: "00000000-0000-0000-0000-000000000001"), TextDelta("Back to work."),
            Status("compacting"), Status(null, compactResult: "failed", compactError: "prompt too long"),
            Boundary("manual", 50000, null, uuid: "00000000-0000-0000-0000-000000000002"),
            Result());

        // Captured from 35757af, the build before the count, and identical there: every live event and
        // stored record, whole, with the generated ids numbered in order of appearance.
        Assert.Equal(PairGolden.ReplaceLineEndings("\n"), Canonical(live, store.Messages.Where(m => m.SessionId == id).ToList()));
    }

    private const string PairGolden = """
        {
          "live": [
            {
              "Type": "tool_use",
              "Content": null,
              "ToolName": "ContextCompaction",
              "ToolInput": null,
              "ToolResult": null,
              "IsPartial": false,
              "MessageId": "#id0",
              "Phase": null,
              "MessageUid": "#id1",
              "PermissionMode": null,
              "RequestId": null,
              "Kind": null,
              "Permission": null,
              "Decision": null,
              "ParentToolUseId": null,
              "TurnOrigin": null
            },
            {
              "Type": "tool_result",
              "Content": "Context compacted (auto): 269,294 -\u003E 17,181 tokens",
              "ToolName": null,
              "ToolInput": null,
              "ToolResult": "Context compacted (auto): 269,294 -\u003E 17,181 tokens",
              "IsPartial": false,
              "MessageId": "#id0",
              "Phase": null,
              "MessageUid": "#id1",
              "PermissionMode": null,
              "RequestId": null,
              "Kind": null,
              "Permission": null,
              "Decision": null,
              "ParentToolUseId": null,
              "TurnOrigin": null
            },
            {
              "Type": "text",
              "Content": "Back to work.",
              "ToolName": null,
              "ToolInput": null,
              "ToolResult": null,
              "IsPartial": true,
              "MessageId": "claude-message-1:0",
              "Phase": null,
              "MessageUid": "#id1",
              "PermissionMode": null,
              "RequestId": null,
              "Kind": null,
              "Permission": null,
              "Decision": null,
              "ParentToolUseId": null,
              "TurnOrigin": null
            },
            {
              "Type": "tool_use",
              "Content": null,
              "ToolName": "ContextCompaction",
              "ToolInput": null,
              "ToolResult": null,
              "IsPartial": false,
              "MessageId": "#id2",
              "Phase": null,
              "MessageUid": "#id1",
              "PermissionMode": null,
              "RequestId": null,
              "Kind": null,
              "Permission": null,
              "Decision": null,
              "ParentToolUseId": null,
              "TurnOrigin": null
            },
            {
              "Type": "tool_result",
              "Content": "Context compaction failed: prompt too long",
              "ToolName": null,
              "ToolInput": null,
              "ToolResult": "Context compaction failed: prompt too long",
              "IsPartial": false,
              "MessageId": "#id2",
              "Phase": null,
              "MessageUid": "#id1",
              "PermissionMode": null,
              "RequestId": null,
              "Kind": null,
              "Permission": null,
              "Decision": null,
              "ParentToolUseId": null,
              "TurnOrigin": null
            },
            {
              "Type": "tool_use",
              "Content": null,
              "ToolName": "ContextCompaction",
              "ToolInput": null,
              "ToolResult": null,
              "IsPartial": false,
              "MessageId": "#id3",
              "Phase": null,
              "MessageUid": "#id1",
              "PermissionMode": null,
              "RequestId": null,
              "Kind": null,
              "Permission": null,
              "Decision": null,
              "ParentToolUseId": null,
              "TurnOrigin": null
            },
            {
              "Type": "tool_result",
              "Content": "Context compacted (manual): 50,000 tokens before",
              "ToolName": null,
              "ToolInput": null,
              "ToolResult": "Context compacted (manual): 50,000 tokens before",
              "IsPartial": false,
              "MessageId": "#id3",
              "Phase": null,
              "MessageUid": "#id1",
              "PermissionMode": null,
              "RequestId": null,
              "Kind": null,
              "Permission": null,
              "Decision": null,
              "ParentToolUseId": null,
              "TurnOrigin": null
            },
            {
              "Type": "status",
              "Content": "idle",
              "ToolName": null,
              "ToolInput": null,
              "ToolResult": null,
              "IsPartial": false,
              "MessageId": null,
              "Phase": null,
              "MessageUid": null,
              "PermissionMode": null,
              "RequestId": null,
              "Kind": null,
              "Permission": null,
              "Decision": null,
              "ParentToolUseId": null,
              "TurnOrigin": null
            }
          ],
          "stored": [
            {
              "Role": "user",
              "EventType": "text",
              "Content": "work",
              "ToolName": null,
              "ToolInput": null,
              "ToolResult": null,
              "MessageId": null,
              "MessageUid": "user-1",
              "Phase": null,
              "ParentToolUseId": null,
              "TurnOriginJson": null,
              "PromptUuid": "#id4",
              "RolledBack": false,
              "AttachmentsJson": null
            },
            {
              "Role": "assistant",
              "EventType": "tool_use",
              "Content": null,
              "ToolName": "ContextCompaction",
              "ToolInput": null,
              "ToolResult": null,
              "MessageId": "#id0",
              "MessageUid": "#id1",
              "Phase": null,
              "ParentToolUseId": null,
              "TurnOriginJson": null,
              "PromptUuid": null,
              "RolledBack": false,
              "AttachmentsJson": null
            },
            {
              "Role": "assistant",
              "EventType": "tool_result",
              "Content": "Context compacted (auto): 269,294 -\u003E 17,181 tokens",
              "ToolName": null,
              "ToolInput": null,
              "ToolResult": "Context compacted (auto): 269,294 -\u003E 17,181 tokens",
              "MessageId": "#id0",
              "MessageUid": "#id1",
              "Phase": null,
              "ParentToolUseId": null,
              "TurnOriginJson": null,
              "PromptUuid": null,
              "RolledBack": false,
              "AttachmentsJson": null
            },
            {
              "Role": "assistant",
              "EventType": "tool_use",
              "Content": null,
              "ToolName": "ContextCompaction",
              "ToolInput": null,
              "ToolResult": null,
              "MessageId": "#id2",
              "MessageUid": "#id1",
              "Phase": null,
              "ParentToolUseId": null,
              "TurnOriginJson": null,
              "PromptUuid": null,
              "RolledBack": false,
              "AttachmentsJson": null
            },
            {
              "Role": "assistant",
              "EventType": "tool_result",
              "Content": "Context compaction failed: prompt too long",
              "ToolName": null,
              "ToolInput": null,
              "ToolResult": "Context compaction failed: prompt too long",
              "MessageId": "#id2",
              "MessageUid": "#id1",
              "Phase": null,
              "ParentToolUseId": null,
              "TurnOriginJson": null,
              "PromptUuid": null,
              "RolledBack": false,
              "AttachmentsJson": null
            },
            {
              "Role": "assistant",
              "EventType": "tool_use",
              "Content": null,
              "ToolName": "ContextCompaction",
              "ToolInput": null,
              "ToolResult": null,
              "MessageId": "#id3",
              "MessageUid": "#id1",
              "Phase": null,
              "ParentToolUseId": null,
              "TurnOriginJson": null,
              "PromptUuid": null,
              "RolledBack": false,
              "AttachmentsJson": null
            },
            {
              "Role": "assistant",
              "EventType": "tool_result",
              "Content": "Context compacted (manual): 50,000 tokens before",
              "ToolName": null,
              "ToolInput": null,
              "ToolResult": "Context compacted (manual): 50,000 tokens before",
              "MessageId": "#id3",
              "MessageUid": "#id1",
              "Phase": null,
              "ParentToolUseId": null,
              "TurnOriginJson": null,
              "PromptUuid": null,
              "RolledBack": false,
              "AttachmentsJson": null
            },
            {
              "Role": "assistant",
              "EventType": "text",
              "Content": "Back to work.",
              "ToolName": null,
              "ToolInput": null,
              "ToolResult": null,
              "MessageId": "claude-message-1:0",
              "MessageUid": "#id1",
              "Phase": "final_answer",
              "ParentToolUseId": null,
              "TurnOriginJson": null,
              "PromptUuid": null,
              "RolledBack": false,
              "AttachmentsJson": null
            },
            {
              "Role": "assistant",
              "EventType": "status",
              "Content": "idle",
              "ToolName": null,
              "ToolInput": null,
              "ToolResult": null,
              "MessageId": null,
              "MessageUid": null,
              "Phase": null,
              "ParentToolUseId": null,
              "TurnOriginJson": null,
              "PromptUuid": null,
              "RolledBack": false,
              "AttachmentsJson": null
            }
          ]
        }
        """;

    private static string Canonical(List<ClaudeStreamEvent> live, List<ClaudeMessageRecord> stored)
    {
        List<ClaudeStreamEvent> events;
        lock (live) events = [.. live];
        var text = JsonSerializer.Serialize(new
        {
            live = events,
            stored = stored.Select(m => new
            {
                m.Role, m.EventType, m.Content, m.ToolName, m.ToolInput, m.ToolResult, m.MessageId, m.MessageUid,
                m.Phase, m.ParentToolUseId, m.TurnOriginJson, m.PromptUuid, m.RolledBack, m.AttachmentsJson,
            }),
        }, new JsonSerializerOptions { WriteIndented = true });
        var ids = events.SelectMany(e => new[] { e.MessageId, e.MessageUid })
            .Concat(stored.SelectMany(m => new[] { m.MessageId, m.MessageUid, m.PromptUuid }))
            .Where(value => value is { Length: >= 32 }).Distinct().ToList();
        for (var i = 0; i < ids.Count; i++)
            text = text.Replace(ids[i]!, $"#id{i}");
        return text.ReplaceLineEndings("\n");
    }

    private (ClaudeSessionService Service, ClaudeBackgroundWorkTests.RecordingStore Store) Service()
    {
        var claudePath = Path.Combine(_root, "claude.exe");
        if (!File.Exists(claudePath)) File.WriteAllText(claudePath, "");
        var store = new ClaudeBackgroundWorkTests.RecordingStore();
        var service = new ClaudeSessionService(new ClaudeConfig { ClaudePath = claudePath },
            new ClaudeBackgroundWorkTests.MemoryJobTracker(), store, new ClaudeBackgroundWorkTests.NullQualityModes(),
            () => null, (_, _) => { }, action => action());
        service.LaunchSessionProcess = HostSeams.From(_ =>
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = TestProcesses.StdinSink,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            _processes.Add(process);
            return process;
        });
        return (service, store);
    }

    private static ClaudeSessionRecord Record(string id, string? nativeId, string project, int messages, string status = "Stopped") => new()
    {
        Id = id, ProjectName = "work", ProjectPath = project, Status = status, StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
        ClaudeSessionId = nativeId, MessageCount = messages, Model = "opus", AccessLevel = SessionAccessLevels.Auto,
    };

    private static string MessageStart(long read, long written, long fiveMinute = 0, long oneHour = 0, string? parentToolUseId = null)
        => Json(new
        {
            type = "stream_event", session_id = "c1", parent_tool_use_id = parentToolUseId,
            @event = new
            {
                type = "message_start",
                message = new
                {
                    id = "msg_" + Guid.NewGuid().ToString("N"),
                    usage = new
                    {
                        input_tokens = 3, cache_read_input_tokens = read, cache_creation_input_tokens = written,
                        cache_creation = new { ephemeral_5m_input_tokens = fiveMinute, ephemeral_1h_input_tokens = oneHour },
                        output_tokens = 1,
                    },
                },
            },
        });

    // --- harness ---

    private async Task<(ClaudeSessionService Service, ClaudeBackgroundWorkTests.RecordingStore Store,
        List<ClaudeStreamEvent> Live, string Id)> StartTurn()
    {
        var claudePath = Path.Combine(_root, "claude.exe");
        if (!File.Exists(claudePath)) File.WriteAllText(claudePath, "");
        var store = new ClaudeBackgroundWorkTests.RecordingStore();
        var service = new ClaudeSessionService(new ClaudeConfig { ClaudePath = claudePath },
            new ClaudeBackgroundWorkTests.MemoryJobTracker(), store, new ClaudeBackgroundWorkTests.NullQualityModes(),
            () => null, (_, _) => { }, action => action());
        service.LaunchSessionProcess = HostSeams.From(_ =>
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = TestProcesses.StdinSink,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            _processes.Add(process);
            return process;
        });
        var live = new List<ClaudeStreamEvent>();
        service.StreamEvent += (_, e) => { lock (live) live.Add(e); };
        var info = service.StartSession(_root, "opus", "owner", null, null, "high", null, null, null,
            JobProvenance.DirectRedCompute("POST", "/ai-session/sessions", new JobBeneficiary("user", "owner"), "request-1", null));
        Assert.NotNull(info);
        Assert.True(await service.SendInput(info!.Id, [SessionInputPart.TextPart("work")], messageUid: "user-1"));
        Feed(service, info.Id, Json(new { type = "system", subtype = "init", session_id = "c1", model = "opus" }));
        return (service, store, live, info.Id);
    }

    private static void Feed(ClaudeSessionService service, string id, params string[] lines)
    {
        foreach (var line in lines)
            Assert.True(service.ProcessOutputLine(id, line));
    }

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static string Status(string? status, string? compactResult = null, string? compactError = null,
        string? permissionMode = null)
    {
        var line = new Dictionary<string, object?>
        {
            ["type"] = "system", ["subtype"] = "status", ["status"] = status,
            ["session_id"] = "c1", ["uuid"] = Guid.NewGuid().ToString(),
        };
        if (permissionMode is not null) line["permissionMode"] = permissionMode;
        if (compactResult is not null) line["compact_result"] = compactResult;
        if (compactError is not null) line["compact_error"] = compactError;
        return Json(line);
    }

    private static string Boundary(string trigger, long preTokens, long? postTokens, string? uuid = null)
    {
        var metadata = new Dictionary<string, object> { ["trigger"] = trigger, ["pre_tokens"] = preTokens };
        if (postTokens is { } post) metadata["post_tokens"] = post;
        return Json(new
        {
            type = "system", subtype = "compact_boundary", session_id = "c1",
            uuid = uuid ?? Guid.NewGuid().ToString(), compact_metadata = metadata,
        });
    }

    private static string TextDelta(string text) => Json(new
    {
        type = "stream_event", session_id = "c1",
        @event = new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text } },
    });

    private static string Result() =>
        """{"type":"result","subtype":"success","is_error":false,"result":"Done.","total_cost_usd":0.01}""";

    public void Dispose()
    {
        foreach (var process in _processes)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
        }
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}
