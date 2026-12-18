using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Node.Assets;
using RedCompute.Node.Control;
using RedCompute.Node.Credentials;
using RedCompute.Node.Pairing;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Local;
using RedCompute.NodeLink.Noise;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>
/// Transfer ownership, slice 1b, on the source PC: RedCompute on this machine reaches its own user's leaf-node over the
/// control channel (the same endpoint the CLI uses) to make the adoption key, seal the custody (a long operation it
/// follows) and discard it; the agent then pairs with the moved Leaf by key proof, with no person-only code, as soon as
/// that Leaf took over, retrying "not yet" and stopping on a final refusal. The kernel is a stub answering the contract
/// of <c>docs/leaf-transfer-node-link.md</c> section 8.
/// </summary>
public sealed class SourcePcAdoptionTests : IAsyncLifetime
{
    private const string Receiver = "https://new-server.leaf.test";
    private const string ReservedNode = "node_01JTRANSFERTRANSFERTRANSFE";
    private const string InstallId = "3f9c2a7be1d04c5f8a6b0e2d4c1f7a93";

    private readonly NodeHome _home = new("source-pc");
    private readonly ECDsa _receiverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly NoiseKeyPair _serverLink = NoiseKeyPair.Generate();
    private readonly List<JsonObject> _adoptCalls = [];
    private readonly List<(JsonObject Body, string Assertion)> _pins = [];
    private int _notYet;
    private (HttpStatusCode Status, string Code)? _refusal;
    private NodeAgent? _agent;
    private Task? _run;
    private ControlServer? _control;
    private readonly CancellationTokenSource _stop = new();

