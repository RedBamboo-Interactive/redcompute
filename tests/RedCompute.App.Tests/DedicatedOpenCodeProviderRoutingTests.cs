using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using RedCompute.App.Api.Endpoints;
using RedCompute.App.Services;
using RedCompute.Core.Capabilities;
using RedCompute.Core.Configuration;
using RedCompute.Core.Jobs;
using RedCompute.Core.Providers;
using RedCompute.Core.Sessions;
using RedCompute.Plugin.OpenCode;
using RedCompute.PluginSdk;
using RedCompute.Tests;
using Xunit;
using MemoryJobTracker = RedCompute.App.Tests.ClaudeDeveloperInstructionsTests.MemoryJobTracker;

namespace RedCompute.App.Tests;

/// <summary>
/// Two OpenCode providers on one machine: the shared <c>opencode</c> instance and a dedicated one with
/// its own binary. Both share opencode.db, and every session belongs to exactly one of them. The same
/// contract as <see cref="DedicatedClaudeProviderRoutingTests"/>. A scratch database, never the installed one.
/// </summary>
[Collection("Plugin database path")]
public sealed class DedicatedOpenCodeProviderRoutingTests : IDisposable
{
    private const string Pro = "opencode-pro";
    private readonly ProbeHarness _probe = new("opencode-dedicated");
    private readonly string _databasePath = OpenCodeDbContext.DbPath;
    private readonly List<OpenCodeProvider> _instances = [];

    public DedicatedOpenCodeProviderRoutingTests()
    {
        OpenCodeDbContext.DbPath = Path.Combine(_probe.Root, "opencode.db");
        using var db = new OpenCodeDbContext();
        db.Initialize();
    }

    public void Dispose()
    {
        // Before the path goes back: an exiting process still writes its session's row.
        foreach (var instance in _instances) instance.StopAsync().GetAwaiter().GetResult();
        OpenCodeDbContext.DbPath = _databasePath;
        SqliteConnection.ClearAllPools();
        _probe.Dispose();
    }

