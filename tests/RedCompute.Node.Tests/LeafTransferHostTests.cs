using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Node.Transfer;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Noise;
using RedCompute.NodeLink.Transfer;
using RedCompute.Tests;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// Transfer ownership, slice 1a, on the node: <c>leaf.transfer.v1</c> is negotiated only with the owner's local permission,
/// a server that armed it and a pinned, encrypted link; <see cref="TransferHost"/>'s prepare-receiver refusals and progress;
/// the setup code; and the <c>transfer.http</c> proxy (bodies byte for byte, only allowed headers and operations, no
/// credential in any log). The machine side (download, installer, probe) and the receiver are fakes.
/// </summary>
public sealed class LeafTransferHostTests : AssetStoreRig
{
    private const string Version = "1.4.2";
    private const string InstallerUrl = LeafTransferProtocol.OfficialInstallerPrefix + "redleaf-abc123/install.sh";
    private const string SetupCode = "7K2M-QX4R-9TBW-H3NP";
    private const string R2Secret = "r2-secret-0f9e8d7c6b5a4f3e2d1c";
    private static readonly byte[] Installer = Encoding.UTF8.GetBytes("#!/bin/sh\necho fake installer\n");
    private static readonly string InstallerSha = Convert.ToHexStringLower(SHA256.HashData(Installer));

    private readonly FakeRunner _runner = new();
    private readonly FakeReceiver _receiver = new();
    private string _os = "linux";
    private volatile bool _armed = true;
    private IReadOnlyList<MissingPackage> _missing = [];

    private ReceiverLayout Layout => new(Path.Combine(_home.Root, "receiver"), Path.Combine(_home.Root, "receiver-home"));

    private TransferHostOptions Options => new()
    {
        Os = _os,
        Arch = "x64",
        Runner = _runner,
        ReceiverHandler = _receiver,
        Disk = _ => (123_456_789L, 987_654_321L),
        MissingPackages = () => _missing,
        DisarmGrace = _grace,
    };

    /// <summary>Zero stops at the unarmed session (most tests); the grace tests set a real one before the agent starts.</summary>
    private TimeSpan _grace = TimeSpan.Zero;

    // ================================================================= gating

    [Fact]
    public async Task Without_the_owners_permission_the_hello_lists_no_transfer_feature()
    {
        var session = await StartTransferAsync(serverOffers: true);
        Assert.False(session.HasFeature(LinkFeatures.LeafTransferV1));
        var refused = await Assert.ThrowsAsync<LinkRpcException>(() => session.CallAsync(LeafTransferProtocol.DescribeMethod, new JsonObject()));
        Assert.Equal(LinkErrorCodes.MethodNotAllowed, refused.Code);
        var forward = await Assert.ThrowsAsync<ForwardException>(() => Restore(session, """{"operation":"status"}"""));
        Assert.Equal(ForwardErrorCodes.Unsupported, forward.Code);

        // The owner allows it locally; the next hello lists it.
        Allow();
        session = await ReloadAsync();
        Assert.True(session.HasFeature(LinkFeatures.LeafTransferV1));
        var described = await session.CallAsync(LeafTransferProtocol.DescribeMethod, new JsonObject());
        Assert.Equal("linux", described.GetProperty("os").GetString());
    }