    private string ReceiverFingerprint => Convert.ToHexStringLower(SHA256.HashData(_receiverKey.ExportSubjectPublicKeyInfo()));
    private LocalNodeEndpoint Endpoint => ControlChannel.Endpoint(_home.Paths);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        _stop.Cancel();
        if (_control is not null) await _control.DisposeAsync();
        if (_run is not null)
        {
            try { await _run.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) { }
        }
        if (_agent is not null)
        {
            await _agent.Runtimes.StopAllManagedAsync("test end");
            await _agent.DisposeAsync();
        }
        _receiverKey.Dispose();
        _serverLink.Dispose();
        _home.Dispose();
    }

    private NodeEnvironment Env() => _home.Environment(server: () => new NodeServerClient(new StubHttp(Kernel)),
        dial: (_, _) => _ => Task.FromException<ILinkTransport>(new IOException("no link in this test")),
        runtimeSpec: RuntimeAgentTests.Sleeper, runtimeProbe: (_, _) => Task.FromResult(true));

    private async Task StartAgentAsync()
    {
        var env = Env();
        _agent = new NodeAgent(env);
        _control = new ControlServer(_home.Paths, (request, ct) => NodeCommands.HandleControlAsync(_agent, request, () => Task.CompletedTask, ct), env.Log);
        _control.Start();
        _run = _agent.RunAsync(_stop.Token);
        await Wait.UntilAsync(() => _agent.Status()["link"]?["status"]?.GetValue<string>() is not null, "the agent");
    }

    private async Task<JsonObject> AskAsync(JsonObject request)
        => await LocalNodeControl.SendAsync(Endpoint, request, TimeSpan.FromSeconds(30)) ?? throw new InvalidOperationException("no agent");

    // ================================================================= the endpoint RedCompute resolves

    [Fact]
    public void RedCompute_resolves_the_same_endpoint_the_agent_listens_on()
    {
        string? Variable(string name) => name == NodePaths.HomeVariable ? _home.Root : null;
        var resolved = LocalNodeControl.Resolve(Variable, "unused", OperatingSystem.IsWindows());
        Assert.Equal(ControlChannel.Endpoint(_home.Paths), resolved);

        // Linux, without isolation: XDG_RUNTIME_DIR, else the state home; XDG_DATA_HOME (a receiver's) plays no part.
        var user = Path.Combine(_home.Root, "user");
        var runtime = Path.Combine(_home.Root, "run-user");
        var dataHome = Path.Combine(_home.Root, "receiver-data");
        foreach (var vars in new[]
                 {
                     new Dictionary<string, string?> { ["XDG_RUNTIME_DIR"] = runtime, ["XDG_DATA_HOME"] = dataHome },
                     new Dictionary<string, string?> { ["XDG_DATA_HOME"] = dataHome },
                 })
        {
            var linux = NodePaths.Resolve(name => vars.GetValueOrDefault(name), _ => user, windows: false);
            Assert.Equal(linux.ControlSocket, LocalNodeControl.Resolve(name => vars.GetValueOrDefault(name), user, windows: false).SocketPath);
        }
    }

    // ================================================================= the local verbs

    [Fact]
    public async Task RedCompute_makes_the_adoption_key_and_discards_it_through_the_control_channel()
    {
        await StartAgentAsync();
        var described = await AskAsync(new JsonObject { ["verb"] = "local-adoption-describe" });
        Assert.True(described["supported"]!.GetValue<bool>());
        Assert.Equal("file", described["keyStore"]!.GetValue<string>());
        Assert.Null(described["pending"]);

        var key = await AskAsync(new JsonObject { ["verb"] = "local-adoption-key", ["server"] = Receiver, ["allowFileKey"] = true });
        Assert.True(key["created"]!.GetValue<bool>());
        var spki = Convert.FromBase64String(key["publicKey"]!.GetValue<string>());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(spki)), key["fingerprint"]!.GetValue<string>());
        // The same origin again: the same key (the orchestrator repeats its phase after a restart).
        var again = await AskAsync(new JsonObject { ["verb"] = "local-adoption-key", ["server"] = Receiver + "/" });
        Assert.Equal(key["publicKey"]!.GetValue<string>(), again["publicKey"]!.GetValue<string>());
        Assert.False(again["created"]!.GetValue<bool>());
        var other = await AskAsync(new JsonObject { ["verb"] = "local-adoption-key", ["server"] = "https://other.leaf.test" });
        Assert.Equal("adoption_already_prepared", other["error"]!.GetValue<string>());
        var http = await AskAsync(new JsonObject { ["verb"] = "local-adoption-key", ["server"] = "ftp://x" });
        Assert.False(http["ok"]!.GetValue<bool>());

        Assert.Equal(Receiver, (await AskAsync(new JsonObject { ["verb"] = "local-adoption-describe" }))["pending"]!["receiverOrigin"]!.GetValue<string>());
        var discarded = await AskAsync(new JsonObject { ["verb"] = "local-adoption-discard", ["server"] = Receiver });
        Assert.True(discarded["discarded"]!.GetValue<bool>());
        Assert.Null(_home.Environment().StateStore.Load().PendingAdoption);
        Assert.False(File.Exists(_home.Paths.KeyFile));
        Assert.False((await AskAsync(new JsonObject { ["verb"] = "local-adoption-discard", ["server"] = Receiver }))["discarded"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_headless_source_reports_a_file_key_only_and_needs_it_allowed()
    {
        var env = Env();
        var headless = new NodeCommands(new NodeEnvironment
        {
            Paths = env.Paths, Host = env.Host, Log = env.Log, KeyStores = new HeadlessKeyStores(_home.Paths),
        }, new StringWriter());
        var described = headless.DescribeAdoption();
        Assert.True(described["fileKeyOnly"]!.GetValue<bool>());
        Assert.Equal("file", described["keyStore"]!.GetValue<string>());
        Assert.Equal("no_secret_service", Assert.Throws<NodeCommandException>(() => headless.CreateAdoptionKey(Receiver, false)).Code);
        Assert.Equal("file", headless.CreateAdoptionKey(Receiver, true).KeyStore);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_paired_node_cannot_adopt()
    {
        await LinkedAgent.PairLocallyAsync(_home);
        var described = new NodeCommands(Env(), new StringWriter()).DescribeAdoption();
        Assert.False(described["supported"]!.GetValue<bool>());
        Assert.Equal("already_paired", described["code"]!.GetValue<string>());
    }

    // ================================================================= custody, then key-proof pairing

    [Fact]
    public async Task The_custody_is_sealed_through_the_channel_and_the_agent_pairs_by_key_proof_once_the_Leaf_took_over()
    {
        _notYet = 2;
        await StartAgentAsync();
        await AskAsync(new JsonObject { ["verb"] = "local-adoption-key", ["server"] = Receiver, ["allowFileKey"] = true });
        var (challengeFile, folder, inventory, digest) = WriteChallenge();
        var start = new JsonObject
        {
            ["verb"] = "local-adoption-custody-start", ["challenge"] = challengeFile, ["receiverFingerprint"] = ReceiverFingerprint,
            ["folder"] = folder, ["inventory"] = inventory,
        };
        var started = await AskAsync(start);
        Assert.NotNull(started["operation"]!["operationId"]);
        JsonObject? operation = null;
        await Wait.UntilAsync(() =>
        {
            operation = AskAsync(new JsonObject { ["verb"] = "local-adoption-custody-status" }).GetAwaiter().GetResult()["operation"] as JsonObject;
            return operation?["state"]?.GetValue<string>() != "running";
        }, "the custody", 30_000);
        Assert.Equal("succeeded", operation!["state"]!.GetValue<string>());
        // The custody document: the PC key's signature over exactly this challenge's digest.
        var document = JsonNode.Parse(operation["document"]!.GetValue<string>())!;
        var payload = JsonNode.Parse(Convert.FromBase64String(document["manifest"]!["payload"]!.GetValue<string>()))!;
        Assert.Equal(digest, payload["challengeSha256"]!.GetValue<string>());
        // The same parameters again join nothing new: the last result stays.
        Assert.Equal(operation["operationId"]!.GetValue<string>(),
            (await AskAsync(new JsonObject { ["verb"] = "local-adoption-custody-status" }))["operation"]!["operationId"]!.GetValue<string>());

        // The agent pairs by itself: "not yet" twice, then the adoption and its pin.
        await Wait.UntilAsync(() => _home.Environment().StateStore.Load().Pairing is not null, "the key-proof pairing", 30_000);
        var pairing = _home.Environment().StateStore.Load().Pairing!;
        Assert.Equal(ReservedNode, pairing.NodeId);
        Assert.Equal(InstallId, pairing.ServerInstallId);
        Assert.Equal(NodeLinkKeyInfo.For(_serverLink.PublicKey).Fingerprint, pairing.LinkPin!.Fingerprint);
        Assert.True(new AssetStore(_home.Paths).Load(ReservedNode).Enabled);
        Assert.Equal(3, _adoptCalls.Count);

        // What went over the wire: the proof binds the node, key, origin, install id and challenge; the pin binds the
        // same challenge and the server link key; both requests carry a fresh node assertion.
        var sent = _adoptCalls[^1];
        var spki = Convert.FromBase64String(sent["publicKey"]!.GetValue<string>());
        using (var verifier = ECDsa.Create())
        {
            verifier.ImportSubjectPublicKeyInfo(spki, out _);
            Assert.Equal("leaf-node-adopt.v1", sent["contract"]!.GetValue<string>());
            Assert.Equal(digest, sent["challengeSha256"]!.GetValue<string>());
            Assert.True(verifier.VerifyData(Encoding.UTF8.GetBytes(
                    $"leaf-node-adopt.v1\n{ReservedNode}\n{sent["publicKey"]}\n{Receiver}\n{InstallId}\n{digest}"),
                NodeCrypto.FromBase64Url(sent["proof"]!.GetValue<string>()), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            var (pin, assertion) = _pins.Single();
            var hash = Convert.ToHexString(SHA256.HashData(_serverLink.PublicKey));
            Assert.Equal(hash, pin["publicKeySha256"]!.GetValue<string>());
            Assert.True(verifier.VerifyData(Encoding.UTF8.GetBytes($"leaf-node-link-pin-adopt.v1\n{ReservedNode}\n{digest}\n{hash}"),
                NodeCrypto.FromBase64Url(pin["proof"]!.GetValue<string>()), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
            var claims = NodeCrypto.VerifyAssertion(assertion, spki)!;
            Assert.Equal(ReservedNode, claims["iss"]!.GetValue<string>());
            Assert.Equal(Receiver + NodeServerClient.AdoptPinPath, claims["aud"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task What_this_PC_ran_as_node_zero_is_registered_at_its_adoption_and_kept_up()
    {
        await StartAgentAsync();
        // Before an adoption identity exists, nothing is carried.
        Assert.Equal("adoption_key_missing",
            (await AskAsync(new JsonObject { ["verb"] = "local-adoption-runtimes", ["runtimes"] = new JsonArray() }))["error"]!.GetValue<string>());
        await AskAsync(new JsonObject { ["verb"] = "local-adoption-key", ["server"] = Receiver, ["allowFileKey"] = true });

        var ttsPort = RuntimeAgentTests.FreePort();
        JsonArray Plan(int sttPort) =>
        [
            new JsonObject
            {
                ["id"] = "tts-local", ["kind"] = "tts-local", ["managed"] = 0, ["port"] = ttsPort, ["keepRunning"] = true,
                ["serverPath"] = Path.Combine(_home.Root, "qwen3-tts"), ["wslDistro"] = "Ubuntu", ["accelerator"] = "cuda:0",
            },
            new JsonObject { ["id"] = "stt-local", ["kind"] = "stt-local", ["managed"] = 1, ["port"] = sttPort },
        ];
        var repeated = await AskAsync(new JsonObject { ["verb"] = "local-adoption-runtimes", ["runtimes"] = Plan(ttsPort) });
        Assert.Equal("invalid_request", repeated["error"]!.GetValue<string>());
        var spawnedWithoutPath = await AskAsync(new JsonObject
        {
            ["verb"] = "local-adoption-runtimes",
            ["runtimes"] = new JsonArray(new JsonObject { ["id"] = "x", ["kind"] = "stt-local", ["managed"] = 0, ["port"] = 9 }),
        });
        Assert.Equal("invalid_request", spawnedWithoutPath["error"]!.GetValue<string>());
        var sttPort = RuntimeAgentTests.FreePort();
        var nodeZeroRoot = Directory.CreateDirectory(Path.Combine(_home.Root, "node-zero-data")).FullName;
        var worker = Path.Combine(_home.Root, "RedCompute.exe");
        File.WriteAllText(worker, "fixture");
        JsonObject Sessions(string root) => new()
        {
            ["dataRoot"] = root, ["executable"] = worker, ["providers"] = new JsonArray("claude-code", "codex"),
        };
        var badSessions = await AskAsync(new JsonObject
        {
            ["verb"] = "local-adoption-runtimes", ["runtimes"] = Plan(sttPort), ["sessions"] = Sessions(Path.Combine(_home.Root, "none")),
        });
        Assert.Equal("invalid_request", badSessions["error"]!.GetValue<string>());
        var carried = await AskAsync(new JsonObject
        {
            ["verb"] = "local-adoption-runtimes", ["runtimes"] = Plan(sttPort), ["sessions"] = Sessions(nodeZeroRoot),
        });
        Assert.True(carried["ok"]!.GetValue<bool>());
        Assert.Equal(["claude-code", "codex"], carried["sessions"]!["providers"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["tts-local", "stt-local"],
            (await AskAsync(new JsonObject { ["verb"] = "local-adoption-describe" }))["pending"]!["carriedRuntimes"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Empty(new Runtimes.RuntimeRegistry(_home.Host, _home.Paths).Load()); // registered only when adopted

        var (challengeFile, folder, inventory, _) = WriteChallenge();
        await AskAsync(new JsonObject
        {
            ["verb"] = "local-adoption-custody-start", ["challenge"] = challengeFile, ["receiverFingerprint"] = ReceiverFingerprint,
            ["folder"] = folder, ["inventory"] = inventory,
        });
        await Wait.UntilAsync(() => _home.Environment().StateStore.Load().Pairing is not null
            && !File.Exists(Transfer.CarriedRuntimes.File(_home.Paths)), "the key-proof pairing and its runtimes", 30_000);

        var all = new Runtimes.RuntimeRegistry(_home.Host, _home.Paths).Load();
        var registered = all.Where(r => r.Id != Transfer.CarriedRuntimes.WorkerId).ToList();
        Assert.Equal(["stt-local", "tts-local"], registered.Select(r => r.Id));
        Assert.All(registered, r => Assert.Equal(Transfer.CarriedRuntimes.Origin, r.Origin));
        Assert.False(File.Exists(Transfer.CarriedRuntimes.File(_home.Paths)));
        // Paired: the speech server it launched as node zero is started and kept up; the attached one is only reached.
        await Wait.UntilAsync(() => _agent!.Runtimes.Status("tts-local")?.StartedAt is not null, "the kept runtime started");
        Assert.Null(_agent!.Runtimes.Status("stt-local")!.StartedAt);

        // The session worker its Claude Code and Codex sessions need: provisioned with node zero's data root, run and kept
        // up by Leaf Node, never started or stopped by the server, and listed as taking carried sessions over.
        var sessions = Assert.Single(all, r => r.Id == Transfer.CarriedRuntimes.WorkerId);
        Assert.True(sessions is { ProvisionedSessionWorker: true, ResumesCarriedSessions: true, KeepRunning: true, NodeRunsWorker: true });
        Assert.Equal(worker, sessions.Executable);
        Assert.Equal(nodeZeroRoot, Transfer.CarriedRuntimes.NodeZeroDataRoot(_home.Environment()));
        var config = JsonNode.Parse(File.ReadAllText(Path.Combine(NodeCommands.WorkerRoot(_home.Environment(), sessions.Id), "config.json")))!;
        Assert.Equal(nodeZeroRoot, config["RemoteSessionRuntime"]!["CarriedDataRoot"]!.GetValue<string>());
        Assert.Equal(["claude-code", "codex"],
            config["RemoteSessionRuntime"]!["ManagedProviderInstances"]!.AsArray().Select(n => n!.GetValue<string>()));
        await Wait.UntilAsync(() => _agent!.Runtimes.Status(sessions.Id)?.StartedAt is not null, "the session worker started");
        Assert.Contains(SessionRuntimeProtocol.ResumeCarriedCapability, _agent!.Runtimes.Status(sessions.Id)!.Capabilities);
        var refused = await Assert.ThrowsAsync<PluginSdk.Hosting.HostRuntimeException>(() =>
            _agent.Runtimes.StopAsync(sessions.Id, Runtimes.RuntimeRequester.Server));
        Assert.Equal(PluginSdk.Hosting.HostRuntimeException.NotManaged, refused.Code);
        Assert.NotNull(_agent.Runtimes.Status(sessions.Id)!.StartedAt);
    }

    [Fact]
    public async Task Runtimes_handed_with_the_custody_itself_are_registered_at_the_adoption()
    {
        // The kernel runs prepare-adoption inside the offline window, straight to the agent: the plan may come with it.
        await StartAgentAsync();
        await AskAsync(new JsonObject { ["verb"] = "local-adoption-key", ["server"] = Receiver, ["allowFileKey"] = true });
        var (challengeFile, folder, inventory, _) = WriteChallenge();
        JsonObject Custody(JsonArray runtimes) => new()
        {
            ["verb"] = "local-adoption-custody-start", ["challenge"] = challengeFile, ["receiverFingerprint"] = ReceiverFingerprint,
            ["folder"] = folder, ["inventory"] = inventory, ["runtimes"] = runtimes,
        };
        // A bad plan is refused before anything is hashed.
        var refused = await AskAsync(Custody(new JsonArray(new JsonObject { ["id"] = "x", ["kind"] = "stt-local", ["managed"] = 0, ["port"] = 9 })));
        Assert.Equal("invalid_request", refused["error"]!.GetValue<string>());
        Assert.Null((await AskAsync(new JsonObject { ["verb"] = "local-adoption-custody-status" }))["operation"]);

        var sttPort = RuntimeAgentTests.FreePort();
        var started = await AskAsync(Custody(new JsonArray(new JsonObject
        {
            ["id"] = "stt-local", ["kind"] = "stt-local", ["managed"] = 1, ["port"] = sttPort,
        })));
        Assert.True(started["ok"]!.GetValue<bool>());
        Assert.Equal("stt-local", started["carried"]!["runtimes"]![0]!["id"]!.GetValue<string>());
        Assert.NotNull(started["operation"]);
        await Wait.UntilAsync(() => _home.Environment().StateStore.Load().Pairing is not null
            && !File.Exists(Transfer.CarriedRuntimes.File(_home.Paths)), "the key-proof pairing and its runtimes", 30_000);
        var registered = Assert.Single(new Runtimes.RuntimeRegistry(_home.Host, _home.Paths).Load());
        Assert.Equal(("stt-local", sttPort, Transfer.CarriedRuntimes.Origin), (registered.Id, registered.Port, registered.Origin));
    }

    [Fact]
    public async Task A_discarded_adoption_carries_no_runtime()
    {
        await StartAgentAsync();
        await AskAsync(new JsonObject { ["verb"] = "local-adoption-key", ["server"] = Receiver, ["allowFileKey"] = true });
        await AskAsync(new JsonObject
        {
            ["verb"] = "local-adoption-runtimes", ["server"] = Receiver,
            ["runtimes"] = new JsonArray(new JsonObject { ["id"] = "stt-local", ["kind"] = "stt-local", ["managed"] = 1, ["port"] = 18766 }),
        });
        Assert.True(File.Exists(Transfer.CarriedRuntimes.File(_home.Paths)));
        await AskAsync(new JsonObject { ["verb"] = "local-adoption-discard", ["server"] = Receiver });
        Assert.False(File.Exists(Transfer.CarriedRuntimes.File(_home.Paths)));
    }

    [Fact]
    public async Task A_final_refusal_stops_the_attempts_and_a_discard_while_waiting_ends_them()
    {
        _refusal = (HttpStatusCode.Forbidden, "adoption_pairing_mismatch");
        await PrepareSealedAsync();
        await StartAgentAsync();
        await Wait.UntilAsync(() => _agent!.Status()["link"]!["status"]!.GetValue<string>() == "adoption-refused", "the refusal");
        var calls = _adoptCalls.Count;
        await Task.Delay(400);
        Assert.Equal(calls, _adoptCalls.Count); // no retry storm on a final answer
        Assert.Null(_home.Environment().StateStore.Load().Pairing);
        // The PC key is never deleted by a refusal: it is the adoption's only key.
        Assert.True(File.Exists(_home.Paths.KeyFile));

        // A transfer aborted before its grant: the kernel discards; nothing is tried any more.
        _refusal = null;
        _notYet = int.MaxValue;
        Assert.True((await AskAsync(new JsonObject { ["verb"] = "local-adoption-discard", ["server"] = Receiver }))["discarded"]!.GetValue<bool>());
        Assert.False(Directory.Exists(new AssetStore(_home.Paths).Root(ReservedNode)));
        calls = _adoptCalls.Count;
        await Task.Delay(400);
        Assert.Equal(calls, _adoptCalls.Count);
    }

    [Fact]
    public async Task The_owner_can_pair_by_key_proof_from_the_cli_without_a_code()
    {
        await PrepareSealedAsync();
        var output = new StringWriter();
        var exit = await new NodeCommands(Env(), output).RunAsync(["pair", "--server", Receiver, "--adopt-source-pc"], default);
        Assert.Equal(NodeExitCodes.Ok, exit);
        Assert.Contains($"Adopted as {ReservedNode}", output.ToString());
        Assert.Equal(ReservedNode, _home.Environment().StateStore.Load().Pairing!.NodeId);

        // Without a prepared adoption for that origin it refuses before calling anyone.
        var calls = _adoptCalls.Count;
        var refused = await new NodeCommands(Env(), new StringWriter()).RunAsync(["pair", "--server", "https://x.leaf.test", "--adopt-source-pc"], default);
        Assert.NotEqual(NodeExitCodes.Ok, refused);
        Assert.Equal(calls, _adoptCalls.Count);
    }

    [Fact]
    public async Task An_older_Leaf_without_the_route_is_a_final_answer()
    {
        _refusal = (HttpStatusCode.NotFound, "");
        await PrepareSealedAsync();
        var error = await Assert.ThrowsAsync<AdoptionPairingException>(() => NodeCommands.AdoptByKeyProofAsync(Env(), null, default));
        Assert.Equal("adoption_not_supported", error.Code);
        Assert.False(error.Retryable);
        _refusal = (HttpStatusCode.Conflict, "adoption_pairing_unavailable");
        Assert.True((await Assert.ThrowsAsync<AdoptionPairingException>(() => NodeCommands.AdoptByKeyProofAsync(Env(), null, default))).Retryable);
    }

    // ================================================================= rig

    /// <summary>The adoption key and a sealed custody, as the CLI makes them (no agent).</summary>
    private async Task PrepareSealedAsync()
    {
        var commands = new NodeCommands(Env(), new StringWriter());
        commands.CreateAdoptionKey(Receiver, allowFileKey: true);
        var (challenge, folder, inventory, _) = WriteChallenge();
        await commands.SealAdoptionCustodyAsync(challenge, ReceiverFingerprint, folder, inventory, null, default);
    }

    /// <summary>An original folder, its adoption catalogue and the receiving Leaf's signed challenge for this PC's key.</summary>
    private (string Challenge, string Folder, string Inventory, string Digest) WriteChallenge()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_home.Root, "originals", "assets")).FullName;
        var members = new List<AssetAdoptionMember>();
        foreach (var (name, seed) in new[] { ("a.png", 3), ("b.bin", 9) })
        {
            var bytes = Enumerable.Range(0, 3000).Select(i => (byte)(i * seed)).ToArray();
            File.WriteAllBytes(Path.Combine(folder, name), bytes);
            members.Add(new AssetAdoptionMember(name, 1, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        }
        var catalogue = JsonSerializer.SerializeToUtf8Bytes(new FencedAssetAdoptionInventory(1, members), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var inventory = Path.Combine(_home.Root, "catalogue.json");
        File.WriteAllBytes(inventory, catalogue);

        var pending = _home.Environment().StateStore.Load().PendingAdoption!;
        using var pcKey = new FileKeyStore(_home.Paths).Open(pending.KeyRef, Receiver)!;
        var challenge = new MoveAdoptionChallenge("leaf-move-adoption-challenge/1", "transfer-1", new string('d', 64), ReceiverFingerprint,
            new string('e', 64), InstallId, Receiver, ReservedNode, MoveAdoptionProof.Fingerprint(pcKey), folder,
            new MoveAdoptionCatalogue("snap-1", Convert.ToHexStringLower(SHA256.HashData(catalogue)), catalogue.Length, members.Count,
                members.Sum(m => m.Size)));
        var body = JsonSerializer.SerializeToUtf8Bytes(challenge, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var signature = _receiverKey.SignData(body, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var document = new MoveAdoptionDocument(ReceiverFingerprint, new MoveAdoptionEnvelope("ES256",
            Convert.ToBase64String(_receiverKey.ExportSubjectPublicKeyInfo()), Convert.ToBase64String(body), Convert.ToBase64String(signature)));
        var file = Path.Combine(_home.Root, "challenge.json");
        File.WriteAllText(file, JsonSerializer.Serialize(document, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return (file, folder, inventory, Convert.ToHexStringLower(SHA256.HashData(body)));
    }

    /// <summary>The moved Leaf's kernel: <c>/api/nodes/link/adopt</c> and its pin (contract section 8).</summary>
    private HttpResponseMessage Kernel(HttpRequestMessage request, string body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var assertion = request.Headers.Authorization?.Parameter ?? "";
        if (path == NodeServerClient.AdoptPath)
        {
            lock (_adoptCalls) _adoptCalls.Add(JsonNode.Parse(body)!.AsObject());
            if (_refusal is { } refusal)
                return refusal.Code.Length == 0 ? new HttpResponseMessage(refusal.Status) : Json(refusal.Status, new JsonObject { ["error"] = refusal.Code });
            if (_notYet-- > 0) return Json(HttpStatusCode.Conflict, new JsonObject { ["error"] = "adoption_pairing_unavailable", ["message"] = "not yet" });
            var info = NodeLinkKeyInfo.For(_serverLink.PublicKey);
            var publicKey = JsonNode.Parse(body)!["publicKey"]!.GetValue<string>();
            return Json(HttpStatusCode.Created, new JsonObject
            {
                ["nodeId"] = ReservedNode, ["serverOrigin"] = Receiver, ["linkPath"] = "/api/nodes/link", ["serverInstallId"] = InstallId,
                ["fingerprint"] = NodeCrypto.Fingerprint(Convert.FromBase64String(publicKey)),
                ["linkKey"] = new JsonObject { ["protocol"] = info.Protocol, ["publicKey"] = info.PublicKey, ["fingerprint"] = info.Fingerprint, ["keyId"] = info.KeyId },
            });
        }
        if (path == NodeServerClient.AdoptPinPath)
        {
            lock (_pins) _pins.Add((JsonNode.Parse(body)!.AsObject(), assertion));
            return Json(HttpStatusCode.OK, new JsonObject { ["nodeId"] = ReservedNode, ["linkE2e"] = "required" });
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonObject body)
        => new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private sealed class HeadlessKeyStores(NodePaths paths) : INodeKeyStores
    {
        public INodeKeyStore ForNewKey(bool allowFileKey) => allowFileKey
            ? new FileKeyStore(paths)
            : throw new NodeCommandException("no_secret_service", "No Secret Service (test).");

        public INodeKeyStore ForKeyRef(string keyRef) => new FileKeyStore(paths);
    }
}
