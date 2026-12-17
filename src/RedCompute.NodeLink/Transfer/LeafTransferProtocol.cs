using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RedCompute.NodeLink.Transfer;

/// <summary>
/// <see cref="LinkFeatures.LeafTransferV1"/> (transfer ownership, slice 1a; contract in <c>docs/leaf-transfer-node-link.md</c>):
/// what the server may ask a Leaf Node whose owner allowed a transfer, and only while the kernel armed one.
/// <list type="bullet">
/// <item><see cref="DescribeMethod"/>: the machine (OS, architecture), the free disk at the receiver's data root, and the
/// receiver RedLeaf if one is installed (its version, whether this node prepared it).</item>
/// <item><see cref="PrepareReceiverMethod"/>: install the receiver RedLeaf from the official signed Linux installer of one
/// exact release, per user, beside leaf-node, in its own data root. Answers at once; progress follows as
/// <see cref="ProgressNotification"/> and <see cref="StatusMethod"/>.</item>
/// <item><see cref="SetupCodeMethod"/>: the receiver's one-time setup code, read from its private data folder, so no one
/// types it.</item>
/// <item>A <c>transfer.http</c> forward (<see cref="Forward.ForwardChannel.LeafTransfer"/>) to runtime
/// <see cref="ReceiverRuntime"/>: <c>POST</c> <see cref="RestorePath"/> with operation <c>stage</c>, <c>status</c> or
/// <c>cancel</c>, and <c>POST</c> <see cref="WarmCataloguePath"/>, bodies forwarded byte for byte to the receiver on
/// loopback.</item>
/// </list>
/// Every method and the forward need an end-to-end encrypted link (the node checks the session's peer key).
/// </summary>
public static class LeafTransferProtocol
{
    public const string Feature = LinkFeatures.LeafTransferV1;

    public const string DescribeMethod = "transfer.describe";
    public const string PrepareReceiverMethod = "transfer.prepare-receiver";
    public const string StatusMethod = "transfer.status";
    public const string SetupCodeMethod = "transfer.receiver-setup-code";

    /// <summary>Node to server: one operation's progress (<see cref="TransferProgress"/>), best effort; read <see cref="StatusMethod"/> to be sure.</summary>
    public const string ProgressNotification = "transfer.progress";

    public static IReadOnlyList<string> Methods { get; } = [DescribeMethod, PrepareReceiverMethod, StatusMethod, SetupCodeMethod];

    /// <summary>The forward's runtime id for the receiver RedLeaf (the only one a <c>transfer.http</c> OPEN may name).</summary>
    public const string ReceiverRuntime = "leaf-receiver";

    public const string RestorePath = "/api/setup/leaf-move/restore";
    public const string WarmCataloguePath = "/api/setup/leaf-move/warm-assets-catalogue";

    /// <summary>The receiver's header for the warm catalogue's setup code (its restore body carries <c>setupCode</c>).</summary>
    public const string SetupCodeHeader = "x-leaf-setup-code";

    /// <summary>The restore operations slice 1a forwards. The offline window's (stage-final, promote…) go over HTTPS, not the link.</summary>
    public static IReadOnlyList<string> RestoreOperations { get; } = ["stage", "status", "cancel"];

    /// <summary>RedLeaf's <c>LeafMoveContract.MaxRequestBytes</c>.</summary>
    public const long MaxRestoreBodyBytes = 1024 * 1024;

    /// <summary>RedLeaf's <c>LeafMoveContract.MaxAdoptionCatalogueBytes</c>.</summary>
    public const long MaxWarmCatalogueBytes = 512L * 1024 * 1024;

    /// <summary>The only request headers a transfer forward carries to the receiver (lower case).</summary>
    public static IReadOnlyList<string> ForwardedRequestHeaders { get; } = ["content-type", "accept", SetupCodeHeader];

    /// <summary>The only response headers a transfer forward carries back.</summary>
    public static IReadOnlyList<string> ForwardedResponseHeaders { get; } = ["content-type", "cache-control", "retry-after"];

    /// <summary>The official Linux installer's release download prefix; an installer URL is this, a release tag, and <c>/install.sh</c>.</summary>
    public const string OfficialInstallerPrefix = "https://github.com/RedBamboo-Interactive/redleaf-releases/releases/download/";

