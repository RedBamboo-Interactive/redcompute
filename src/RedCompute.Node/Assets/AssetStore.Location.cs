using System.Buffers;
using System.Text.Json;
using RedCompute.Core.Storage;

namespace RedCompute.Node.Assets;

public sealed partial class AssetStore
{
    /// <summary>Reads the destination metadata without loading the per-file catalogue.</summary>
    internal string ReadFilesLocation(string nodeId)
    {
        const int maxHeaderBytes = 256 * 1024;
        var file = StateFile(nodeId);
        AssetStoreState state;
        try
        {
            state = TransientFileLocks.Retry(() =>
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var length = (int)Math.Min(stream.Length, maxHeaderBytes);
                var buffer = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    var bytes = buffer.AsSpan(0, length);
                    stream.ReadExactly(bytes);
                    return ReadLocationHeader(bytes, isFinalBlock: stream.Length == length);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }, TransientFileLocks.SmallFile);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return PrivateFilesFolder(nodeId);
        }

        ValidateStoreState(state, nodeId, file);
        var (basePath, below) = FilesLocation(nodeId, state);
        return Path.Combine([basePath, .. below]);
    }

    private static AssetStoreState ReadLocationHeader(Span<byte> bytes, bool isFinalBlock)
    {
        var reader = new Utf8JsonReader(bytes, isFinalBlock, default);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException("The asset store location record is invalid.");

        var end = (int)reader.BytesConsumed;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return DeserializeLocationHeader(bytes[..(int)reader.BytesConsumed]);
            if (reader.TokenType != JsonTokenType.PropertyName) break;

            // The Node writes location metadata before the Assets property. Close the header
            // at the preceding value so it can be read using the normal store serializer.
            if (reader.ValueTextEquals("assets"u8))
            {
                bytes[end] = (byte)'}';
                return DeserializeLocationHeader(bytes[..(end + 1)]);
            }

            if (!reader.Read() || !reader.TrySkip()) break;
            end = (int)reader.BytesConsumed;
        }

        throw new InvalidDataException("The asset store location header is incomplete.");
    }

    private static AssetStoreState DeserializeLocationHeader(ReadOnlySpan<byte> bytes) =>
        JsonSerializer.Deserialize<AssetStoreState>(bytes, Json)
        ?? throw new InvalidDataException("The asset store location record is empty.");
}
