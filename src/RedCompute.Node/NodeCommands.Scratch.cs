using System.Text.Json;
using RedCompute.Core.Storage;

namespace RedCompute.Node;

public sealed partial class NodeCommands
{
    private int ScratchLocation(string[] args)
    {
        if (args.FirstOrDefault() != "location")
            throw new NodeCommandException("usage", "Use leaf-node scratch location [--path <absolute local folder>].", NodeExitCodes.Usage);
        var options = ParseOptions(args.Skip(1).ToArray());
        if (options.Count > 1 || options.Count == 1 && !options.ContainsKey("path"))
            throw new NodeCommandException("usage", "Use leaf-node scratch location [--path <absolute local folder>].", NodeExitCodes.Usage);

        var scratch = new LeafNodeScratch(env.Paths.Data, env.Paths.Anchor);
        try
        {
            if (options.TryGetValue("path", out var path))
            {
                if (path is null)
                    throw new NodeCommandException("usage", "--path requires an absolute local folder.", NodeExitCodes.Usage);
                var root = scratch.SetRoot(path);
                env.Audit.Record("local", "scratch-location", "updated", root);
                output.WriteLine(root);
            }
            else output.WriteLine(scratch.Root);
            return NodeExitCodes.Ok;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            throw new NodeCommandException("scratch_unavailable", error.Message, NodeExitCodes.Configuration, error);
        }
    }
}
