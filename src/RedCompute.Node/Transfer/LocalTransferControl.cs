using System.Text.Json.Nodes;
using RedCompute.Node.Pairing;

namespace RedCompute.Node.Transfer;

/// <summary>
/// The control verbs RedCompute on this machine sends to its own user's leaf-node during a transfer of ownership
/// (slice 1b; contract in <c>docs/leaf-transfer-node-link.md</c>, section 7). They are the same local operations the
/// owner can run with the CLI, over the same-user control channel, so the kernel needs no person and no typed command:
/// <list type="bullet">
/// <item><c>local-adoption-describe</c>: can this unpaired PC keep its files for the new server, with which key store.</item>
/// <item><c>local-adoption-key {server, allowFileKey?}</c>: <c>storage adoption-key</c>.</item>
/// <item><c>local-adoption-custody-start {challenge, receiverFingerprint, folder, inventory, quotaBytes?, runtimes?,
/// sessions?}</c> and <c>local-adoption-custody-status</c>: <c>storage prepare-adoption</c>, which hashes the whole
/// original folder (minutes for a large one), so it runs as one operation the caller follows. The same parameters again
/// join it. With <c>runtimes</c> (and <c>sessions</c>) it records them first, as <c>local-adoption-runtimes</c> does: the
/// kernel runs the custody inside the offline window and may talk to the agent itself.</item>
/// <item><c>local-adoption-runtimes {server, runtimes, sessions?}</c>: the runtimes this PC ran as node zero, registered
/// when the pending adoption pairs, and the session worker its Claude Code and Codex sessions need
/// (<see cref="CarriedRuntimes"/>).</item>
/// <item><c>local-adoption-discard {server}</c>: <c>storage discard-adoption</c> (an abort before the grant).</item>
/// <item><c>local-retire {nodeId, leafInstallId}</c>: the transfer target became node zero; its own node pairing ends
/// here, cleanly and without calling the old server (<see cref="NodeAgent.RetireAsync"/>).</item>
/// </list>
/// Errors are <see cref="NodeCommandException"/>s, which the control server answers <c>{ok: false, error, message}</c>.
/// </summary>
internal sealed class LocalTransferControl(NodeAgent agent, NodeEnvironment env)
{
    public const string Describe = "local-adoption-describe";
    public const string Key = "local-adoption-key";
    public const string CustodyStart = "local-adoption-custody-start";
    public const string CustodyStatus = "local-adoption-custody-status";
    public const string Discard = "local-adoption-discard";
    public const string Retire = "local-retire";
    public const string Runtimes = "local-adoption-runtimes";

    private readonly object _gate = new();
    private Custody? _custody;

    public static bool Handles(string? verb) => verb is Describe or Key or CustodyStart or CustodyStatus or Discard or Retire or Runtimes;

    private NodeCommands Commands => new(env, TextWriter.Null);

    public async Task<JsonObject> HandleAsync(string verb, JsonObject request, CancellationToken ct)
    {
        switch (verb)
        {
            case Describe:
            {
                var answer = Commands.DescribeAdoption();
                answer["ok"] = true;
                answer["agentVersion"] = AgentIdentity.Version;
                answer["os"] = AgentIdentity.Os;
                return answer;
            }
            case Key:
            {
                var key = Commands.CreateAdoptionKey(Text(request, "server"), Flag(request, "allowFileKey"));
                return new JsonObject
                {
                    ["ok"] = true,
                    ["publicKey"] = key.PublicKey,
                    ["fingerprint"] = key.Fingerprint,
                    ["keyStore"] = key.KeyStore,
                    ["receiverOrigin"] = key.ReceiverOrigin,
                    ["created"] = key.Created,
                };
            }
            case CustodyStart:
            {
                var custody = new CustodyRequest(Path(request, "challenge"), Text(request, "receiverFingerprint"),
                    Path(request, "folder"), Path(request, "inventory"), Quota(request));
                // Carried with the custody: recorded (or refused) before anything is hashed. Without them, what an
                // earlier local-adoption-runtimes recorded stays.
                var carried = request["runtimes"] is null && request["sessions"] is null ? null : Carry(request);
                var answer = StartCustody(custody);
                if (carried is not null) answer["carried"] = carried;
                return answer;
            }
            case CustodyStatus:
                lock (_gate) return Answer(_custody);
            case Discard:
            {
                var origin = ServerOrigin.Normalize(Text(request, "server"));
                lock (_gate)
                {
                    if (_custody is { Done: false } running && running.Origin == origin) running.Cancel.Cancel();
                }
                var discarded = Commands.DiscardAdoption(origin);
                if (discarded) agent.Reload();
                return new JsonObject { ["ok"] = true, ["discarded"] = discarded };
            }
            case Runtimes:
            {
                var answer = Carry(request);
                answer["ok"] = true;
                return answer;
            }
            case Retire:
            {
                var nodeId = Text(request, "nodeId");
                var installId = Text(request, "leafInstallId");
                if (!NodeServerClient.IsNodeId(nodeId) || !NodeServerClient.IsLeafInstallId(installId))
                    throw new NodeCommandException("invalid_request", "Give the node id and the Leaf install id.", NodeExitCodes.Usage);
                return await agent.RetireAsync(nodeId, installId, ct);
            }
            default:
                throw new NodeCommandException("unknown_verb", $"Unknown control request '{verb}'.");
        }
    }

