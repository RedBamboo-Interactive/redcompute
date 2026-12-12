using RedCompute.App.Services.Placement;

namespace RedCompute.App.Services.Nodes;

internal sealed record RemoteSessionLaunchTarget(WorkspacePlacement? Workspace, RemoteRepositoryTarget? Repository)
{
    internal string Reference => Repository is { } repository ? $"checkout:{repository.CheckoutId:D}"
        : Workspace is { } workspace ? $"workspace:{workspace.AgentId:D}" : "scratch";
}

internal sealed record RemoteRepositoryTarget(Guid RepositoryId, Guid CheckoutId, string Path, string? Branch, bool MainOnly);