    [Fact]
    public async Task A_server_that_did_not_arm_a_transfer_negotiates_nothing()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: false);
        Assert.False(session.HasFeature(LinkFeatures.LeafTransferV1));
        var refused = await Assert.ThrowsAsync<LinkRpcException>(() => session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams()));
        Assert.Equal(LinkErrorCodes.MethodNotAllowed, refused.Code);
        // A transfer.http OPEN on that link is refused like any class the link did not negotiate.
        var open = await Assert.ThrowsAsync<LinkChannelResetException>(() => session.OpenChannelAsync(
            new ChannelOpenRequest(ChannelClasses.TransferHttp.Name, Meta: ForwardOpen.Http(LeafTransferProtocol.ReceiverRuntime, "POST",
                LeafTransferProtocol.RestorePath, "", [], 2).ToMeta()), new IgnoringHandler()));
        Assert.Equal(LinkErrorCodes.ClassNotSupported, open.Code);
        Assert.Equal(0, _runner.Downloads);
    }

    [Fact]
    public async Task An_unpinned_plaintext_link_never_lists_it()
    {
        Allow();
        var env = _home.Environment();
        var state = env.StateStore.Load();
        env.StateStore.Save(state with { Pairing = state.Pairing! with { LinkPin = null } });
        var session = await StartTransferAsync(serverOffers: true, secure: false);
        Assert.Null(session.PeerStaticKey);
        Assert.False(session.HasFeature(LinkFeatures.LeafTransferV1));
    }

    [Fact]
    public async Task Withdrawing_the_permission_refuses_at_once_on_a_live_link()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        Assert.True(session.HasFeature(LinkFeatures.LeafTransferV1));
        LeafTransferPermission.Set(_home.Host, _home.Paths, false, DateTimeOffset.UtcNow);
        var refused = await Assert.ThrowsAsync<LinkRpcException>(() => session.CallAsync(LeafTransferProtocol.DescribeMethod, new JsonObject()));
        Assert.Equal(LeafTransferErrors.NotAllowed, refused.Code);
    }

    [Fact]
    public void The_install_flags_record_keep_and_withdraw_the_permission()
    {
        var commands = new NodeCommands(_home.Environment(), new StringWriter());
        Assert.False(commands.ApplyLeafTransferPermission(new Dictionary<string, string?>()));
        Assert.True(commands.ApplyLeafTransferPermission(new Dictionary<string, string?> { ["allow-leaf-transfer"] = null }));
        // An install (an upgrade) with neither flag keeps the owner's answer.
        Assert.True(commands.ApplyLeafTransferPermission(new Dictionary<string, string?> { ["keep-running-when-logged-out"] = null }));
        Assert.True(LeafTransferPermission.IsAllowed(_home.Paths));
        Assert.False(commands.ApplyLeafTransferPermission(new Dictionary<string, string?> { ["disallow-leaf-transfer"] = null }));
        Assert.False(LeafTransferPermission.IsAllowed(_home.Paths));
        var both = Assert.Throws<NodeCommandException>(() => commands.ApplyLeafTransferPermission(
            new Dictionary<string, string?> { ["allow-leaf-transfer"] = null, ["disallow-leaf-transfer"] = null }));
        Assert.Equal(NodeExitCodes.Usage, both.ExitCode);
    }

    [Fact]
    public async Task Install_with_both_flags_is_a_usage_error_before_anything_changes()
    {
        var output = new StringWriter();
        var code = await new NodeCommands(_home.Environment(), output, () => new RedCompute.Node.Install.IsolatedInstallPlatform(_home.Paths, _home.Host))
            .RunAsync(["install", "--allow-leaf-transfer", "--disallow-leaf-transfer"], CancellationToken.None);
        Assert.Equal(NodeExitCodes.Usage, code);
        Assert.False(File.Exists(_home.Paths.TransferPermissionFile));
    }

    [Fact]
    public async Task A_former_node_zero_provisions_one_session_worker_for_claude_code_and_codex()
    {
        var checkouts = Directory.CreateDirectory(Path.Combine(_home.Root, "checkouts")).FullName;
        var commands = new NodeCommands(_home.Environment(), new StringWriter());
        Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["runtime", "provision", "ai-session.v1", "--port", "18820",
            "--api-port", "18821", "--providers", "codex,opencode"], CancellationToken.None));
        Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["runtime", "provision", "ai-session.v1", "--port", "18820",
            "--api-port", "18821", "--providers", "codex,codex"], CancellationToken.None));
        Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["runtime", "provision", "ai-session.v1", "--port", "18820",
            "--api-port", "18821", "--providers", "codex,"], CancellationToken.None));

        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["runtime", "provision", "ai-session.v1", "--port", "18820",
            "--api-port", "18821", "--repositories", checkouts, "--providers", "claude-code,codex"], CancellationToken.None));
        var config = JsonSerializer.Deserialize<RedCompute.Core.Configuration.RedComputeConfig>(
            File.ReadAllText(Path.Combine(_home.Paths.Data, "session-workers", "sessions", "config.json")))!;
        Assert.Equal(["claude-code", "codex"], config.RemoteSessionRuntime!.ManagedProviderInstances);
        var sessions = config.Capabilities["ai-session"];
        Assert.Equal("claude-code", sessions.ActiveProvider);
        Assert.Equal("ClaudeCode", sessions.Providers["claude-code"].Type);
        Assert.Equal("Codex", sessions.Providers["codex"].Type);

        // The same settings again are a no-op; another provider set never rewrites the installed worker.
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["runtime", "provision", "ai-session.v1", "--port", "18820",
            "--api-port", "18821", "--repositories", checkouts, "--providers", "claude-code,codex"], CancellationToken.None));
        Assert.NotEqual(NodeExitCodes.Ok, await commands.RunAsync(["runtime", "provision", "ai-session.v1", "--port", "18820",
            "--api-port", "18821", "--repositories", checkouts], CancellationToken.None));
        Assert.Equal(["claude-code", "codex"], JsonSerializer.Deserialize<RedCompute.Core.Configuration.RedComputeConfig>(
            File.ReadAllText(Path.Combine(_home.Paths.Data, "session-workers", "sessions", "config.json")))!.RemoteSessionRuntime!.ManagedProviderInstances);

        // Naming the old RedCompute's data root is the one change allowed: the worker then takes its sessions over.
        var registry = new RedCompute.Node.Runtimes.RuntimeRegistry(_home.Host, _home.Paths);
        Assert.False(registry.Load().Single().ResumesCarriedSessions);
        Assert.Equal(NodeExitCodes.Usage, await commands.RunAsync(["runtime", "provision", "ai-session.v1", "--port", "18820",
            "--api-port", "18821", "--repositories", checkouts, "--providers", "claude-code,codex",
            "--carried-data-root", Path.Combine(_home.Root, "missing")], CancellationToken.None));
        var oldRoot = Directory.CreateDirectory(Path.Combine(_home.Root, "old-redcompute")).FullName;
        Assert.Equal(NodeExitCodes.Ok, await commands.RunAsync(["runtime", "provision", "ai-session.v1", "--port", "18820",
            "--api-port", "18821", "--repositories", checkouts, "--providers", "claude-code,codex",
            "--carried-data-root", oldRoot], CancellationToken.None));
        Assert.Equal(oldRoot, JsonSerializer.Deserialize<RedCompute.Core.Configuration.RedComputeConfig>(
            File.ReadAllText(Path.Combine(_home.Paths.Data, "session-workers", "sessions", "config.json")))!.RemoteSessionRuntime!.CarriedDataRoot);
        var worker = registry.Load().Single();
        Assert.True(worker is { ResumesCarriedSessions: true, Executable: null, KeepRunning: false });
    }

    // ================================================================= describe and prepare-receiver

    [Fact]
    public async Task Describe_reports_the_machine_its_disk_and_no_receiver()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        var described = JsonNode.Parse((await session.CallAsync(LeafTransferProtocol.DescribeMethod, new JsonObject())).GetRawText())!;
        Assert.Equal("linux", described["os"]!.GetValue<string>());
        Assert.Equal("x64", described["arch"]!.GetValue<string>());
        var receiver = described["receiver"]!;
        Assert.True(receiver["supported"]!.GetValue<bool>());
        Assert.Equal(123_456_789L, receiver["freeBytes"]!.GetValue<long>());
        Assert.False(receiver["installed"]!.GetValue<bool>());
        Assert.Null(receiver["version"]);
        Assert.Equal(18804, receiver["port"]!.GetValue<int>());
        Assert.Null(described["publicOrigin"]); // no server domain given
        Assert.DoesNotContain(_home.Root, described.ToJsonString()); // no local path goes to the server
    }

    [Fact]
    public async Task Describe_lists_the_receiver_prerequisites_this_machine_lacks()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        var none = JsonNode.Parse((await session.CallAsync(LeafTransferProtocol.DescribeMethod, new JsonObject())).GetRawText())!;
        Assert.Empty(none["receiver"]!["missingPackages"]!.AsArray()); // present and empty: nothing is missing

        _missing = ReceiverPrerequisites.Missing(tool => tool is not "python3", () => true, _ => false);
        var described = JsonNode.Parse((await session.CallAsync(LeafTransferProtocol.DescribeMethod, new JsonObject())).GetRawText())!;
        var missing = described["receiver"]!["missingPackages"]!.AsArray();
        Assert.Equal(["python3", "libfontconfig.so.1"], missing.Select(item => item!["library"]!.GetValue<string>()));
        Assert.Equal("libfontconfig1", missing[1]!["apt"]!.GetValue<string>());
        Assert.Equal("fontconfig", missing[1]!["dnf"]!.GetValue<string>());
        Assert.Equal("fontconfig", missing[1]!["pacman"]!.GetValue<string>());
        Assert.Equal("python", missing[0]!["pacman"]!.GetValue<string>());
    }

    [Fact]
    public async Task Describe_leaves_the_field_out_where_no_receiver_can_be_installed()
    {
        Allow();
        _os = "windows";
        _missing = ReceiverPrerequisites.All;
        var session = await StartTransferAsync(serverOffers: true);
        var described = JsonNode.Parse((await session.CallAsync(LeafTransferProtocol.DescribeMethod, new JsonObject())).GetRawText())!;
        Assert.False(described["receiver"]!["supported"]!.GetValue<bool>());
        Assert.Null(described["receiver"]!["missingPackages"]);
    }

    [Theory]
    [InlineData(true, true, true, "")]
    [InlineData(false, true, true, "fusermount3,tar,sha256sum,python3,mktemp")]
    [InlineData(true, false, true, "fusermount3")]  // fusermount3 without /dev/fuse is still missing, as install.sh decides
    [InlineData(true, true, false, "libfontconfig.so.1")]
    public void The_prerequisites_are_the_ones_install_sh_checks(bool tools, bool fuseDevice, bool fontconfig, string expected)
    {
        var missing = ReceiverPrerequisites.Missing(_ => tools, () => fuseDevice, _ => fontconfig);
        Assert.Equal(expected, string.Join(',', missing.Select(item => item.Library)));
    }

    [Fact]
    public async Task A_failed_preparation_leaves_the_node_as_it_found_it()
    {
        Allow();
        _runner.FailWith = 1;
        var commands = new NodeCommands(_home.Environment(), new StringWriter());
        commands.ApplyPublicOrigin(new Dictionary<string, string?> { ["domain"] = "leaf.example.com" });
        var session = await StartTransferAsync(serverOffers: true);
        await session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams());
        var done = await FinishedAsync(session);
        Assert.Equal(LeafTransferErrors.InstallFailed, done.Error);
        Assert.Equal(1, _runner.Installs);
        Assert.False(Directory.Exists(Layout.DataHome));
        Assert.False(File.Exists(Layout.PublicOriginDropIn));
        Assert.False(Directory.Exists(Path.GetDirectoryName(Layout.PublicOriginDropIn)));
    }

    [Fact]
    public async Task A_failed_preparation_keeps_what_was_there_before_it()
    {
        Allow();
        _runner.FailWith = 1;
        var commands = new NodeCommands(_home.Environment(), new StringWriter());
        commands.ApplyPublicOrigin(new Dictionary<string, string?> { ["domain"] = "leaf.example.com" });
        Directory.CreateDirectory(Layout.DataHome);
        File.WriteAllText(Path.Combine(Layout.DataHome, "owners-note.txt"), "keep");
        Directory.CreateDirectory(Path.GetDirectoryName(Layout.PublicOriginDropIn)!);
        File.WriteAllText(Layout.PublicOriginDropIn, ReceiverLayout.PublicOriginDropInText("https://leaf.example.com"));
        var session = await StartTransferAsync(serverOffers: true);
        await session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams());
        Assert.Equal(LeafTransferErrors.InstallFailed, (await FinishedAsync(session)).Error);
        Assert.True(File.Exists(Path.Combine(Layout.DataHome, "owners-note.txt")));
        Assert.True(File.Exists(Layout.PublicOriginDropIn));

        // An empty folder that was already there goes, though this attempt did not create it.
        File.Delete(Path.Combine(Layout.DataHome, "owners-note.txt"));
        File.Delete(Layout.PublicOriginDropIn);
        Assert.False(Directory.Exists(Path.Combine(Layout.DataHome, "RedLeaf-Suite"))); // what the attempt added to the owner's folder is gone
        await session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams());
        Assert.Equal(LeafTransferErrors.InstallFailed, (await FinishedAsync(session)).Error);
        Assert.False(Directory.Exists(Layout.DataHome));
    }

    [Fact]
    public async Task The_owners_server_domain_is_described_and_given_to_the_receiver_it_prepares()
    {
        Allow();
        var commands = new NodeCommands(_home.Environment(), new StringWriter());
        Assert.Equal("https://leaf.example.com",
            commands.ApplyPublicOrigin(new Dictionary<string, string?> { ["domain"] = "Leaf.Example.COM" })!.Origin);
        var session = await StartTransferAsync(serverOffers: true);
        var described = JsonNode.Parse((await session.CallAsync(LeafTransferProtocol.DescribeMethod, new JsonObject())).GetRawText())!;
        Assert.Equal("https://leaf.example.com", described["publicOrigin"]!.GetValue<string>());

        await session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams());
        Assert.Equal(TransferStates.Succeeded, (await FinishedAsync(session)).State);
        Assert.Equal("https://leaf.example.com", _runner.PublicOrigins.Single());
        // The same drop-in RedLeaf's server provisioning writes, so the receiver's service knows its public origin.
        Assert.Equal("[Service]\nEnvironment=REDLEAF_PUBLIC_ORIGIN=https://leaf.example.com\n", File.ReadAllText(Layout.PublicOriginDropIn));
        Assert.EndsWith(Path.Combine(".config", "systemd", "user", "redleaf.service.d", "20-redleaf-public-origin.conf"), Layout.PublicOriginDropIn);
    }

    [Fact]
    public void The_install_domain_flags_record_keep_and_forget_the_public_origin()
    {
        var commands = new NodeCommands(_home.Environment(), new StringWriter());
        Assert.Null(commands.ApplyPublicOrigin(new Dictionary<string, string?>()));
        Assert.Equal("leaf.example.com", commands.ApplyPublicOrigin(new Dictionary<string, string?> { ["domain"] = "leaf.example.com" })!.Domain);
        // An upgrade with neither flag keeps it.
        Assert.Equal("https://leaf.example.com", commands.ApplyPublicOrigin(new Dictionary<string, string?>())!.Origin);
        Assert.Null(commands.ApplyPublicOrigin(new Dictionary<string, string?> { ["no-domain"] = null }));
        Assert.False(File.Exists(NodePublicOrigin.File(_home.Paths)));
        foreach (var bad in new[] { "localhost", "https://leaf.example.com", "leaf.example.com/x", "-a.example.com", "a..b", "" })
            Assert.Equal(NodeExitCodes.Usage, Assert.Throws<NodeCommandException>(() =>
                commands.ApplyPublicOrigin(new Dictionary<string, string?> { ["domain"] = bad })).ExitCode);
        Assert.Equal(NodeExitCodes.Usage, Assert.Throws<NodeCommandException>(() => commands.ApplyPublicOrigin(
            new Dictionary<string, string?> { ["domain"] = "leaf.example.com", ["no-domain"] = null })).ExitCode);
    }

    // ================================================================= retirement once promoted (slice 1b)

    [Fact]
    public async Task A_promoted_target_retires_its_own_pairing_locally_and_cleanly()
    {
        Allow();
        await StartTransferAsync(serverOffers: true);
        var pairing = _home.Environment().StateStore.Load().Pairing!;
        // Not this node, not this Leaf, or no receiver prepared here: refused, nothing changes.
        var other = await Assert.ThrowsAsync<NodeCommandException>(() => Agent.RetireAsync("node_01JZZZZZZZZZZZZZZZZZZZZZZZ", LeafInstallId, default));
        Assert.Equal("node_mismatch", other.Code);
        var leaf = await Assert.ThrowsAsync<NodeCommandException>(() => Agent.RetireAsync(NodeId, new string('b', 32), default));
        Assert.Equal("install_id_mismatch", leaf.Code);
        var noReceiver = await Assert.ThrowsAsync<NodeCommandException>(() => Agent.RetireAsync(NodeId, LeafInstallId, default));
        Assert.Equal("receiver_not_prepared", noReceiver.Code);
        Assert.NotNull(_home.Environment().StateStore.Load().Pairing);

        _runner.Install(Layout, Version);
        Layout.WriteMarker(new ReceiverMarker(Version, InstallerSha, "nightly", DateTimeOffset.UtcNow));
        var retired = await Agent.RetireAsync(NodeId, LeafInstallId, default);
        Assert.True(retired["retired"]!.GetValue<bool>());
        Assert.False(retired["already"]!.GetValue<bool>());
        var state = _home.Environment().StateStore.Load();
        Assert.Null(state.Pairing);
        Assert.Equal((NodeId, NodeAgent.PromotedReason), (state.Ended!.NodeId, state.Ended.Reason));
        // The keys are gone and the old server was never called (it is fenced).
        Assert.Null(new Credentials.FileKeyStore(_home.Paths).Open(pairing.KeyRef, pairing.ServerOrigin));
        Assert.Contains("became your Leaf's server", NodeCommands.DescribeStatus(NodeLifecycle.StateJson(state)));
        // Asked again (a retried kernel step): the same answer.
        Assert.True((await Agent.RetireAsync(NodeId, LeafInstallId, default))["already"]!.GetValue<bool>());
        // The receiver itself is untouched: it is the Leaf's server now, and is never stopped.
        Assert.True(File.Exists(Layout.MarkerFile));
        await Agent.Transfer.Settled;
        Assert.True(_runner.Running);
        Assert.Empty(_runner.Toggles);
        Assert.True(File.Exists(Layout.UnitFile));
    }

    [Fact]
    public async Task Install_with_a_bad_domain_is_a_usage_error_before_anything_changes()
    {
        var code = await new NodeCommands(_home.Environment(), new StringWriter(), () => new RedCompute.Node.Install.IsolatedInstallPlatform(_home.Paths, _home.Host))
            .RunAsync(["install", "--domain", "not_a_name", "--allow-leaf-transfer"], CancellationToken.None);
        Assert.Equal(NodeExitCodes.Usage, code);
        Assert.False(File.Exists(_home.Paths.TransferPermissionFile));
        Assert.False(File.Exists(NodePublicOrigin.File(_home.Paths)));
    }

    [Fact]
    public async Task Prepare_refuses_an_unsupported_os_before_downloading()
    {
        _os = "windows";
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        var refused = await Assert.ThrowsAsync<LinkRpcException>(() => session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams()));
        Assert.Equal(LeafTransferErrors.UnsupportedOs, refused.Code);
        Assert.Equal(0, _runner.Downloads);
    }

    [Theory]
    [InlineData("https://example.com/redleaf-abc/install.sh", LeafTransferErrors.InstallerNotOfficial)]
    [InlineData(LeafTransferProtocol.OfficialInstallerPrefix + "redleaf-abc/install.sh?x=1", LeafTransferErrors.InstallerNotOfficial)]
    [InlineData(LeafTransferProtocol.OfficialInstallerPrefix + "../evil/install.sh", LeafTransferErrors.InstallerNotOfficial)]
    [InlineData(LeafTransferProtocol.OfficialInstallerPrefix + "redleaf-abc/other.sh", LeafTransferErrors.InstallerNotOfficial)]
    public async Task Prepare_refuses_an_installer_that_is_not_the_official_one(string url, string code)
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        var refused = await Assert.ThrowsAsync<LinkRpcException>(() => session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams(url: url)));
        Assert.Equal(code, refused.Code);
        Assert.Equal(0, _runner.Downloads);
    }

    [Fact]
    public async Task Prepare_with_the_wrong_sha256_runs_nothing_and_reports_the_failure()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        var started = await session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams(sha: new string('a', 64)));
        Assert.Equal(TransferStates.Running, started.GetProperty("state").GetString());
        var done = await FinishedAsync(session);
        Assert.Equal(TransferStates.Failed, done.State);
        Assert.Equal(LeafTransferErrors.InstallerSha256Mismatch, done.Error);
        Assert.Equal(TransferPhases.Verifying, done.Phase);
        Assert.Equal(1, _runner.Downloads);
        Assert.Equal(0, _runner.Installs);
        Assert.False(File.Exists(Layout.MarkerFile));
        // The progress events came over the link, in order.
        await Wait.UntilAsync(() => _side!.TransferProgress.Any(p => p["state"]!.GetValue<string>() == TransferStates.Failed), "the failure event");
        var phases = _side!.TransferProgress.Select(p => p["phase"]!.GetValue<string>()).ToArray();
        Assert.Equal([TransferPhases.Checking, TransferPhases.Downloading, TransferPhases.Verifying, TransferPhases.Verifying], phases);
        var sequences = _side.TransferProgress.Select(p => p["sequence"]!.GetValue<long>()).ToArray();
        Assert.Equal(sequences.Order().ToArray(), sequences);
    }

    [Fact]
    public async Task Prepare_never_downgrades_a_newer_receiver()
    {
        Allow();
        _runner.Install(Layout, "1.5.0");
        var session = await StartTransferAsync(serverOffers: true);
        var refused = await Assert.ThrowsAsync<LinkRpcException>(() => session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams()));
        Assert.Equal(LeafTransferErrors.ReceiverNewer, refused.Code);
        Assert.Contains("1.5.0", refused.Message);
        Assert.Equal(0, _runner.Downloads);
    }

    [Fact]
    public async Task Prepare_never_takes_over_another_RedLeaf_of_this_user()
    {
        Allow();
        _runner.Install(new ReceiverLayout(Path.Combine(_home.Root, "elsewhere"), Layout.UserHome), "1.0.0");
        var session = await StartTransferAsync(serverOffers: true);
        var refused = await Assert.ThrowsAsync<LinkRpcException>(() => session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams()));
        Assert.Equal(LeafTransferErrors.ReceiverConflict, refused.Code);
        Assert.Equal(0, _runner.Downloads);
    }

    [Fact]
    public async Task Prepare_refuses_a_port_another_service_answers_on()
    {
        Allow();
        _runner.Probe = new ReceiverProbe(true, false, null);
        var session = await StartTransferAsync(serverOffers: true);
        await session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams());
        var done = await FinishedAsync(session);
        Assert.Equal(LeafTransferErrors.ReceiverConflict, done.Error);
        Assert.Equal(0, _runner.Downloads);
    }

    [Fact]
    public async Task Prepare_fails_when_the_channel_installed_another_version()
    {
        Allow();
        _runner.InstalledVersion = "1.4.3";
        var session = await StartTransferAsync(serverOffers: true);
        await session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams());
        var done = await FinishedAsync(session);
        Assert.Equal(LeafTransferErrors.ReceiverVersionMismatch, done.Error);
        Assert.Equal("1.4.3", done.InstalledVersion);
        Assert.False(File.Exists(Layout.MarkerFile));
    }

    [Fact]
    public async Task Prepare_installs_the_exact_version_marks_it_and_answers_the_same_ask_idempotently()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        var started = await session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams());
        var done = await FinishedAsync(session);
        Assert.Equal(TransferStates.Succeeded, done.State);
        Assert.Equal(TransferPhases.Ready, done.Phase);
        Assert.Equal(started.GetProperty("operationId").GetString(), done.OperationId);
        Assert.Equal(Version, Layout.Marker()!.Version);
        Assert.Equal("stable", _runner.Channels.Single());
        Assert.Equal(Layout.DataHome, _runner.Layouts.Single().DataHome);
        // The installer ran from a private folder that is gone now.
        Assert.False(Directory.Exists(Path.GetDirectoryName(_runner.Scripts.Single())));

        // The same version again: already prepared, nothing downloaded or run.
        var again = await session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams());
        Assert.Equal(TransferStates.Succeeded, again.GetProperty("state").GetString());
        Assert.Equal(1, _runner.Installs);
        Assert.Equal(1, _runner.Downloads);

        var described = JsonNode.Parse((await session.CallAsync(LeafTransferProtocol.DescribeMethod, new JsonObject())).GetRawText())!;
        Assert.True(described["receiver"]!["installed"]!.GetValue<bool>());
        Assert.True(described["receiver"]!["preparedByNode"]!.GetValue<bool>());
        Assert.Equal(Version, described["receiver"]!["version"]!.GetValue<string>());
        Assert.Equal("needs_admin", described["receiver"]!["setupState"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_setup_code_is_answered_but_never_logged_or_audited()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        var refused = await Assert.ThrowsAsync<LinkRpcException>(() => session.CallAsync(LeafTransferProtocol.SetupCodeMethod, new JsonObject()));
        Assert.Equal(LeafTransferErrors.ReceiverNotPrepared, refused.Code);
        await PrepareAsync(session);

        var answer = await session.CallAsync(LeafTransferProtocol.SetupCodeMethod, new JsonObject());
        Assert.Equal(SetupCode, answer.GetProperty("setupCode").GetString());
        Assert.True(answer.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddHours(23));
        AssertNowhereOnDisk(SetupCode);
    }

    // ================================================================= the receiver proxy

    [Fact]
    public async Task The_proxy_refuses_until_a_receiver_was_prepared()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        var refused = await Assert.ThrowsAsync<ForwardException>(() => Restore(session, """{"operation":"status"}"""));
        Assert.Equal(LeafTransferErrors.ReceiverNotPrepared, refused.Code);
        Assert.Empty(_receiver.Requests);
    }

    [Fact]
    public async Task The_proxy_forwards_a_stage_body_byte_for_byte_and_no_credential_reaches_a_log()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        // Odd whitespace and member order on purpose: the bytes must arrive as sent, not re-serialized.
        var body = "{ \"setupCode\" : \"" + SetupCode + "\",\n  \"operation\":\"stage\", \"cutover\": true,\n"
                   + "  \"source\": {\"manifest\": {\"payload\":\"e30=\"}, \"repositoryCredentials\": {\"accessKeyId\":\"AKIAEXAMPLE\",\"secretAccessKey\":\""
                   + R2Secret + "\"}}}";
        _receiver.Answer = (202, """{"state":"staging","transfer":"t-1"}""");

        using var response = await Restore(session, body, extraHeaders: [("Origin", "https://evil.example"), ("Cookie", "sid=1"),
            ("X-Forwarded-For", "203.0.113.9"), ("Authorization", "Bearer abc")]);

        var request = Assert.Single(_receiver.Requests);
        Assert.Equal(Encoding.UTF8.GetBytes(body), request.Body);
        Assert.Equal("/api/setup/leaf-move/restore", request.Path);
        Assert.Equal("POST", request.Method);
        Assert.Equal("application/json", request.ContentType);
        Assert.DoesNotContain(request.Headers, h => h is "origin" or "cookie" or "x-forwarded-for" or "authorization" or "sec-fetch-site");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("""{"state":"staging","transfer":"t-1"}""", await response.Content.ReadAsStringAsync());
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        AssertNowhereOnDisk(SetupCode);
        AssertNowhereOnDisk(R2Secret);
        AssertNowhereOnDisk("AKIAEXAMPLE");
        Assert.Contains("receiver restore operation=stage", ReadShared(_home.Paths.LogFile) + _home.Log);
    }

    [Theory]
    [InlineData("""{"operation":"promote","grant":{}}""")]
    [InlineData("""{"operation":"stage-final"}""")]
    [InlineData("""{"operation":"adoption-challenge"}""")]
    [InlineData("""{"operation":"status","operation":"promote"}""")]
    [InlineData("""{"nested":{"operation":"status"}}""")]
    [InlineData("""not json""")]
    public async Task The_proxy_forwards_only_stage_status_and_cancel(string body)
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        var refused = await Assert.ThrowsAsync<ForwardException>(() => Restore(session, body));
        Assert.Equal(LeafTransferErrors.OperationNotAllowed, refused.Code);
        Assert.Empty(_receiver.Requests);
    }

    [Fact]
    public async Task The_proxy_streams_the_warm_catalogue_with_its_setup_header_and_nothing_else()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        var catalogue = new byte[3 * 1024 * 1024 + 17];
        new Random(5).NextBytes(catalogue);
        _receiver.Answer = (204, "");
        var client = new ForwardClient(() => session, null, ForwardChannel.LeafTransfer);
        using var http = new HttpClient(client.CreateHandler(LeafTransferProtocol.ReceiverRuntime)) { BaseAddress = new Uri("http://leaf-receiver.invalid/") };
        using var request = new HttpRequestMessage(HttpMethod.Post, LeafTransferProtocol.WarmCataloguePath) { Content = new ByteArrayContent(catalogue) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("X-Leaf-Setup-Code", SetupCode);
        request.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
        using var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var received = Assert.Single(_receiver.Requests);
        Assert.Equal(LeafTransferProtocol.WarmCataloguePath, received.Path);
        Assert.Equal(catalogue, received.Body);
        Assert.Equal(catalogue.Length, received.ContentLength);
        Assert.Equal(SetupCode, received.HeaderValues["x-leaf-setup-code"]);
        Assert.DoesNotContain("origin", received.Headers);
        AssertNowhereOnDisk(SetupCode);
    }

    [Fact]
    public async Task The_proxy_refuses_other_routes_methods_and_queries()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        var client = new ForwardClient(() => session, null, ForwardChannel.LeafTransfer);
        using var http = new HttpClient(client.CreateHandler(LeafTransferProtocol.ReceiverRuntime)) { BaseAddress = new Uri("http://leaf-receiver.invalid/") };
        foreach (var (method, path) in new[] { ("POST", "/api/setup/leaf-move/preview"), ("GET", LeafTransferProtocol.RestorePath),
                     ("POST", LeafTransferProtocol.RestorePath + "?operation=promote"), ("POST", "/api/auth/login") })
        {
            var refused = await Assert.ThrowsAsync<ForwardException>(() => http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
            {
                Content = method == "GET" ? null : new StringContent("""{"operation":"status"}"""),
            }));
            Assert.Equal(ForwardErrorCodes.RouteNotAllowed, refused.Code);
        }
        var other = new ForwardClient(() => session, null, ForwardChannel.LeafTransfer).CreateHandler("comfyui");
        using var otherHttp = new HttpClient(other) { BaseAddress = new Uri("http://x.invalid/") };
        var unknown = await Assert.ThrowsAsync<ForwardException>(() => otherHttp.PostAsync(LeafTransferProtocol.RestorePath, new StringContent("{}")));
        Assert.Equal(ForwardErrorCodes.RuntimeUnknown, unknown.Code);
        Assert.Empty(_receiver.Requests);
    }

    // ================================================================= W13: a receiver that did not become the server stops

    [Fact]
    public async Task Disarming_the_node_stops_and_disables_an_unpromoted_receiver_and_keeps_its_files()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        Assert.True(_runner.Running);

        await Disarm();
        Assert.False(_runner.Running);
        Assert.Equal([false], _runner.Toggles.ToArray());
        Assert.True(File.Exists(Layout.UnitFile));
        Assert.True(File.Exists(Layout.MarkerFile));
        Assert.Equal(Version, Layout.InstalledVersion());
        Assert.Contains("was stopped and disabled", _home.Log.ToString());

        // Idempotent: asked again, nothing more is done.
        Assert.False(await Agent.Transfer.StopUnpromotedReceiverAsync("again"));
        Assert.Single(_runner.Toggles);
    }

    [Fact]
    public async Task A_cancel_the_receiver_accepted_stops_it_after_the_answer_and_a_status_does_not()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);

        using (var status = await Restore(session, """{"operation":"status"}""")) await status.Content.ReadAsStringAsync();
        await Agent.Transfer.Settled;
        Assert.True(_runner.Running);

        _receiver.Answer = (409, """{"error":"restore_busy"}""");
        using (var refused = await Restore(session, """{"operation":"cancel"}""")) await refused.Content.ReadAsStringAsync();
        await Agent.Transfer.Settled;
        Assert.True(_runner.Running); // a refused cancel ends nothing

        _receiver.Answer = (200, """{"state":"cancelled"}""");
        using (var cancelled = await Restore(session, """{"operation":"cancel","sourceAbort":{}}""")) await cancelled.Content.ReadAsStringAsync();
        await Wait.UntilAsync(() => !_runner.Running, "the receiver to stop");
        Assert.Equal([false], _runner.Toggles.ToArray());
    }

    [Fact]
    public async Task The_owners_kill_all_stops_an_unpromoted_receiver()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        Agent.KillAll();
        await Wait.UntilAsync(() => !_runner.Running, "the receiver to stop");
        await Agent.Transfer.Settled;
        Assert.Equal([false], _runner.Toggles.ToArray());
    }

    [Theory]
    [InlineData("armed", false)]
    [InlineData("applying", false)]
    [InlineData("applied", false)]
    [InlineData("quiet", false)]
    [InlineData("rolling_back", false)]
    [InlineData("ready", true)]       // a verified staged copy whose grant was accepted
    [InlineData("garbage", false)]
    public async Task A_receiver_that_accepted_the_grant_or_is_promoted_is_never_stopped(string state, bool accepted)
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        WriteJournal("{\"state\":\"" + state + "\",\"version\":1,\"cutover\":{\"accepted\":" + (accepted ? "true" : "false") + "}}");

        await Disarm();
        Assert.False(await Agent.Transfer.StopUnpromotedReceiverAsync("test"));
        Assert.True(_runner.Running);
        Assert.Empty(_runner.Toggles);
        Assert.Contains("left as it is", _home.Log.ToString());
    }

    // ================================================================= a receiver switched off after it became the server

    [Theory]
    [InlineData("{\"state\":\"applied\",\"version\":1,\"cutover\":{\"accepted\":true}}")]
    [InlineData("{\"state\":\"quiet\",\"version\":1}")]
    [InlineData("{\"state\":\"ready\",\"cutover\":{\"accepted\":false,\"acceptedGrant\":{\"transfer\":\"x\"}}}")]
    [InlineData("{ not json")]
    public async Task A_stopped_receiver_that_became_the_server_is_never_switched_back_on(string journal)
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        await Disarm();
        Assert.False(_runner.Running);
        // What the rollback runbook leaves: the moved Leaf's data and its journal, the unit disabled.
        WriteJournal(journal);
        _armed = true; // a new transfer arms the node again
        session = await RenegotiateAsync();

        var refused = await Assert.ThrowsAsync<LinkRpcException>(() => session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams()));

        Assert.Equal(LeafTransferErrors.ReceiverConflict, refused.Code);
        Assert.Contains("new Linux user", refused.Message);
        Assert.False(_runner.Running);
        Assert.Equal([false], _runner.Toggles.ToArray());
        Assert.Equal(1, _runner.Installs);
    }

    [Fact]
    public async Task An_older_receiver_that_became_the_server_is_not_installed_over()
    {
        Allow();
        _runner.Install(Layout, "1.0.0");
        WriteJournal("{\"state\":\"applied\",\"version\":1,\"cutover\":{\"accepted\":true}}");
        var session = await StartTransferAsync(serverOffers: true);

        var refused = await Assert.ThrowsAsync<LinkRpcException>(() => session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams()));

        Assert.Equal(LeafTransferErrors.ReceiverConflict, refused.Code);
        Assert.Equal(0, _runner.Downloads);
    }

    [Fact]
    public async Task A_stopped_receiver_still_holding_an_unpromoted_seed_is_switched_back_on()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        await Disarm();
        // A lease that lapsed before the owner confirmed: a verified seed waits, no grant was accepted.
        WriteJournal("{\"state\":\"ready\",\"version\":1,\"cutover\":{\"accepted\":false}}");
        _armed = true;
        session = await RenegotiateAsync();

        await PrepareAsync(session);

        Assert.True(_runner.Running);
        Assert.Equal([false, true], _runner.Toggles.ToArray());
    }

    [Fact]
    public async Task A_receiver_with_an_accepted_grant_record_a_claimed_setup_or_an_unreadable_journal_is_never_stopped()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);

        WriteJournal("""{"state":"ready","cutover":{"accepted":false,"acceptedGrant":{"transfer":"x"}}}""");
        Assert.False(await Agent.Transfer.StopUnpromotedReceiverAsync("grant"));
        WriteJournal("{ not json");
        Assert.False(await Agent.Transfer.StopUnpromotedReceiverAsync("unreadable"));
        File.Delete(JournalFile);
        Directory.CreateDirectory(Path.Combine(Layout.DataRoot(), ".leaf-move-return"));
        Assert.False(await Agent.Transfer.StopUnpromotedReceiverAsync("return"));
        Directory.Delete(Path.Combine(Layout.DataRoot(), ".leaf-move-return"));
        // Claimed (setup state ready), unknown or not answering: in doubt, so it stays.
        foreach (var probe in new[] { new ReceiverProbe(true, true, "ready"), new ReceiverProbe(true, true, null),
                     new ReceiverProbe(true, false, null), new ReceiverProbe(false, false, null) })
        {
            _runner.Probe = probe;
            Assert.False(await Agent.Transfer.StopUnpromotedReceiverAsync("probe"));
        }
        Assert.True(_runner.Running);
        Assert.Empty(_runner.Toggles);

        // The same receiver, fresh and unclaimed with a staged copy that never got a grant, does stop.
        _runner.Probe = null;
        WriteJournal("""{"state":"ready","cutover":{"accepted":false}}""");
        Assert.True(await Agent.Transfer.StopUnpromotedReceiverAsync("test"));
        Assert.False(_runner.Running);
    }

    [Fact]
    public async Task An_unarmed_session_that_is_armed_again_inside_the_grace_stops_nothing()
    {
        _grace = TimeSpan.FromSeconds(3);
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        WriteJournal("{\"state\":\"ready\",\"cutover\":{\"accepted\":false}}");

        var resets = Agent.Transfer.Resets;
        _armed = false;
        await RenegotiateAsync();
        await Wait.UntilAsync(() => Agent.Transfer.Resets > resets, "the node to see the unarmed session");
        _armed = true; // the source's kernel re-armed
        await RenegotiateAsync();
        await Task.Delay(TimeSpan.FromSeconds(4));
        await Agent.Transfer.Settled;
        Assert.True(_runner.Running);
        Assert.Empty(_runner.Toggles);
    }

    [Fact]
    public async Task An_unarmed_session_with_a_pre_grant_journal_stops_the_receiver_only_after_the_grace()
    {
        _grace = TimeSpan.FromSeconds(2);
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        WriteJournal("{\"state\":\"cancelled\",\"cutover\":{\"accepted\":false}}");

        var resets = Agent.Transfer.Resets;
        _armed = false;
        await RenegotiateAsync();
        await Wait.UntilAsync(() => Agent.Transfer.Resets > resets, "the node to see the unarmed session");
        Assert.True(_runner.Running); // not at once
        await Wait.UntilAsync(() => !_runner.Running, "the stop after the grace");
        Assert.Equal([false], _runner.Toggles.ToArray());
    }

    [Theory]
    [InlineData("{\"state\":\"applying\",\"cutover\":{\"accepted\":true}}")]
    [InlineData("{\"state\":\"quiet\",\"cutover\":{\"accepted\":true}}")]
    [InlineData("{\"state\":\"ready\",\"cutover\":{\"accepted\":true}}")]
    public async Task A_promoted_receiver_is_not_stopped_when_the_grace_ends_unarmed(string journal)
    {
        _grace = TimeSpan.FromSeconds(1);
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        WriteJournal(journal);

        var resets = Agent.Transfer.Resets;
        _armed = false;
        await RenegotiateAsync();
        await Wait.UntilAsync(() => Agent.Transfer.Resets > resets, "the node to see the unarmed session");
        await Agent.Transfer.Settled;
        Assert.True(_runner.Running);
        Assert.Empty(_runner.Toggles);
        Assert.Contains("left as it is", _home.Log.ToString());
    }

    [Fact]
    public async Task The_next_prepare_after_a_stop_starts_the_same_receiver_again_without_installing()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        await PrepareAsync(session);
        await Disarm();
        Assert.False(_runner.Running);
        _armed = true;
        session = await RenegotiateAsync();
        var described = JsonNode.Parse((await session.CallAsync(LeafTransferProtocol.DescribeMethod, new JsonObject())).GetRawText())!;
        Assert.Equal("stopped", described["receiver"]!["state"]!.GetValue<string>());
        Assert.False(described["receiver"]!["running"]!.GetValue<bool>());
        Assert.True(described["receiver"]!["installed"]!.GetValue<bool>());

        await PrepareAsync(session);
        Assert.True(_runner.Running);
        Assert.Equal([false, true], _runner.Toggles.ToArray());
        Assert.Equal(1, _runner.Installs);
        Assert.Equal(1, _runner.Downloads);
        described = JsonNode.Parse((await session.CallAsync(LeafTransferProtocol.DescribeMethod, new JsonObject())).GetRawText())!;
        Assert.Equal("running", described["receiver"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_foreign_redleaf_service_or_a_receiver_this_node_did_not_prepare_is_never_touched()
    {
        Allow();
        var session = await StartTransferAsync(serverOffers: true);
        // Another RedLeaf's unit and entry (another data folder), though a marker of ours sits in the receiver's folder.
        Directory.CreateDirectory(Path.GetDirectoryName(Layout.UnitFile)!);
        File.WriteAllText(Layout.UnitFile, "# another RedLeaf\n");
        Directory.CreateDirectory(Path.GetDirectoryName(Layout.ServerEntry)!);
        File.WriteAllText(Layout.ServerEntry, "#!/usr/bin/env python3\nDATA_HOME = '/home/other/.local/share'\n");
        Layout.WriteMarker(new ReceiverMarker(Version, InstallerSha, "nightly", DateTimeOffset.UtcNow));
        _runner.Probe = new ReceiverProbe(true, true, "needs_admin");
        Assert.False(await Agent.Transfer.StopUnpromotedReceiverAsync("test"));
        await Disarm();
        Assert.Empty(_runner.Toggles);
        Assert.Contains("belongs to another RedLeaf", _home.Log.ToString());

        // No marker: this node prepared nothing.
        File.Delete(Layout.MarkerFile);
        Assert.False(await Agent.Transfer.StopUnpromotedReceiverAsync("test"));
        Assert.Empty(_runner.Toggles);
    }

    private string JournalFile => ReceiverPromotion.JournalFile(Layout.DataRoot());

    private void WriteJournal(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(JournalFile)!);
        File.WriteAllText(JournalFile, json);
    }

    /// <summary>The kernel disarms (or its lease ends): the node's link renegotiates without the feature.</summary>
    private async Task Disarm()
    {
        _armed = false;
        var resets = Agent.Transfer.Resets;
        await RenegotiateAsync();
        // The node resets (and schedules the stop) when its new session starts, which can follow the link reading Online.
        await Wait.UntilAsync(() => Agent.Transfer.Resets > resets, "the node to see the disarm");
        await Wait.UntilAsync(() => Agent.Transfer.Settled.IsCompleted, "the stop to settle");
    }

    private async Task<LinkSession> RenegotiateAsync()
    {
        var before = _server!.FindSession(NodeId)!.LinkSessionId;
        await _server.RenegotiateAsync();
        await Wait.UntilAsync(() => _server.FindSession(NodeId) is { IsAttached: true } s && s.LinkSessionId != before
                                    && Agent.Client?.Status == LinkClientStatus.Online, "the renegotiated link");
        return _server.FindSession(NodeId)!;
    }

    // ================================================================= the rig

    private void Allow() => LeafTransferPermission.Set(_home.Host, _home.Paths, true, DateTimeOffset.UtcNow);

    private static JsonObject PrepareParams(string? url = null, string? sha = null) => new()
    {
        ["version"] = Version,
        ["installerUrl"] = url ?? InstallerUrl,
        ["installerSha256"] = sha ?? InstallerSha,
        ["channel"] = "stable",
    };

    private async Task PrepareAsync(LinkSession session)
    {
        await session.CallAsync(LeafTransferProtocol.PrepareReceiverMethod, PrepareParams());
        Assert.Equal(TransferStates.Succeeded, (await FinishedAsync(session)).State);
    }

    private static async Task<TransferProgress> FinishedAsync(LinkSession session)
    {
        TransferProgress? progress = null;
        await Wait.UntilAsync(() =>
        {
            var answer = session.CallAsync(LeafTransferProtocol.StatusMethod, new JsonObject()).GetAwaiter().GetResult();
            progress = TransferProgress.Parse(answer.GetProperty("operation"));
            return progress?.Terminal == true;
        }, "the preparation to end");
        return progress!;
    }

    private static async Task<HttpResponseMessage> Restore(LinkSession session, string body, IEnumerable<(string Name, string Value)>? extraHeaders = null)
    {
        var client = new ForwardClient(() => session, null, ForwardChannel.LeafTransfer);
        var http = new HttpClient(client.CreateHandler(LeafTransferProtocol.ReceiverRuntime)) { BaseAddress = new Uri("http://leaf-receiver.invalid/") };
        var request = new HttpRequestMessage(HttpMethod.Post, LeafTransferProtocol.RestorePath)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body)),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        foreach (var (name, value) in extraHeaders ?? []) request.Headers.TryAddWithoutValidation(name, value);
        return await http.SendAsync(request);
    }

    /// <summary>No log, audit or state file under the node's home (the receiver excepted) holds <paramref name="secret"/>.</summary>
    private void AssertNowhereOnDisk(string secret)
    {
        Assert.DoesNotContain(secret, _home.Log.ToString());
        foreach (var file in Directory.EnumerateFiles(_home.Root, "*", SearchOption.AllDirectories))
        {
            if (file.StartsWith(Layout.DataHome, StringComparison.Ordinal)) continue; // the receiver's own setup-code file
            // Read even what the agent holds open (its log): a file skipped would prove nothing.
            Assert.False(ReadShared(file).Contains(secret, StringComparison.Ordinal), $"{secret[..4]}… found in {file}");
        }
    }

    private static string ReadShared(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private async Task<LinkSession> StartTransferAsync(bool serverOffers, bool secure = true)
    {
        _server = new LinkServer(new LinkServerOptions
        {
            ServerEpoch = "epoch-1",
            HandlerFactory = _ => _side = new ServerSide(),
            Features = serverOffers ? [.. LinkedAgent.Phase4Features, LinkFeatures.LeafTransferV1] : LinkedAgent.Phase4Features,
            CurrentFeatures = () => serverOffers && _armed ? [.. LinkedAgent.Phase4Features, LinkFeatures.LeafTransferV1] : LinkedAgent.Phase4Features,
            Secure = !secure ? null : async (transport, nodeId, ct) => (await NoiseLink.AcceptAsync(transport, new NoiseResponderOptions
            {
                NodeId = nodeId,
                LocalStatics = [_controller],
                Verify = (binding, payload, _) => ValueTask.FromResult(NoiseBinding.Verify(NodeSpki(), binding, payload)),
                AllowPlaintext = _ => ValueTask.FromResult(false),
            }, ct)).Transport,
        });
        var server = _server;
        var env = _home.Environment(dial: (pairing, key) => token =>
        {
            var (node, hub) = LinkPipe.Create();
            _ = server.RunAsync(hub, pairing.NodeId, CancellationToken.None);
            return Task.FromResult(node);
        }, transfer: Options with { Layout = Layout });
        var agent = new NodeAgent(env);
        var stop = new CancellationTokenSource();
        _running = (agent, agent.RunAsync(stop.Token), stop);
        await Wait.UntilAsync(() => server.IsOnline(NodeId) && agent.Client?.Status == LinkClientStatus.Online, "the link");
        return server.FindSession(NodeId)!;
    }

    private async Task<LinkSession> ReloadAsync()
    {
        var before = _server!.FindSession(NodeId)!.LinkSessionId;
        Agent.Reload();
        await Wait.UntilAsync(() => _server.FindSession(NodeId) is { IsAttached: true } s && s.LinkSessionId != before
                                    && Agent.Client?.Status == LinkClientStatus.Online, "the new link");
        return _server.FindSession(NodeId)!;
    }

    private sealed class IgnoringHandler : IChannelHandler
    {
        public ValueTask OnDataAsync(LinkChannelHandle channel, ChannelData data, CancellationToken ct) => ValueTask.CompletedTask;
        public ValueTask OnRemoteCloseAsync(LinkChannelHandle channel, CancellationToken ct) => ValueTask.CompletedTask;
        public void OnReset(LinkChannelHandle channel, string code, string message) { }
    }

    /// <summary>The machine side: serves the installer bytes, "installs" by writing what the real installer leaves.</summary>
    private sealed class FakeRunner : IReceiverInstallerRunner
    {
        public int Downloads;
        public int Installs;
        public string InstalledVersion { get; set; } = Version;
        public ReceiverProbe? Probe { get; set; }
        /// <summary>When set the installer leaves partial files and exits with this code, as install.sh does when it dies on a prerequisite.</summary>
        public int? FailWith { get; set; }
        public ConcurrentQueue<string> Channels { get; } = new();
        public ConcurrentQueue<ReceiverLayout> Layouts { get; } = new();
        public ConcurrentQueue<string> Scripts { get; } = new();
        public ConcurrentQueue<string?> PublicOrigins { get; } = new();
        private volatile bool _running;

        /// <summary>Whether the receiver's service is up (the installer starts it, as install.sh --server does).</summary>
        public bool Running => _running;

        /// <summary>Every stop (false) and start (true) leaf-node asked the unit manager for.</summary>
        public ConcurrentQueue<bool> Toggles { get; } = new();

        public Task<bool> SetReceiverRunningAsync(ReceiverLayout layout, bool running, CancellationToken ct)
        {
            Toggles.Enqueue(running);
            _running = running;
            return Task.FromResult(true);
        }

        public Task<byte[]> DownloadAsync(Uri url, int maxBytes, CancellationToken ct)
        {
            Interlocked.Increment(ref Downloads);
            Assert.Equal(InstallerUrl, url.ToString());
            return Task.FromResult(Installer);
        }

        public Task<ReceiverInstallerResult> RunInstallerAsync(string script, ReceiverLayout layout, string channel, string? publicOrigin,
            CancellationToken ct)
        {
            Interlocked.Increment(ref Installs);
            PublicOrigins.Enqueue(publicOrigin);
            Assert.Equal(Installer, File.ReadAllBytes(script));
            Scripts.Enqueue(script);
            Channels.Enqueue(channel);
            Layouts.Enqueue(layout);
            if (FailWith is { } code)
            {
                Directory.CreateDirectory(Path.Combine(layout.DataHome, "RedLeaf-Suite"));
                return Task.FromResult(new ReceiverInstallerResult(code, "RedLeaf needs fontconfig (libfontconfig.so.1)"));
            }
            Install(layout, InstalledVersion);
            return Task.FromResult(new ReceiverInstallerResult(0, "RedLeaf installer: RedLeaf is ready."));
        }

        /// <summary>What install.sh --server leaves: the selection, the user unit and the entry naming its data home.</summary>
        public void Install(ReceiverLayout layout, string version)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(layout.SelectionFile)!);
            File.WriteAllText(layout.SelectionFile, new JsonObject
            {
                ["components"] = new JsonArray(
                    new JsonObject { ["componentId"] = "redleaf-launcher", ["active"] = new JsonObject { ["version"] = "9.9.9" } },
                    new JsonObject { ["componentId"] = "redleaf", ["active"] = new JsonObject { ["version"] = version, ["installPath"] = "kernel/redleaf/x" } }),
            }.ToJsonString());
            Directory.CreateDirectory(Path.GetDirectoryName(layout.UnitFile)!);
            File.WriteAllText(layout.UnitFile, "# Managed by the RedLeaf Linux installer.\n");
            Directory.CreateDirectory(Path.GetDirectoryName(layout.ServerEntry)!);
            File.WriteAllText(layout.ServerEntry, "#!/usr/bin/env python3\n" + layout.EmbeddedDataHomeLine + "\n");
            _running = true;
        }

        public Task<bool> IssueSetupCodeAsync(ReceiverLayout layout, CancellationToken ct)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(layout.SetupCodeFile)!);
            File.WriteAllText(layout.SetupCodeFile, SetupCode + "\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(layout.SetupCodeFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return Task.FromResult(true);
        }

        public Task<ReceiverProbe> ProbeAsync(Uri baseAddress, CancellationToken ct)
            => Task.FromResult(Probe ?? (_running ? new ReceiverProbe(true, true, "needs_admin") : new ReceiverProbe(false, false, null)));
    }

    /// <summary>The receiver RedLeaf's loopback port: records every request exactly and answers <see cref="Answer"/>.</summary>
    private sealed class FakeReceiver : HttpMessageHandler
    {
        public sealed record Seen(string Method, string Path, byte[] Body, long? ContentLength, string? ContentType,
            IReadOnlyList<string> Headers, IReadOnlyDictionary<string, string> HeaderValues);

        public ConcurrentQueue<Seen> Requests { get; } = new();
        public (int Status, string Body) Answer { get; set; } = (200, "{}");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("127.0.0.1", request.RequestUri!.Host);
            Assert.Equal(18804, request.RequestUri.Port);
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            var headers = request.Headers.Select(h => h.Key.ToLowerInvariant()).ToList();
            var values = request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
            Requests.Enqueue(new Seen(request.Method.Method, request.RequestUri.AbsolutePath, body, request.Content?.Headers.ContentLength,
                request.Content?.Headers.ContentType?.MediaType, headers, values));
            var response = new HttpResponseMessage((HttpStatusCode)Answer.Status)
            {
                Content = new StringContent(Answer.Body, Encoding.UTF8, "application/json"),
            };
            response.Headers.TryAddWithoutValidation("Set-Cookie", "receiver=1");
            return response;
        }
    }
}
