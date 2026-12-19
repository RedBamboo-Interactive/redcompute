using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using RedCompute.Core.Providers;
using RedCompute.Node.Build;
using RedCompute.Node.Runtimes;
using RedCompute.NodeLink;
using RedCompute.NodeLink.Forward;
using RedCompute.NodeLink.Noise;
using RedCompute.PluginSdk.Hosting;
using Xunit;

namespace RedCompute.Node.Tests;

/// <summary>The <c>build.v1</c> runtime (W21): provisioning, the schema, the commit rule, runs, events, cancel and artefacts.</summary>
public sealed class BuildRuntimeTests
{
    // ================================================================= provisioning

    [Fact]
    public async Task Provisioning_prints_the_recipes_records_the_manifest_hash_and_registers_the_runtime()
    {
        await using var rig = await BuildRig.CreateAsync();

        var printed = rig.ProvisionOutput.ToString();
        var sha = BuildRig.Sha256(File.ReadAllBytes(rig.ManifestPath));
        Assert.Contains("demo", printed);
        Assert.Contains("release-manager", printed);
        Assert.Contains(sha, printed);
        Assert.Contains("mode: enum", printed);

        var record = BuildProvisioningStore.Load(rig.Env.Paths, BuildRig.RuntimeId)!;
        Assert.Equal(sha, record.ManifestSha256);
        Assert.Equal(Path.GetFullPath(rig.Repo), record.Repos["release-manager"]);
        var registration = Assert.Single(new RuntimeRegistry(rig.Env.Host, rig.Env.Paths).Load());
        Assert.Equal(BuildRuntimeProtocol.Kind, registration.Kind);
        Assert.Equal(HostRuntimeManagement.Attach, registration.Managed);
        // The owner's audit log names the manifest.
        Assert.Contains(sha, string.Join('\n', Directory.GetFiles(rig.Env.Paths.Audit).Select(File.ReadAllText)));
    }

    [Fact]
    public async Task Provisioning_needs_a_pinned_pairing_and_a_valid_manifest_and_repositories()
    {
        await using var rig = await BuildRig.CreateAsync();

        async Task<string> Refused(params string[] args)
        {
            var output = new StringWriter();
            var exit = await new NodeCommands(rig.Env, output).RunAsync(args, CancellationToken.None);
            Assert.True(exit != 0, string.Join(' ', args) + " => " + output);
            return output.ToString();
        }

        string[] provision = ["runtime", "provision", "build.v1", "--recipes", rig.ManifestPath, "--repo", "release-manager=" + rig.Repo];
        var state = rig.Env.StateStore.Load();
        rig.Env.StateStore.Save(state with { Pairing = state.Pairing! with { LinkPin = null } });
        Assert.Contains("encrypted link", await Refused(provision));
        rig.Env.StateStore.Save(state);

        // A recipe whose script leaves the repository, a parameter of a free-text type, an unknown member.
        foreach (var (manifest, why) in new[]
        {
            (BuildRig.DefaultManifest("../outside.ps1"), "script"),
            (BuildRig.DefaultManifest().Replace("\"enum\"", "\"string\""), "type"),
            (BuildRig.DefaultManifest().Replace("\"timeoutMinutes\":5", "\"timeoutMinutes\":5,\"shell\":\"cmd /c\""), "unknown member"),
            (BuildRig.DefaultManifest().Replace("node-recipes.v1", "node-recipes.v2"), "schema"),
            (BuildRig.DefaultManifest().Replace("^[a-z][a-z0-9-]{0,30}$", "[a-z]+"), "anchored"),
        })
        {
            File.WriteAllText(rig.ManifestPath, manifest);
            var printed = await Refused(provision);
            Assert.True(printed.Contains("Recipe") || printed.Contains("manifest", StringComparison.OrdinalIgnoreCase) || printed.Contains("schema"), $"{why}: {printed}");
        }

        File.WriteAllText(rig.ManifestPath, BuildRig.DefaultManifest());
        Assert.Contains("--repo release-manager=", await Refused("runtime", "provision", "build.v1", "--recipes", rig.ManifestPath));
        Assert.Contains("git checkout", await Refused("runtime", "provision", "build.v1", "--recipes", rig.ManifestPath, "--repo", "release-manager=" + rig.Home.Root));
        Assert.Contains("provision", await Refused("runtime", "add", "build.v1", "--attach", "http://127.0.0.1:18899"));
        // The earlier good provisioning is untouched by every refusal.
        Assert.NotNull(BuildProvisioningStore.Load(rig.Env.Paths, BuildRig.RuntimeId));
    }