    public const string InstallerFileName = "install.sh";

    /// <summary>The installer is a small shell script; anything larger is not it.</summary>
    public const int MaxInstallerBytes = 1024 * 1024;

    private static readonly Regex ReleaseTag = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant);

    /// <summary>Whether <paramref name="url"/> is exactly an official release's <c>install.sh</c> (no query, no fragment).</summary>
    public static bool IsOfficialInstallerUrl(string? url, string prefix = OfficialInstallerPrefix)
    {
        if (url is null || !url.StartsWith(prefix, StringComparison.Ordinal) || !url.EndsWith("/" + InstallerFileName, StringComparison.Ordinal))
            return false;
        var tag = url[prefix.Length..^(InstallerFileName.Length + 1)];
        return ReleaseTag.IsMatch(tag) && !tag.Contains("..", StringComparison.Ordinal)
            && Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps
            && parsed.Query.Length == 0 && parsed.Fragment.Length == 0;
    }

    /// <summary>
    /// The top-level <c>operation</c> of a restore body, or null when the body is not one JSON object with a string
    /// <c>operation</c> (once). Reads nothing else, so no credential member is ever looked at.
    /// </summary>
    public static string? RestoreOperation(ReadOnlySpan<byte> body)
    {
        try
        {
            var reader = new Utf8JsonReader(body, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 64 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            string? operation = null;
            var seen = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject) break;
                if (reader.TokenType != JsonTokenType.PropertyName) return null;
                var isOperation = reader.ValueTextEquals("operation");
                if (!reader.Read()) return null;
                if (isOperation)
                {
                    if (seen || reader.TokenType != JsonTokenType.String) return null;
                    seen = true;
                    operation = reader.GetString();
                }
                else
                {
                    reader.Skip();
                }
            }
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) return null;
            return operation;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsForwardedRestoreOperation(string? operation)
        => operation is not null && RestoreOperations.Contains(operation, StringComparer.Ordinal);

    /// <summary>Lower-case hex SHA-256.</summary>
    public static bool IsSha256(string? value)
        => value is { Length: 64 } && value.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    /// <summary>A RedLeaf product version: major.minor.patch with an optional pre-release or build suffix, at most 64 characters.</summary>
    public static bool IsVersion(string? value)
        => value is { Length: > 0 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+')
           && AgentVersions.IsValid(value);
}

/// <summary>The feature's error codes: RPC error codes, progress <c>error</c> values and forward reset codes.</summary>
public static class LeafTransferErrors
{
    /// <summary>The node's owner did not allow transfers here (or withdrew it since the hello).</summary>
    public const string NotAllowed = "transfer_not_allowed";

    /// <summary>The link is not end-to-end encrypted to the pinned server key.</summary>
    public const string LinkNotEncrypted = "link_not_encrypted";

    /// <summary>Not Linux on x86-64: slice 1a installs only the Linux receiver.</summary>
    public const string UnsupportedOs = "transfer_unsupported_os";

    /// <summary>Another prepare-receiver (for a different version or installer) is in flight.</summary>
    public const string Busy = "transfer_busy";

    /// <summary>The installer URL is not an official release's <c>install.sh</c>.</summary>
    public const string InstallerNotOfficial = "installer_not_official";

    /// <summary>The downloaded installer's SHA-256 is not the one the server checked; nothing was run.</summary>
    public const string InstallerSha256Mismatch = "installer_sha256_mismatch";

    /// <summary>The installer could not be downloaded.</summary>
    public const string InstallerUnavailable = "installer_unavailable";

    /// <summary>The installer ran and failed; the message carries its last lines (no setup code).</summary>
    public const string InstallFailed = "receiver_install_failed";

    /// <summary>The receiver already installed here is newer than the version asked: never downgraded.</summary>
    public const string ReceiverNewer = "receiver_newer";

    /// <summary>The installer installed another version than the one asked (the channel moved on).</summary>
    public const string ReceiverVersionMismatch = "receiver_version_mismatch";

    /// <summary>Another RedLeaf owns this user's <c>redleaf.service</c> or 127.0.0.1:18804.</summary>
    public const string ReceiverConflict = "receiver_conflict";

