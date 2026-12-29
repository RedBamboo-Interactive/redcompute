using RedCompute.App.Services;
using RedCompute.App.Services.SessionArtifacts;
using RedCompute.Core.Sessions;
using Xunit;

namespace RedCompute.App.Tests;

public sealed class SessionOutlineTests
{
    private readonly List<UnifiedMessageRecord> _records = [];
    private readonly SessionArtifactIndex _index = new();

    private void Add(string role, string? content, string eventType = "text", string? attachmentsJson = null, string? parent = null)
    {
        var id = _records.Count == 0 ? 1 : _records[^1].Id + 1;
        _records.Add(new UnifiedMessageRecord
        {
            Id = id, SessionId = "s1", Role = role, EventType = eventType, Content = content, MessageUid = $"m{id}",
            Sequence = id, Epoch = "e", AttachmentsJson = attachmentsJson, ParentToolUseId = parent,
            Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(id),
        });
    }

    private async Task<IReadOnlyList<SessionOutlineItem>> OutlineAsync()
        => (await _index.OutlineAsync("s1", "e", (after, _) =>
        {
            var page = _records.Where(record => record.Id > after).Take(3).ToList();
            return Task.FromResult(new TranscriptPageReadResult(
                page, page.FirstOrDefault()?.Id, page.LastOrDefault()?.Id, after > 0,
                page.Count > 0 && _records[^1].Id > page[^1].Id));
        }, CancellationToken.None)).Items;

    [Fact]
    public async Task Counts_the_work_and_words_between_a_persons_messages_across_pages_and_later_reads()
    {
        Add("assistant", "said before anyone wrote");
        Add("user", "<nova-context a=\"b\">hidden</nova-context>\nFix   the\nmap");
        Add("assistant", "thinking is not text", "thinking");
        Add("assistant", null, "tool_use");
        Add("user", null, "tool_result");
        Add("assistant", null, "tool_use");
        Add("assistant", "It is fixed now.");
        Add("user", "Thanks");

        var items = await OutlineAsync();
        Assert.Equal([("m2", "Fix the map", 2, 4), ("m8", "Thanks", 0, 0)],
            items.Select(item => (item.MessageUid!, item.Preview, item.Steps, item.Words)));

        Add("assistant", "Any time");
        Assert.Equal(2, (await OutlineAsync())[^1].Words);
    }

    [Fact]
    public async Task Notes_events_and_subagent_prompts_are_not_messages_a_person_wrote()
    {
        Add("user", "Carry on");
        Add("user", "<nova-event type=\"note\" from-agent=\"nova\">from another discussion</nova-event>");
        Add("user", "<task-notification>done</task-notification>");
        Add("user", "Search the repository", parent: "tool-1");
        Add("assistant", null, "tool_use");

        var item = Assert.Single(await OutlineAsync());
        Assert.Equal(("Carry on", 1), (item.Preview, item.Steps));
    }

    [Fact]
    public async Task A_continuation_or_retry_RedCompute_wrote_is_not_a_message_but_its_work_still_counts()
    {
        Add("user", "Run it overnight", attachmentsJson: """{"metadata":{"source":"user-message"}}""");
        Add("user", "<restart-continuation>Carry on</restart-continuation>", attachmentsJson: """{"metadata":{"source":"restart-continuation"}}""");
        Add("assistant", null, "tool_use");
        Add("user", "<transient-retry>Again</transient-retry>", attachmentsJson: """{"metadata":{"source":"transient-retry"}}""");
        Add("assistant", null, "tool_use");
        Add("user", "What does <restart-continuation> mean?", attachmentsJson: "not json");

        Assert.Equal([("Run it overnight", 2), ("What does <restart-continuation> mean?", 0)],
            (await OutlineAsync()).Select(item => (item.Preview, item.Steps)));
    }

    [Fact]
    public async Task Lists_the_first_images_counts_them_all_and_bounds_the_preview()
    {
        var attachments = string.Join(",", Enumerable.Range(1, 3).Select(i =>
            $$"""{"id":"a{{i}}","kind":"image","name":"p.png","mediaType":"image/png","size":9,"downloadUrl":"/ai-session/input-attachments/a{{i}}"}"""));
        Add("user", "![x](/api/assets/one.png) " + new string('w', 300), attachmentsJson: $$"""{"attachments":[{{attachments}}]}""");
        Add("user", "", attachmentsJson: $$"""{"attachments":[{{attachments}}]}""");

        var items = await OutlineAsync();
        Assert.Equal(new string('w', 200), items[0].Preview);
        Assert.Equal(["/api/assets/one.png", "/ai-session/input-attachments/a1", "/ai-session/input-attachments/a2"], items[0].Images);
        Assert.Equal(4, items[0].ImageCount);
        Assert.Equal(("", 3), (items[1].Preview, items[1].ImageCount));
    }

    [Fact]
    public async Task Shares_one_scan_with_the_artifacts_and_empties_with_a_cleared_transcript()
    {
        Add("user", "[a](https://a.example.com/)");
        await OutlineAsync();
        var reads = new List<long>();
        var artifacts = await _index.QueryAsync("s1", "e", (after, _) =>
        {
            reads.Add(after);
            return Task.FromResult(new TranscriptPageReadResult([], null, null, true, false));
        }, new SessionArtifactFilter(), CancellationToken.None);
        Assert.Equal([1L], reads);
        Assert.Single(artifacts.Items);

        _records.Clear();
        _records.Add(new UnifiedMessageRecord { Id = 9, SessionId = "s1", Role = "user", EventType = "text", Content = "again", Sequence = 0, Epoch = "e" });
        Assert.Equal("again", Assert.Single(await OutlineAsync()).Preview);
    }
}