    /// <summary>
    /// Records <c>{server?, runtimes, sessions?}</c> for the pending adoption (<see cref="CarriedRuntimes.Record"/>) and
    /// answers <c>{runtimes, sessions}</c>: what will be registered at the pairing.
    /// </summary>
    private JsonObject Carry(JsonObject request)
    {
        if (request["runtimes"] is not JsonArray runtimes)
            throw new NodeCommandException("invalid_request", "'runtimes' must be an array.", NodeExitCodes.Usage);
        var server = request["server"] is null ? null : Text(request, "server");
        if (request["sessions"] is not (null or JsonObject))
            throw new NodeCommandException("invalid_request", "'sessions' must be an object.", NodeExitCodes.Usage);
        var carried = CarriedRuntimes.Record(env, server, runtimes, request["sessions"] as JsonObject);
        return new JsonObject
        {
            ["sessions"] = CarriedRuntimes.Load(env)?.Sessions is { } sessions
                ? new JsonObject { ["providers"] = new JsonArray(sessions.Providers.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()) }
                : null,
            ["runtimes"] = new JsonArray(carried.Select(r => (JsonNode)new JsonObject
            {
                ["id"] = r.Id,
                ["kind"] = r.Kind,
                ["managed"] = r.Managed == PluginSdk.Hosting.HostRuntimeManagement.Spawn ? "spawn" : "attach",
                ["keepRunning"] = r.KeepRunning,
                ["port"] = r.Port,
            }).ToArray()),
        };
    }

    private JsonObject StartCustody(CustodyRequest request)
    {
        var pending = env.StateStore.Load().PendingAdoption
                      ?? throw new NodeCommandException("adoption_key_missing", "Prepare the source PC's adoption identity first.", NodeExitCodes.Refused);
        lock (_gate)
        {
            if (_custody is { Done: false } running)
            {
                if (running.Request == request) return Answer(running);
                throw new NodeCommandException("adoption_busy", "This PC is already verifying its original folder for another challenge.",
                    NodeExitCodes.Refused);
            }
            var custody = new Custody(Guid.NewGuid().ToString("N"), request, pending.ReceiverOrigin, new CancellationTokenSource());
            _custody = custody;
            custody.Run = Task.Run(async () =>
            {
                try
                {
                    var document = await Commands.SealAdoptionCustodyAsync(request.Challenge, request.ReceiverFingerprint,
                        request.Folder, request.Inventory, request.Quota, custody.Cancel.Token);
                    lock (_gate) custody.Document = document;
                    agent.Reload(); // the agent pairs by key proof once the moved Leaf took over
                    env.Log.Info($"Sealed the adoption custody for {custody.Origin} (operation {custody.Id}).");
                }
                catch (NodeCommandException error)
                {
                    lock (_gate) (custody.Error, custody.Message) = (error.Code, error.Message);
                }
                catch (OperationCanceledException)
                {
                    lock (_gate) (custody.Error, custody.Message) = ("adoption_cancelled", "The adoption was discarded while the folder was verified.");
                }
                catch (Exception error)
                {
                    env.Log.Warn($"Adoption custody {custody.Id} failed: {error.GetType().Name}.");
                    lock (_gate) (custody.Error, custody.Message) = ("asset_adoption_refused", "This PC could not verify its original folder.");
                }
                finally
                {
                    lock (_gate) custody.Done = true;
                    custody.Cancel.Dispose();
                }
            });
            return Answer(custody);
        }
    }

    private static JsonObject Answer(Custody? custody) => new()
    {
        ["ok"] = true,
        ["operation"] = custody is null ? null : new JsonObject
        {
            ["operationId"] = custody.Id,
            ["receiverOrigin"] = custody.Origin,
            ["state"] = !custody.Done ? "running" : custody.Error is null ? "succeeded" : "failed",
            ["error"] = custody.Error,
            ["message"] = custody.Message,
            ["document"] = custody.Document,
        },
    };

    private static string Text(JsonObject request, string name)
        => request[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length is > 0 and <= 4096
            ? text
            : throw new NodeCommandException("invalid_request", $"'{name}' must be a non-empty string.", NodeExitCodes.Usage);

    private static string Path(JsonObject request, string name)
    {
        var text = Text(request, name);
        return System.IO.Path.IsPathFullyQualified(text)
            ? text
            : throw new NodeCommandException("invalid_request", $"'{name}' must be an absolute path on this machine.", NodeExitCodes.Usage);
    }

    private static bool Flag(JsonObject request, string name)
        => request[name] is null ? false
            : request[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag
            : throw new NodeCommandException("invalid_request", $"'{name}' must be true or false.", NodeExitCodes.Usage);

    private static long? Quota(JsonObject request)
        => request["quotaBytes"] is null ? null
            : request["quotaBytes"] is JsonValue value && value.TryGetValue<long>(out var bytes) && bytes > 0 ? bytes
            : throw new NodeCommandException("invalid_request",
                "'quotaBytes' must be a positive number of bytes.", NodeExitCodes.Usage);

    private sealed record CustodyRequest(string Challenge, string ReceiverFingerprint, string Folder, string Inventory, long? Quota);

    private sealed class Custody(string id, CustodyRequest request, string origin, CancellationTokenSource cancel)
    {
        public string Id { get; } = id;
        public CustodyRequest Request { get; } = request;
        public string Origin { get; } = origin;
        public CancellationTokenSource Cancel { get; } = cancel;
        public Task? Run { get; set; }
        public bool Done { get; set; }
        public string? Error { get; set; }
        public string? Message { get; set; }
        public string? Document { get; set; }
    }
}
