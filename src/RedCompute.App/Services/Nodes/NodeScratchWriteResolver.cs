using System.IO;
using System.Text.Json;
using RedCompute.Core.Jobs;
using RedCompute.Core.Storage;
using RedCompute.PluginSdk;
using RedCompute.PluginSdk.Hosting;
using RedCompute.PluginSdk.Hosting.Local;

namespace RedCompute.App.Services.Nodes;

/// <summary>Allows a node worker to grant its verified session allocation as a provider write root.</summary>
internal sealed class NodeScratchWriteResolver(LeafNodeScratch scratch, string runtimeId, ISessionScratchWriteResolver fallback)
    : ISessionScratchWriteResolver
{
    public Task<string?> ResolveWritableAsync(IExecutionHost host, JobProvenance? provenance, string? scratchDirectory)
    {
        if (provenance is not
            {
                Assurance: JobProvenanceAssurance.Verified,
                Origin.Entrypoint.Kind: "node-session-runtime",
                Actor.Id: "redcompute-node-controller",
            })
            return fallback.ResolveWritableAsync(host, provenance, scratchDirectory);

        var session = provenance.Context.FirstOrDefault(reference => reference.Kind == "ai-session")?.Id;
        var node = provenance.Context.FirstOrDefault(reference => reference.Kind == "node")?.Id;
        if (host is not LocalExecutionHost || session is null || node is null
            || !SessionScratch.TryResolveDirectory(host, scratchDirectory, out var requested))
            return Task.FromResult<string?>(null);

        try
        {
            // The runtime issues this provenance during Start. Typed starts allocate in generation zero.
            var allocated = scratch.ReadActive(node, runtimeId, session, generation: 0);
            return Task.FromResult(string.Equals(allocated, requested, host.PathRules.Comparison) ? allocated : null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            return Task.FromResult<string?>(null);
        }
    }
}