    /// <summary>No receiver prepared by this node (the setup code and the forward need one).</summary>
    public const string ReceiverNotPrepared = "receiver_not_prepared";

    /// <summary>The receiver issued no setup code (already claimed, or not ready yet).</summary>
    public const string SetupCodeUnavailable = "receiver_setup_code_unavailable";

    /// <summary>A forward to a restore operation other than <see cref="LeafTransferProtocol.RestoreOperations"/>, or an unreadable body.</summary>
    public const string OperationNotAllowed = "transfer_operation_not_allowed";

    /// <summary>The node could not reach the receiver on loopback.</summary>
    public const string ReceiverUnreachable = "receiver_unreachable";

    /// <summary>The owner's kill-all, a disallow or the agent stopping ended the operation.</summary>
    public const string Cancelled = "transfer_cancelled";
}

/// <summary>The receiver channels the installer accepts.</summary>
public static class LeafTransferChannels
{
    public const string Nightly = "nightly";
    public const string Stable = "stable";

    public static bool IsChannel(string? value) => value is Nightly or Stable;
}

/// <summary>
/// <c>transfer.prepare-receiver</c>'s parameters, exactly: <c>version</c> (the source's product version),
/// <c>installerUrl</c> (an official release's <c>install.sh</c>), <c>installerSha256</c> (the server checked it against
/// the signed release; the node checks the bytes it downloads against it) and optionally <c>channel</c>
/// (<c>nightly</c>, the default, or <c>stable</c>: the release channel the installer follows).
/// </summary>
public sealed record PrepareReceiverRequest(string Version, string InstallerUrl, string InstallerSha256, string Channel = LeafTransferChannels.Nightly)
{
    private static readonly string[] Members = ["version", "installerUrl", "installerSha256", "channel"];

    /// <summary>The request in <paramref name="parameters"/>, or null with the problem (a member's name, never its value).</summary>
    /// <paramref name="code"/> is <c>invalid_params</c>, or <see cref="LeafTransferErrors.InstallerNotOfficial"/> for a URL
    /// that is not an official installer's.
    public static PrepareReceiverRequest? Parse(JsonElement parameters, out string? problem, out string code,
        string installerPrefix = LeafTransferProtocol.OfficialInstallerPrefix)
    {
        problem = null;
        code = LinkErrorCodes.InvalidParams;
        if (parameters.ValueKind != JsonValueKind.Object) return Fail("The parameters are one object.", out problem);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var member in parameters.EnumerateObject())
        {
            if (!Members.Contains(member.Name, StringComparer.Ordinal))
                return Fail($"Unknown member: the parameters are exactly {string.Join(", ", Members)}.", out problem);
            if (member.Value.ValueKind != JsonValueKind.String || !values.TryAdd(member.Name, member.Value.GetString()!))
                return Fail($"'{member.Name}' must be one string.", out problem);
        }
        if (!values.TryGetValue("version", out var version) || !LeafTransferProtocol.IsVersion(version))
            return Fail("'version' must be a product version (major.minor.patch).", out problem);
        if (!values.TryGetValue("installerUrl", out var url) || !LeafTransferProtocol.IsOfficialInstallerUrl(url, installerPrefix))
        {
            code = LeafTransferErrors.InstallerNotOfficial;
            return Fail("'installerUrl' must be an official RedLeaf release's install.sh.", out problem);
        }
        if (!values.TryGetValue("installerSha256", out var sha) || !LeafTransferProtocol.IsSha256(sha))
            return Fail("'installerSha256' must be 64 lower-case hex digits.", out problem);
        var channel = values.GetValueOrDefault("channel") ?? LeafTransferChannels.Nightly;
        if (!LeafTransferChannels.IsChannel(channel)) return Fail("'channel' must be nightly or stable.", out problem);
        return new PrepareReceiverRequest(version, url, sha, channel);
    }

    public JsonObject ToJson() => new()
    {
        ["version"] = Version, ["installerUrl"] = InstallerUrl, ["installerSha256"] = InstallerSha256, ["channel"] = Channel,
    };

    private static PrepareReceiverRequest? Fail(string message, out string? problem)
    {
        problem = message;
        return null;
    }
}

/// <summary>Where an operation stands.</summary>
public static class TransferStates
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
}