    /// <summary>
    /// The reported failure: the shared instance found the dedicated session's row, was taken for its
    /// owner and refused every message (<c>provider_rejected</c>), and a stop left the process alive.
    /// </summary>
    [WindowsTheory("Uses the OpenCode stand-in process and Windows session containment")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_message_and_a_stop_reach_the_dedicated_instance_whichever_is_listed_first(bool sharedFirst)
    {
        var shared = Instance(null, "opencode");
        var pro = Instance(Pro, "opencode-managed");
        var registry = Registry(sharedFirst ? [shared, pro] : [pro, shared]);
        UnifiedSessionInfo? onPro = null, onShared = null;
        await _probe.RunAsync(async () => onPro = await Start(pro, Pro));
        await _probe.RunAsync(async () => onShared = await Start(shared, "opencode-default"));

        foreach (var (session, owner) in new[] { (onPro!, pro), (onShared!, shared) })
        {
            var (found, info) = UnifiedSessionEndpoints.FindSessionAcrossProviders(registry, session.Id);
            var sent = await found!.TrySendInputAsync(session.Id, [SessionInputPart.TextPart("hello")], messageUid: "m-" + session.Id);
            Assert.True(sent.Status == SessionInputDeliveryStatus.Accepted, sent.ErrorCode);
            Assert.Same(owner, found);
            Assert.Equal(session.ProviderEntity, info!.ProviderEntity);
            Assert.Same(owner, UnifiedSessionEndpoints.FindSessionOwner(registry.FindProviders<ISessionProvider>(), "opencode", session.Id));
        }

        var process = Process.GetProcessById(_probe.Launches.Single(l => l.Name == "opencode-managed").Pid);
        await UnifiedSessionEndpoints.FindSessionAcrossProviders(registry, onPro!.Id).provider!.StopSessionAsync(onPro.Id);
        Assert.True(process.WaitForExit(10_000), "the dedicated process outlived its stop");
        await shared.StopSessionAsync(onShared!.Id);
    }

    [Fact]
    public void Each_instance_lists_and_recovers_only_its_own_sessions()
    {
        var shared = Instance(null, "opencode");
        var pro = Instance(Pro, "opencode-managed");
        Save(shared, "everyday", "Idle", "opencode-default");
        Save(pro, "dedicated", "Idle", Pro);

        Assert.Equal(["everyday"], shared.GetSessions(50, includeDismissed: true).Select(s => s.Id));
        Assert.Equal(["dedicated"], pro.GetSessions(50, includeDismissed: true).Select(s => s.Id));
        shared.DismissSession("dedicated");
        Save(shared, "dedicated", "Stopped", Pro);
        Assert.False(pro.GetSessions(50, includeDismissed: true).Single().Dismissed);
        Assert.Equal("Idle", Status("dedicated"));

        // Recovery at startup stops what a crash left running: never another instance's sessions.
        Instance(null, "opencode");
        Assert.Equal(("Stopped", "Idle"), (Status("everyday"), Status("dedicated")));
        Instance(Pro, "opencode-managed");
        Assert.Equal("Stopped", Status("dedicated"));
    }

    [Fact]
    public void Sessions_from_before_owners_go_to_their_entitys_instance_and_the_rest_stay_shared()
    {
        var shared = Instance(null, "opencode");
        Save(shared, "old-pro", "Stopped", "OpenCode-Pro");
        Save(shared, "old-shared", "Stopped", "opencode-default");
        Save(shared, "old-default", "Stopped", null);

        var pro = Instance(Pro, "opencode-managed");

        Assert.Equal(["old-pro"], pro.GetSessions(50, includeDismissed: true).Select(s => s.Id));
        Assert.Equal(["old-default", "old-shared"], shared.GetSessions(50, includeDismissed: true).Select(s => s.Id).Order());
    }

    private OpenCodeProvider Instance(string? dedicated, string binary)
    {
        var path = _probe.Install(binary, new JsonObject
        {
            ["rpc"] = new JsonObject
            {
                ["results"] = new JsonObject
                {
                    ["session/new"] = new JsonObject { ["sessionId"] = "native-" + binary },
                    ["session/prompt"] = new JsonObject { ["stopReason"] = "cancelled" },
                },
            },
        });
        var provider = new OpenCodeProvider(new ProviderConfig
        {
            Type = "OpenCode",
            RuntimeBinding = dedicated is null ? "shared" : "dedicated",
            EntitySlug = dedicated ?? "opencode-default",
            Extra = new() { ["OpenCodePath"] = path, ["OpenCodeDataHome"] = _probe.Root },
        }, "ai-session", new MemoryJobTracker(), (_, _) => { });
        Service(provider).ReadEnabledMcpServers = _ => Task.FromResult(Array.Empty<string>());
        _instances.Add(provider);
        return provider;
    }

    private async Task<UnifiedSessionInfo?> Start(OpenCodeProvider provider, string entity)
        => await provider.StartSessionAsync(_probe.Root, null, "owner", null, null, null, null, null, null, null, entity,
            null, JobProvenance.DirectRedCompute("POST", "/ai-session/sessions", new JobBeneficiary("user", "owner"), "request-1", null), null);

    private static OpenCodeSessionService Service(OpenCodeProvider provider)
        => (OpenCodeSessionService)Field("_opencode").GetValue(provider)!;

    private static FieldInfo Field(string name)
        => typeof(OpenCodeProvider).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void Save(OpenCodeProvider provider, string id, string status, string? entity)
        => ((OpenCodeSessionStore)Field("_store").GetValue(provider)!).SaveSession(new OpenCodeSessionRecord
        {
            Id = id, ProjectName = "P", ProjectPath = "T:/p", Status = status, ProviderEntity = entity, StartedAt = DateTimeOffset.UtcNow,
        });

    private static string? Status(string id)
    {
        using var db = new OpenCodeDbContext();
        return db.Sessions.Find(id)?.Status;
    }

    private static CapabilityRegistry Registry(OpenCodeProvider[] providers)
    {
        var registry = new CapabilityRegistry();
        registry.Register("ai-session", new CapabilityDefinition { Slug = "ai-session", DisplayName = "AI Session" },
            new CapabilityConfig(), providers.Select((p, i) => ($"p{i}", (IBackendProvider)p)).ToDictionary(p => p.Item1, p => p.Item2), "p0");
        return registry;
    }
}
