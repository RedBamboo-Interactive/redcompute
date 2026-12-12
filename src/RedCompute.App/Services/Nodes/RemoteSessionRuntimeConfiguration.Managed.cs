using System.IO;
using RedCompute.App.Services.Placement;
using RedCompute.App.Services.SessionBindings;
using RedCompute.Core.Sessions;
using RedCompute.NodeLink;

namespace RedCompute.App.Services.Nodes;

internal sealed partial class RemoteSessionRuntimeConfiguration
{
    private RemoteSessionRuntimeWorkspace? ResolveManaged(SessionRuntimeScope scope, RemoteSessionLifecycleRequest request)
    {
        var target = request.LaunchTarget!;
        if (target.Reference != scope.AccessScope || request.Revision != RemoteSessionLaunchTargetRevision
            || !_config.ManagedProviderInstances.Contains(request.ProviderInstanceId, StringComparer.Ordinal)
            || _getProvider(request.ProviderInstanceId) is not { } provider || !NativeSessionBindingPreparer.Supports(provider)
            || target.Repository is not null && target.Workspace is not null)
            return null;

        var directory = Path.GetDirectoryName(_config.PairingStatePath)!;
        if (target.Repository is { } repository)
        {
            if (!IsAllowedRepository(repository.Path)) return null;
            directory = repository.Path;
        }

        if (request.RuntimeSessionId is { } runtimeSessionId && provider.GetSessionInfo(runtimeSessionId) is { } existing)
        {
            if (existing.ProviderSessionId != request.NativeThreadId || existing.UserId != scope.OwnerId)
                return null;
            directory = existing.ProjectPath;
            if (target.Repository is not null && !IsAllowedRepository(directory)) return null;
        }
        return new(scope.OwnerId, scope.AccessScope, request.Revision, directory, request.ProviderInstanceId,
            provider, new(SessionAccessLevels.Ask, SessionAccessLevels.Ask), target.Repository?.RepositoryId);
    }

    private async Task<RemoteSessionRuntimeWorkspace?> ResolveManagedAsync(SessionRuntimeScope scope,
        RemoteSessionLifecycleRequest request, CancellationToken ct)
    {
        var workspace = ResolveManaged(scope, request);
        if (workspace is null || request.LaunchTarget!.Repository is not { } repository)
            return workspace;

        if (repository.Branch is not { } branch)
        {
            var workTree = await HostGit.RunAsync(_host, repository.Path, ["rev-parse", "--is-inside-work-tree", "--show-prefix"], ct);
            if (workTree is not ["true", ""]) return null;
            return PathsEqual(workspace.ProjectPath, repository.Path) ? workspace : null;
        }

        var resolved = await RepositoryPlacementResolver.BranchFolderAsync(_host, repository.Path, branch, ct);
        if (!resolved.Ok || !IsAllowedRepository(resolved.Value!)
            || repository.MainOnly && !PathsEqual(resolved.Value!, repository.Path))
            return null;
        if (request.RuntimeSessionId is not null && !PathsEqual(resolved.Value!, workspace.ProjectPath))
            return null;
        return workspace with { ProjectPath = resolved.Value! };
    }

    private bool IsAllowedRepository(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        var full = Path.GetFullPath(path);
        foreach (var allowed in _config.ManagedRepositoryRoots)
        {
            var relative = Path.GetRelativePath(allowed, full);
            if (Path.IsPathRooted(relative) || relative == ".."
                || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                continue;
            for (string? directory = full; directory is not null; directory = Path.GetDirectoryName(directory))
            {
                var location = _host.Path(directory);
                if (!_host.Files.DirectoryExists(location)
                    || (_host.Files.GetAttributes(location) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return true;
        }
        return false;
    }

    private static bool PathsEqual(string first, string second)
        => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal const string RemoteSessionLaunchTargetRevision = "typed-launch-v1";
}