/// <summary>The steps of <c>prepare-receiver</c>, in order.</summary>
public static class TransferPhases
{
    public const string Checking = "checking";
    public const string Downloading = "downloading";
    public const string Verifying = "verifying";
    public const string Installing = "installing";
    public const string Confirming = "confirming";
    public const string Ready = "ready";
}

/// <summary>
/// One operation's state, as <see cref="LeafTransferProtocol.ProgressNotification"/> carries it and
/// <see cref="LeafTransferProtocol.StatusMethod"/> answers it. <paramref name="Sequence"/> grows with every change the
/// node makes, across operations, for the life of the agent. Never carries a credential.
/// </summary>
public sealed record TransferProgress(string OperationId, string Operation, string State, string Phase, string Version,
    long Sequence, DateTimeOffset At, string? Error = null, string? Message = null, long? BytesDone = null, long? BytesTotal = null,
    string? InstalledVersion = null)
{
    public bool Terminal => State != TransferStates.Running;

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["operationId"] = OperationId, ["operation"] = Operation, ["state"] = State, ["phase"] = Phase, ["version"] = Version,
            ["sequence"] = Sequence, ["at"] = At.ToString("O"),
        };
        if (Error is not null) json["error"] = Error;
        if (Message is not null) json["message"] = Message;
        if (BytesDone is not null) json["bytesDone"] = BytesDone;
        if (BytesTotal is not null) json["bytesTotal"] = BytesTotal;
        if (InstalledVersion is not null) json["installedVersion"] = InstalledVersion;
        return json;
    }

    /// <summary>A node's progress in <paramref name="json"/>, or null when it is not one (the server drops it).</summary>
    public static TransferProgress? Parse(JsonElement json)
    {
        try
        {
            if (json.ValueKind != JsonValueKind.Object) return null;
            string? Text(string name, int max) => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is { } text && text.Length <= max ? text : null;
            long? Number(string name) => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt64(out var number) && number >= 0 ? number : null;
            if (Text("operationId", 64) is not { Length: > 0 } id || Text("operation", 64) is not { Length: > 0 } operation
                || Text("state", 16) is not (TransferStates.Running or TransferStates.Succeeded or TransferStates.Failed) || Text("phase", 32) is not { } phase
                || Text("version", 64) is not { } version || Number("sequence") is not { } sequence
                || !DateTimeOffset.TryParse(Text("at", 64), null, System.Globalization.DateTimeStyles.RoundtripKind, out var at))
                return null;
            var state = Text("state", 16)!;
            return new TransferProgress(id, operation, state, phase, version, sequence, at, Text("error", 64), Text("message", 2048),
                Number("bytesDone"), Number("bytesTotal"), Text("installedVersion", 64));
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// What may be written to a log about a transfer request: never a body, never a header value. A JSON body is reduced to
/// its operation; a credential-bearing member anywhere is named in <see cref="CredentialMembers"/> so tests and reviews can
/// check that none reaches a log line.
/// </summary>
public static class LeafTransferRedaction
{
    /// <summary>Members of RedLeaf's restore bodies (and the setup header) that carry a secret.</summary>
    public static IReadOnlyList<string> CredentialMembers { get; } =
        ["setupCode", "repositoryCredentials", LeafTransferProtocol.SetupCodeHeader, "accessKeyId", "secretAccessKey", "password", "passphrase"];

    /// <summary>The one line a forwarded exchange leaves in the node's log.</summary>
    public static string Describe(string path, string? operation, long requestBytes, int? status, string outcome)
        => $"receiver {(path == LeafTransferProtocol.RestorePath ? "restore" : path == LeafTransferProtocol.WarmCataloguePath ? "warm-assets-catalogue" : "?")}"
           + (operation is not null && LeafTransferProtocol.IsForwardedRestoreOperation(operation) ? $" operation={operation}" : "")
           + $" requestBytes={requestBytes} status={(status?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-")} outcome={outcome}";

    /// <summary>Replaces every secret in an installer's output line with <c>[redacted]</c>: setup codes have the shape XXXX-XXXX-XXXX-XXXX.</summary>
    public static string ScrubInstallerOutput(string text)
        => Regex.Replace(text, "[0-9A-Z]{4}(?:-[0-9A-Z]{4}){3}", "[redacted]", RegexOptions.CultureInvariant);
}