    [Fact]
    public async Task A_changed_manifest_refuses_runs_until_the_owner_provisions_it_again()
    {
        await using var rig = await BuildRig.CreateAsync();
        var first = await rig.StartAsync("ok");
        await rig.WaitFinishedAsync(first["runId"]!.GetValue<string>());

        File.WriteAllText(rig.ManifestPath, BuildRig.DefaultManifest().Replace("A throwaway recipe.", "A changed recipe."));
        // Reading a finished run still works; only starting is refused.
        var (status, body) = await rig.SendAsync(BuildRuntimeOperation.Inspect, new { runId = first["runId"]!.GetValue<string>() });
        Assert.Equal(200, status);
        Assert.Equal("succeeded", body!["state"]!.GetValue<string>());
        var (startStatus, startBody) = await rig.SendAsync(BuildRuntimeOperation.Start, new { recipe = "demo", expectedCommit = rig.Head, parameters = new { mode = "ok" } });
        Assert.Equal(409, startStatus);
        Assert.Equal("manifest_changed", BuildRig.Code(startBody));

        // The runtime reports itself unhealthy to the server meanwhile.
        await using var runtimes = new RuntimeManager(rig.Env);
        runtimes.Load();
        await runtimes.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(BackendStatus.Stopped, runtimes.Status(BuildRig.RuntimeId)!.Status);

        // The manifest sits in the recipe repository: the owner commits it before provisioning, as a release would.
        BuildRig.CommitAll(rig.Repo, "changed manifest");
        BuildRig.Git(rig.Repo, "update-ref", "refs/remotes/origin/main", "HEAD");
        Assert.Equal(0, await rig.ProvisionAsync());
        await runtimes.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(BackendStatus.Running, runtimes.Status(BuildRig.RuntimeId)!.Status);
        var again = await rig.StartAsync("ok");
        Assert.Equal("succeeded", (await rig.WaitFinishedAsync(again["runId"]!.GetValue<string>()))["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_missing_provisioning_or_manifest_refuses_with_a_typed_code()
    {
        await using var rig = await BuildRig.CreateAsync();
        File.Delete(rig.ManifestPath);
        var (_, missing) = await rig.SendAsync(BuildRuntimeOperation.Start, new { recipe = "demo", expectedCommit = rig.Head });
        Assert.Equal("manifest_missing", BuildRig.Code(missing));

        File.Delete(BuildProvisioningStore.FileFor(rig.Env.Paths, BuildRig.RuntimeId));
        var (_, none) = await rig.SendAsync(BuildRuntimeOperation.Start, new { recipe = "demo", expectedCommit = rig.Head });
        Assert.Equal("build_not_provisioned", BuildRig.Code(none));
    }

    // ================================================================= parameters

    [Fact]
    public async Task Parameters_outside_the_schema_never_start_anything()
    {
        await using var rig = await BuildRig.CreateAsync();

        async Task<string> CodeOf(object parameters, string recipe = "demo")
        {
            var (status, body) = await rig.SendAsync(BuildRuntimeOperation.Start, new { recipe, expectedCommit = rig.Head, parameters });
            Assert.True(status is 400 or 404, $"{status} {body}");
            return BuildRig.Code(body);
        }

        Assert.Equal("recipe_unknown", await CodeOf(new { }, "publish-real"));
        Assert.Equal("invalid_parameter", await CodeOf(new { mode = "rm -rf" }));
        Assert.Equal("invalid_parameter", await CodeOf(new { mode = "ok", extra = "x" }));
        Assert.Equal("invalid_parameter", await CodeOf(new { count = 101 }));
        Assert.Equal("invalid_parameter", await CodeOf(new { count = "5" }));
        Assert.Equal("invalid_parameter", await CodeOf(new { count = 1.5 }));
        Assert.Equal("invalid_parameter", await CodeOf(new { component = @"..\..\Windows" }));
        Assert.Equal("invalid_parameter", await CodeOf(new { component = "../etc" }));
        Assert.Equal("invalid_parameter", await CodeOf(new { component = "a b" }));
        Assert.Equal("invalid_parameter", await CodeOf(new { component = "-rf" }));
        Assert.Equal("invalid_parameter", await CodeOf(new { component = "ok\nTwo" }));
        Assert.Equal("invalid_parameter", await CodeOf(new { sha = new string('A', 40) }));
        Assert.Equal("invalid_parameter", await CodeOf(new { sha = "HEAD" }));
        Assert.Equal("invalid_parameter", await CodeOf(new { run = Guid.NewGuid().ToString("N") }));
        Assert.Equal("invalid_parameter", await CodeOf(new { run = Guid.NewGuid().ToString("D").ToUpperInvariant() }));
        Assert.Equal("invalid_parameter", await CodeOf(new[] { "a" }));
        var (_, noCommit) = await rig.SendAsync(BuildRuntimeOperation.Start, new { recipe = "demo", expectedCommit = "main" });
        Assert.Equal("invalid_request", BuildRig.Code(noCommit));
        var (_, unknownMember) = await rig.SendAsync(BuildRuntimeOperation.Start, new { recipe = "demo", expectedCommit = rig.Head, workingDirectory = "C:\\" });
        Assert.Equal("invalid_request", BuildRig.Code(unknownMember));
        Assert.False(Directory.Exists(Path.Combine(rig.Env.Paths.Data, "build", "work")) && Directory.GetDirectories(Path.Combine(rig.Env.Paths.Data, "build", "work")).Length > 0);
    }

    [Fact]
    public async Task A_run_passes_only_the_checked_values_as_separate_arguments_and_reports_its_result_and_artefact()
    {
        await using var rig = await BuildRig.CreateAsync();
        var runId = (await rig.StartAsync("ok", parameters: new { mode = "ok", count = 7, component = "ui-kit", sha = rig.Head, run = Guid.NewGuid().ToString("D") }))["runId"]!.GetValue<string>();

        var view = await rig.WaitFinishedAsync(runId);

        Assert.Equal("succeeded", view["state"]!.GetValue<string>());
        Assert.Equal(0, view["exitCode"]!.GetValue<int>());
        Assert.Equal("ok", view["result"]!["mode"]!.GetValue<string>());
        Assert.Equal(7, view["result"]!["count"]!.GetValue<int>());
        Assert.Equal(rig.Head, view["result"]!["commit"]!.GetValue<string>());
        var artifact = Assert.Single(view["artifacts"]!.AsArray());
        var onDisk = File.ReadAllBytes(Path.Combine(rig.RunFolder(runId), "output", "artifacts", "out.bin"));
        Assert.Equal("out.bin", artifact!["name"]!.GetValue<string>());
        Assert.Equal(onDisk.Length, artifact["size"]!.GetValue<long>());
        Assert.Equal(BuildRig.Sha256(onDisk), artifact["sha256"]!.GetValue<string>());
        Assert.Null(view["step"]);
    }

    // ================================================================= the commit rule

    [Fact]
    public async Task The_recipe_commit_rule_needs_a_clean_checkout_at_the_expected_head_on_origin_main()
    {
        await using var rig = await BuildRig.CreateAsync();
        var head = rig.Head;

        async Task<string> Refused(string? commit = null)
        {
            var (status, body) = await rig.SendAsync(BuildRuntimeOperation.Start, new { recipe = "demo", expectedCommit = commit ?? head, parameters = new { mode = "ok" } });
            Assert.Equal(409, status);
            return BuildRig.Code(body);
        }

        // Wrong HEAD: the server expects another commit than the checkout holds.
        Assert.Equal("recipe_commit_mismatch", await Refused(new string('1', 40)));

        // Dirty: an untracked file, then a modified tracked one.
        var stray = Path.Combine(rig.Repo, "stray.txt");
        File.WriteAllText(stray, "x");
        Assert.Equal("recipe_repo_dirty", await Refused());
        File.Delete(stray);
        var script = Path.Combine(rig.Repo, "scripts", Path.GetFileName(OperatingSystem.IsWindows() ? "demo.ps1" : "demo.sh"));
        var original = File.ReadAllText(script);
        File.WriteAllText(script, original + "\n# edited");
        Assert.Equal("recipe_repo_dirty", await Refused());
        File.WriteAllText(script, original);

        // HEAD is the expected commit but it is not reachable from origin/main (a local commit nobody pushed).
        File.WriteAllText(script, original + "\n# local only");
        BuildRig.CommitAll(rig.Repo, "unpushed");
        Assert.Equal("recipe_commit_not_on_main", await Refused(rig.Head));

        // No tracking ref at all.
        BuildRig.Git(rig.Repo, "update-ref", "-d", "refs/remotes/origin/main");
        Assert.Equal("recipe_origin_main_unknown", await Refused(rig.Head));

        // Back on main, clean, at HEAD: runs. Nothing above created a run.
        BuildRig.Git(rig.Repo, "update-ref", "refs/remotes/origin/main", "HEAD");
        var run = await rig.StartAsync("ok", commit: rig.Head);
        Assert.Equal("succeeded", (await rig.WaitFinishedAsync(run["runId"]!.GetValue<string>()))["state"]!.GetValue<string>());
        Assert.Single(Directory.GetDirectories(Path.Combine(rig.Env.Paths.Data, "build", "work")));
    }

    [Fact]
    public async Task A_commit_on_main_behind_the_head_is_not_accepted_for_the_checkout_that_moved_on()
    {
        await using var rig = await BuildRig.CreateAsync();
        var older = rig.Head;
        File.AppendAllText(Path.Combine(rig.Repo, "scripts", OperatingSystem.IsWindows() ? "demo.ps1" : "demo.sh"), "\n# newer");
        BuildRig.CommitAll(rig.Repo, "newer");
        BuildRig.Git(rig.Repo, "update-ref", "refs/remotes/origin/main", "HEAD");

        // The checkout is at the newer commit: the older one is on main but is not what this checkout holds.
        var (_, body) = await rig.SendAsync(BuildRuntimeOperation.Start, new { recipe = "demo", expectedCommit = older, parameters = new { mode = "ok" } });
        Assert.Equal("recipe_commit_mismatch", BuildRig.Code(body));
    }

    // ================================================================= idempotency, the one-run lock, cancel

    [Fact]
    public async Task Start_is_idempotent_by_request_id_and_a_changed_request_under_the_same_id_conflicts()
    {
        await using var rig = await BuildRig.CreateAsync();
        var first = await rig.StartAsync("ok", requestId: "request-a");
        var runId = first["runId"]!.GetValue<string>();
        Assert.False(first["idempotent"]!.GetValue<bool>());

        var repeated = await rig.StartAsync("ok", requestId: "request-a");
        Assert.Equal(runId, repeated["runId"]!.GetValue<string>());
        Assert.True(repeated["idempotent"]!.GetValue<bool>());

        var (status, conflict) = await rig.SendAsync(BuildRuntimeOperation.Start,
            new { recipe = "demo", expectedCommit = rig.Head, parameters = new { mode = "fail" } }, "request-a");
        Assert.Equal(409, status);
        Assert.Equal("request_conflict", BuildRig.Code(conflict));

        await rig.WaitFinishedAsync(runId);
        // Still the same run after it finished, and no second one was made.
        Assert.Equal(runId, (await rig.StartAsync("ok", requestId: "request-a"))["runId"]!.GetValue<string>());
        Assert.Single(Directory.GetDirectories(Path.Combine(rig.Env.Paths.Data, "build", "work")));
    }

    [Fact]
    public async Task One_run_at_a_time_and_cancel_kills_the_whole_tree_and_frees_the_lock()
    {
        await using var rig = await BuildRig.CreateAsync();
        var runId = (await rig.StartAsync("hang", requestId: "hang-1"))["runId"]!.GetValue<string>();
        var childFile = Path.Combine(rig.RunFolder(runId), "work", "child.pid");
        await WaitUntilAsync(() => File.Exists(childFile) && File.ReadAllText(childFile).Trim().Length > 0);
        var childPid = int.Parse(File.ReadAllText(childFile).Trim());
        try
        {
            Assert.True(IsAlive(childPid), "The recipe's child runs.");

            var (status, busy) = await rig.SendAsync(BuildRuntimeOperation.Start, new { recipe = "demo", expectedCommit = rig.Head, parameters = new { mode = "ok" } });
            Assert.Equal(409, status);
            Assert.Equal("build_busy", BuildRig.Code(busy));
            // The same request id is still its own run, not a busy refusal.
            Assert.Equal(runId, (await rig.StartAsync("hang", requestId: "hang-1"))["runId"]!.GetValue<string>());

            var (cancelStatus, cancelled) = await rig.SendAsync(BuildRuntimeOperation.Cancel, new { runId });
            Assert.Equal(200, cancelStatus);
            Assert.Equal("cancelled", cancelled!["state"]!.GetValue<string>());
            await WaitUntilAsync(() => !IsAlive(childPid));
            Assert.False(IsAlive(childPid), "Cancel kills the child, not just the recipe's root process.");

            // Cancel again is the same finished run; the lock is free for the next one.
            var (_, again) = await rig.SendAsync(BuildRuntimeOperation.Cancel, new { runId });
            Assert.Equal("cancelled", again!["state"]!.GetValue<string>());
            var next = await rig.StartAsync("ok");
            Assert.Equal("succeeded", (await rig.WaitFinishedAsync(next["runId"]!.GetValue<string>()))["state"]!.GetValue<string>());
        }
        finally
        {
            KillIfAlive(childPid);
        }
    }

    [Fact]
    public async Task A_run_past_its_time_limit_has_its_tree_killed_and_fails_with_a_timeout_code()
    {
        await using var rig = await BuildRig.CreateAsync();
        // The recipe's own limit is minutes; the test shortens it. Long enough for the script to start its child.
        var host = rig.Restart(TimeSpan.FromSeconds(12));
        var runId = (await rig.StartAsync("hang", host: host))["runId"]!.GetValue<string>();
        var childFile = Path.Combine(rig.RunFolder(runId), "work", "child.pid");
        await WaitUntilAsync(() => File.Exists(childFile) && File.ReadAllText(childFile).Trim().Length > 0);
        var childPid = int.Parse(File.ReadAllText(childFile).Trim());
        try
        {
            Assert.True(IsAlive(childPid), "The recipe's child runs before the limit.");

            var view = await rig.WaitFinishedAsync(runId, host);

            Assert.Equal("failed", view["state"]!.GetValue<string>());
            Assert.Equal("run_timed_out", view["errorCode"]!.GetValue<string>());
            await WaitUntilAsync(() => !IsAlive(childPid));
            Assert.False(IsAlive(childPid), "The time limit kills the whole tree, the child included.");
            var (_, events) = await rig.SendAsync(BuildRuntimeOperation.ReadEvents, new { runId, after = 0 }, host: host);
            var last = events!["events"]!.AsArray().Last()!;
            Assert.Equal("state", last["kind"]!.GetValue<string>());
            Assert.Equal("failed", last["state"]!.GetValue<string>());
            Assert.Contains("time limit", last["text"]!.GetValue<string>());
            // The lock is free again.
            var next = await rig.StartAsync("ok", host: host);
            Assert.Equal("succeeded", (await rig.WaitFinishedAsync(next["runId"]!.GetValue<string>(), host))["state"]!.GetValue<string>());
        }
        finally
        {
            KillIfAlive(childPid);
        }
    }

    [Fact]
    public async Task The_machine_lock_keeps_another_holder_from_running_a_build()
    {
        await using var rig = await BuildRig.CreateAsync();
        Directory.CreateDirectory(Path.Combine(rig.Env.Paths.Data, "build", "work"));
        using var other = new FileStream(Path.Combine(rig.Env.Paths.Data, "build", "work", "machine.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var (status, body) = await rig.SendAsync(BuildRuntimeOperation.Start, new { recipe = "demo", expectedCommit = rig.Head, parameters = new { mode = "ok" } });

        Assert.Equal(409, status);
        Assert.Equal("build_busy", BuildRig.Code(body));
    }

    [Fact]
    public async Task A_failing_recipe_is_failed_with_its_exit_code()
    {
        await using var rig = await BuildRig.CreateAsync();
        var view = await rig.WaitFinishedAsync((await rig.StartAsync("fail"))["runId"]!.GetValue<string>());

        Assert.Equal("failed", view["state"]!.GetValue<string>());
        Assert.Equal(3, view["exitCode"]!.GetValue<int>());
        Assert.Equal("recipe_failed", view["errorCode"]!.GetValue<string>());
    }

    // ================================================================= events

    [Fact]
    public async Task Events_are_a_cursor_that_survives_reads_acknowledgements_and_a_node_restart()
    {
        await using var rig = await BuildRig.CreateAsync();
        var runId = (await rig.StartAsync("ok"))["runId"]!.GetValue<string>();
        await rig.WaitFinishedAsync(runId);

        var (_, first) = await rig.SendAsync(BuildRuntimeOperation.ReadEvents, new { runId, after = 0 });
        var events = first!["events"]!.AsArray();
        var texts = events.Select(e => e!["text"]?.GetValue<string>()).ToList();
        Assert.Contains(texts, t => t is not null && t.StartsWith("mode=ok"));
        Assert.Contains(texts, t => t == "to-stderr");
        Assert.Equal("compiling", events.First(e => e!["kind"]!.GetValue<string>() == "step")!["step"]!.GetValue<string>());
        Assert.Equal("succeeded", events.Last()!["state"]!.GetValue<string>());
        Assert.True(first["complete"]!.GetValue<bool>());
        var seqs = events.Select(e => e!["seq"]!.GetValue<ulong>()).ToList();
        Assert.Equal(Enumerable.Range(1, seqs.Count).Select(i => (ulong)i), seqs);
        var last = first["lastSeq"]!.GetValue<ulong>();

        // A read in the middle continues exactly there (a link that dropped and came back asks from its own cursor).
        var middle = seqs[seqs.Count / 2];
        var (_, rest) = await rig.SendAsync(BuildRuntimeOperation.ReadEvents, new { runId, after = middle });
        Assert.Equal(seqs.Where(s => s > middle), rest!["events"]!.AsArray().Select(e => e!["seq"]!.GetValue<ulong>()));
        Assert.False(rest["trimmed"]!.GetValue<bool>());

        // Acknowledged events are dropped, never the ones after; an acknowledgement beyond the log is refused.
        var (ackStatus, ack) = await rig.SendAsync(BuildRuntimeOperation.AcknowledgeEvents, new { runId, through = middle });
        Assert.Equal(200, ackStatus);
        Assert.Equal(middle, ack!["ackedThrough"]!.GetValue<ulong>());
        var (aheadStatus, ahead) = await rig.SendAsync(BuildRuntimeOperation.AcknowledgeEvents, new { runId, through = last + 5 });
        Assert.Equal(400, aheadStatus);
        Assert.Equal("cursor_ahead", BuildRig.Code(ahead));

        // The node restarts: a new host on the same folders. The log and the acknowledgement are still there, and the
        // sequence continues rather than starting over.
        var restarted = rig.Restart();
        var (_, afterRestart) = await rig.SendAsync(BuildRuntimeOperation.ReadEvents, new { runId, after = middle }, host: restarted);
        Assert.Equal(seqs.Where(s => s > middle), afterRestart!["events"]!.AsArray().Select(e => e!["seq"]!.GetValue<ulong>()));
        Assert.Equal(middle, (await rig.InspectAsync(runId, restarted))["ackedThrough"]!.GetValue<ulong>());
    }

    [Fact]
    public async Task A_run_cut_short_by_a_node_restart_is_failed_and_its_events_stay_readable()
    {
        await using var rig = await BuildRig.CreateAsync();
        var runId = (await rig.StartAsync("ok"))["runId"]!.GetValue<string>();
        await rig.WaitFinishedAsync(runId);
        var (_, before) = await rig.SendAsync(BuildRuntimeOperation.ReadEvents, new { runId, after = 0 });
        var lastBefore = before!["lastSeq"]!.GetValue<ulong>();

        // As a crash mid-run leaves it on disk: the record still says running.
        var file = Path.Combine(rig.RunFolder(runId), "run.json");
        var record = JsonNode.Parse(File.ReadAllText(file))!;
        record["state"] = "running";
        record["endedAt"] = null;
        File.WriteAllText(file, record.ToJsonString());

        var restarted = rig.Restart();
        var view = await rig.InspectAsync(runId, restarted);
        Assert.Equal("failed", view["state"]!.GetValue<string>());
        Assert.Equal("node_restarted", view["errorCode"]!.GetValue<string>());
        var (_, after) = await rig.SendAsync(BuildRuntimeOperation.ReadEvents, new { runId, after = lastBefore }, host: restarted);
        var added = Assert.Single(after!["events"]!.AsArray());
        Assert.Equal(lastBefore + 1, added!["seq"]!.GetValue<ulong>());
        Assert.Equal("failed", added["state"]!.GetValue<string>());
        // The restarted node can start a build: nothing is held.
        var next = await rig.StartAsync("ok", host: restarted);
        Assert.Equal("succeeded", (await rig.WaitFinishedAsync(next["runId"]!.GetValue<string>(), restarted))["state"]!.GetValue<string>());
    }

    // ================================================================= artefacts

    [Fact]
    public async Task An_artefact_streams_with_its_size_and_hash_and_only_when_the_run_recorded_it()
    {
        await using var rig = await BuildRig.CreateAsync();
        var runId = (await rig.StartAsync("hang", requestId: "hang-2"))["runId"]!.GetValue<string>();
        var childFile = Path.Combine(rig.RunFolder(runId), "work", "child.pid");
        await WaitUntilAsync(() => File.Exists(childFile) && File.ReadAllText(childFile).Trim().Length > 0);
        var childPid = int.Parse(File.ReadAllText(childFile).Trim());
        using var cleanup = new Cleanup(() => KillIfAlive(childPid));
        var (earlyStatus, early) = await rig.SendAsync(BuildRuntimeOperation.FetchArtifact, new { runId, name = "out.bin" });
        Assert.Equal(409, earlyStatus);
        Assert.Equal("run_not_finished", BuildRig.Code(early));
        await rig.SendAsync(BuildRuntimeOperation.Cancel, new { runId });
        // A cancelled run still lists what it wrote before it was stopped (the script writes it before it hangs).
        var view = await rig.InspectAsync(runId);
        var recorded = Assert.Single(view["artifacts"]!.AsArray())!;

        var answer = await rig.Host.ExecuteAsync(BuildRig.RuntimeId,
            rig.Grant(BuildRuntimeOperation.FetchArtifact, new { runId, name = "out.bin" }, "fetch-1"), CancellationToken.None);
        Assert.Equal(200, answer.Status);
        await using var stream = answer.Stream!;
        var bytes = new MemoryStream();
        await stream.CopyToAsync(bytes);
        Assert.Equal(recorded["size"]!.GetValue<long>(), bytes.Length);
        Assert.Equal(recorded["sha256"]!.GetValue<string>(), BuildRig.Sha256(bytes.ToArray()));
        Assert.Equal(recorded["sha256"]!.GetValue<string>(), answer.Headers!.First(h => h.Key == "x-leaf-artifact-sha256").Value);
        Assert.Equal(bytes.Length.ToString(), answer.Headers!.First(h => h.Key == "content-length").Value);

        foreach (var name in new[] { "missing.bin", "../run.json", "a/b" })
        {
            var (status, body) = await rig.SendAsync(BuildRuntimeOperation.FetchArtifact, new { runId, name });
            Assert.True(status is 400 or 404, $"{name}: {status} {body}");
        }

        // A file that is no longer what the run recorded is refused, not served.
        await stream.DisposeAsync();
        File.AppendAllText(Path.Combine(rig.RunFolder(runId), "output", "artifacts", "out.bin"), "tamper");
        var (changedStatus, changed) = await rig.SendAsync(BuildRuntimeOperation.FetchArtifact, new { runId, name = "out.bin" });
        Assert.Equal(409, changedStatus);
        Assert.Equal("artifact_changed", BuildRig.Code(changed));
    }

    // ================================================================= through the forward

    [Fact]
    public async Task Only_a_build_grant_signed_for_the_current_pairing_route_and_time_reaches_the_runtime()
    {
        await using var rig = await BuildRig.CreateAsync();
        await using var runtimes = new RuntimeManager(rig.Env);
        runtimes.Load();
        await runtimes.ProbeOnceAsync(CancellationToken.None);
        var pairing = rig.Env.StateStore.Load().Pairing;
        var target = new RuntimeForwardTarget(runtimes, activePairing: () => pairing, build: rig.Host);
        var payload = new { recipe = "demo", expectedCommit = rig.Head, parameters = new { mode = "ok" } };
        using var stranger = NoiseKeyPair.Generate();

        Task<ForwardUpstreamResponse> Exchange(string path, BuildRuntimeGrant grant) => ExchangeAsync(target, path, JsonSerializer.SerializeToUtf8Bytes(grant));

        // Routes: only the six commands, POST, no query, never a GET.
        Assert.Equal(ForwardErrorCodes.RouteNotAllowed, target.Decide(ForwardOpen.Http(BuildRig.RuntimeId, "POST", "/build/v1/shell", "", [], 3)).RefusalCode);
        Assert.Equal(ForwardErrorCodes.RouteNotAllowed, target.Decide(ForwardOpen.Http(BuildRig.RuntimeId, "POST", "/build/v1/start", "x=1", [], 3)).RefusalCode);
        Assert.Equal(ForwardErrorCodes.RouteNotAllowed, target.Decide(ForwardOpen.Http(BuildRig.RuntimeId, "GET", "/build/v1/start", "", [], 0)).RefusalCode);
        Assert.Equal(ForwardErrorCodes.RouteNotAllowed, target.Decide(ForwardOpen.Http(BuildRig.RuntimeId, "POST", "/ai-session/v1/start", "", [], 3)).RefusalCode);

        // Grants: another key, another operation's path, expired, a session grant, tampered payload, no pairing.
        var good = rig.Grant(BuildRuntimeOperation.Start, payload, "forward-1");
        await Assert.ThrowsAsync<ForwardTargetException>(() => Exchange("/build/v1/start", rig.Grant(BuildRuntimeOperation.Start, payload, "forward-2", key: stranger)));
        await Assert.ThrowsAsync<ForwardTargetException>(() => Exchange("/build/v1/cancel", good));
        await Assert.ThrowsAsync<ForwardTargetException>(() => Exchange("/build/v1/start",
            rig.Grant(BuildRuntimeOperation.Start, payload, "forward-3", expires: DateTimeOffset.UtcNow.AddSeconds(-5))));
        await Assert.ThrowsAsync<ForwardTargetException>(() => Exchange("/build/v1/start",
            rig.Grant(BuildRuntimeOperation.Start, payload, "forward-4", expires: DateTimeOffset.UtcNow.AddMinutes(10))));
        await Assert.ThrowsAsync<ForwardTargetException>(() => Exchange("/build/v1/start", good with { Payload = JsonSerializer.SerializeToUtf8Bytes(new { recipe = "publish-real", expectedCommit = rig.Head }) }));
        var session = SessionRuntimeGrant.Issue(rig.Signer, new(BuildRig.NodeId, BuildRig.RuntimeId, "s", 0, "owner-1", "w"), SessionRuntimeOperation.Start, "forward-5",
            DateTimeOffset.UtcNow.AddSeconds(30), JsonSerializer.SerializeToUtf8Bytes(payload));
        await Assert.ThrowsAsync<ForwardTargetException>(() => ExchangeAsync(target, "/build/v1/start", JsonSerializer.SerializeToUtf8Bytes(session)));
        Assert.Empty(Directory.Exists(Path.Combine(rig.Env.Paths.Data, "build", "work")) ? Directory.GetDirectories(Path.Combine(rig.Env.Paths.Data, "build", "work")) : []);

        await using var accepted = await Exchange("/build/v1/start", good);
        Assert.Equal(202, accepted.Status);
        using var answer = JsonDocument.Parse(await new StreamReader(accepted.Body).ReadToEndAsync());
        var runId = answer.RootElement.GetProperty("runId").GetString()!;
        Assert.Equal("application/json", accepted.Headers.First(h => h.Key == "content-type").Value);
        await rig.WaitFinishedAsync(runId);

        // A node whose pairing lost its pin (revoked, unpaired) refuses everything at once.
        pairing = null;
        Assert.Equal(ForwardErrorCodes.RouteNotAllowed, target.Decide(ForwardOpen.Http(BuildRig.RuntimeId, "POST", "/build/v1/inspect", "", [], 3)).RefusalCode);
    }

    private sealed class Cleanup(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private static async Task<ForwardUpstreamResponse> ExchangeAsync(RuntimeForwardTarget target, string path, byte[] body)
    {
        var open = ForwardOpen.Http(BuildRig.RuntimeId, "POST", path, "", [new("authorization", "Bearer must-be-stripped")], body.Length);
        var decision = target.Decide(open);
        Assert.True(decision.Accepted, decision.RefusalMessage);
        using var stream = new MemoryStream(body);
        return await target.ExchangeAsync(open, decision, stream, CancellationToken.None);
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void KillIfAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(true);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(100);
    }
}
