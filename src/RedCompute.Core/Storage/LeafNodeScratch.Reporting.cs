namespace RedCompute.Core.Storage;

public sealed partial class LeafNodeScratch
{
    public sealed record AllocationObservation(string Id, string? Directory, bool? IsTerminal, string WriterState);

    /// <summary>Reads existing receipts and process evidence without acquiring a writer fence.</summary>
    public IEnumerable<AllocationObservation> ObserveAllocations()
    {
        if (!Directory.Exists(Receipts)) yield break;
        CheckDirectoryTree(Receipts);
        foreach (var receipt in Directory.EnumerateFiles(Receipts, "*.json"))
        {
            var key = Path.GetFileNameWithoutExtension(receipt);
            if (key.Length != 64 || key.AsSpan().ContainsAnyExcept("0123456789abcdef")) continue;
            yield return ObserveAllocation(receipt, key);
        }
    }

    private static AllocationObservation ObserveAllocation(string receipt, string key)
    {
        string? directory = null;
        try
        {
            if (!RegularFile(receipt)) return new(key, null, null, "unknown");
            directory = ReadAllocation(receipt);
            var terminal = DirectoryEntryExists(receipt + ".terminal");
            if (directory is null) return new(key, null, terminal, "unknown");
            if (terminal && RegularFile(receipt + ".reclaimed") && !DirectoryEntryExists(directory))
                return new(key, directory, true, "reclaimed");

            CheckDirectoryTree(directory);
            var lease = ProcessLeasePath(directory, key);
            CheckDirectoryTree(Path.GetDirectoryName(lease)!);
            if (!RegularFile(lease) || !RegularFile(lease + ".tracked")
                || !MatchesIdentity(directory, ReadText(lease + ".tracked")))
                return new(key, directory, terminal, "unknown");

            // A durable marker can outlive a crashed writer. Its absence does not reserve the directory.
            return new(key, directory, terminal, Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(lease)!,
                key + ".*.writer").Any() ? "writer-evidence" : "no-writer-evidence");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException
                                      or ArgumentException)
        {
            return new(key, directory, null, "unknown");
        }
    }
}