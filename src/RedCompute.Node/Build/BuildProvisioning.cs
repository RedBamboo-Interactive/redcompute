using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using RedCompute.Core.Storage;
using RedCompute.NodeLink;

namespace RedCompute.Node.Build;

/// <summary>A refusal of a <c>build.v1</c> operation: a typed code the server relays, and the HTTP status it maps to.</summary>
public sealed class BuildRuntimeException(string code, string message, int status = 409) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}

/// <summary>
/// What the node's owner provisioned for the runtime (<c>leaf-node runtime provision build.v1</c>), kept in
/// <c>&lt;data&gt;/build/&lt;runtime id&gt;.json</c>: the manifest path with the SHA-256 it had then, the repositories recipes
/// name, the build root and the extra environment (the node's own configuration, never the server's). The server never
/// reads or changes any of it.
/// </summary>
public sealed record BuildProvisioning
{
    public required string RuntimeId { get; init; }
    public required string ManifestPath { get; init; }
    public required string ManifestSha256 { get; init; }
    public required Dictionary<string, string> Repos { get; init; }
    public required string BuildRoot { get; init; }
    public Dictionary<string, string> Environment { get; init; } = [];
    public DateTimeOffset ProvisionedAt { get; init; }
}

/// <summary>The node-side settings file (<c>--settings</c>): <c>{buildRoot?, environment?{NAME: value}}</c>.</summary>
public sealed record BuildSettings(string? BuildRoot, Dictionary<string, string>? Environment)
{
    private static readonly Regex VariableName = new("^[A-Z_][A-Z0-9_]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>Variables a build must not have replaced: the loader and runtime hooks, and this runtime's own names.</summary>
    private static readonly string[] Reserved = ["PATH", "LD_PRELOAD", "LD_LIBRARY_PATH", "DOTNET_STARTUP_HOOKS", "COMSPEC", "PATHEXT"];

    public string? Validate()
    {
        if (BuildRoot is not null && !Path.IsPathFullyQualified(BuildRoot)) return "buildRoot must be an absolute path.";
        foreach (var (name, value) in Environment ?? [])
        {
            if (!VariableName.IsMatch(name) || name.StartsWith("LEAF_BUILD_", StringComparison.Ordinal) || Reserved.Contains(name))
                return $"environment variable '{name}' is not allowed (upper-case letters, digits and '_'; not PATH, a loader variable or LEAF_BUILD_*).";
            if (value.Length > 2000 || value.Any(char.IsControl)) return $"environment variable '{name}' is at most 2000 characters, with no control characters.";
        }
        return null;
    }
}

public static class BuildProvisioningStore
{
    private static string Folder(NodePaths paths) => Path.Combine(paths.Data, "build");

    public static string FileFor(NodePaths paths, string runtimeId) => Path.Combine(Folder(paths), runtimeId + ".json");

    public static string DefaultBuildRoot(NodePaths paths) => Path.Combine(Folder(paths), "work");

    public static BuildProvisioning? Load(NodePaths paths, string runtimeId)
    {
        var file = FileFor(paths, runtimeId);
        if (!File.Exists(file)) return null;
        try
        {
            return JsonSerializer.Deserialize<BuildProvisioning>(TransientFileLocks.Retry(() => File.ReadAllText(file), TransientFileLocks.SmallFile),
                NodeStateStore.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void Save(NodePaths paths, BuildProvisioning provisioning)
    {
        Directory.CreateDirectory(Folder(paths));
        DurableFile.WriteAllText(FileFor(paths, provisioning.RuntimeId), JsonSerializer.Serialize(provisioning, NodeStateStore.Json),
            UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    public static string Sha256OfFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>
    /// Why the runtime refuses runs, or null when it may run: not provisioned, or the manifest file is gone, unreadable or no
    /// longer the bytes the owner provisioned (it stays refused until the owner provisions it again).
    /// </summary>
    public static (string Code, string Message)? Refusal(NodePaths paths, string runtimeId, out BuildProvisioning? provisioning, out RecipeManifest? manifest)
    {
        manifest = null;
        provisioning = Load(paths, runtimeId);
        if (provisioning is null)
            return ("build_not_provisioned", "This node's owner has not provisioned the build runtime (leaf-node runtime provision build.v1).");
        try
        {
            var bytes = File.ReadAllBytes(provisioning.ManifestPath);
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), provisioning.ManifestSha256, StringComparison.Ordinal))
                return ("manifest_changed", "The recipe manifest changed since the node's owner provisioned it; provision it again.");
            manifest = RecipeManifest.Parse(bytes, out var problem);
            if (manifest is null) return ("manifest_invalid", problem ?? "The recipe manifest is invalid.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return ("manifest_missing", "The recipe manifest cannot be read; provision it again.");
        }
        return null;
    }
}
