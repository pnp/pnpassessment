#nullable enable
using System.IO.Compression;
using System.Text.Json;
using PnP.Scanning.Core.Pipeline.Contracts.Module;

namespace PnP.Scanning.Core.Pipeline.Contracts.Shared;

/// <summary>
/// Serializes detached source contracts in versioned envelopes and normalizes scope keys.
/// </summary>
internal static class CollectionJson
{
    /// <summary>
    /// Copies matching contract properties through detached JSON serialization.
    /// </summary>
    internal static T Convert<T>(object value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;

    /// <summary>
    /// Encodes a typed source value directly into gzip-compressed UTF-8 JSON bytes without intermediate giant strings.
    /// </summary>
    internal static byte[] Bytes<T>(T value)
    {
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Fastest, leaveOpen: true))
            JsonSerializer.Serialize(gzip, new { schemaVersion = 1, value });
        return output.ToArray();
    }

    /// <summary>
    /// Deserializes a required versioned source artifact (gzip-compressed or plain UTF-8 JSON) and rejects absent content.
    /// </summary>
    internal static T Read<T>(byte[]? bytes)
    {
        if (bytes == null)
            throw new SnapshotIntegrityException("A required Classic Page source artifact was not acquired.");
        if (bytes.Length == 0)
            throw new SnapshotIntegrityException("Classic Page source artifact is empty.");
        using JsonDocument document = ParseDocument(bytes);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("schemaVersion", out JsonElement version) ||
            version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out int number) || number < 1 ||
            !root.TryGetProperty("value", out JsonElement value))
            throw new ArgumentException("Module JSON requires a positive schemaVersion and a value.", nameof(bytes));
        return value.Deserialize<T>() ??
               throw new SnapshotIntegrityException("Classic Page source artifact is empty.");
    }

    private static JsonDocument ParseDocument(byte[] bytes)
    {
        using MemoryStream input = new(bytes, writable: false);
        if (!IsGzip(bytes))
        {
            try
            {
                return JsonDocument.Parse(input);
            }
            catch (JsonException ex)
            {
                throw new SnapshotIntegrityException($"Classic Page source artifact has invalid JSON: {ex.Message}", ex);
            }
        }

        if (bytes.Length < 18)
            throw new SnapshotIntegrityException("Classic Page source artifact has a truncated gzip frame.");
        try
        {
            using GZipStream gzip = new(input, CompressionMode.Decompress, leaveOpen: true);
            return JsonDocument.Parse(gzip);
        }
        catch (InvalidDataException ex)
        {
            throw new SnapshotIntegrityException($"Classic Page source artifact has invalid gzip data: {ex.Message}", ex);
        }
        catch (JsonException ex)
        {
            throw new SnapshotIntegrityException($"Classic Page source artifact has invalid JSON: {ex.Message}", ex);
        }
    }

    /// <summary>Recognizes RFC 1952 gzip header bytes, distinct from UTF-8 JSON objects starting with '{'.</summary>
    internal static bool IsGzip(byte[] bytes) => bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B;

    /// <summary>
    /// Reads the persisted source-kind discriminator from observation metadata.
    /// </summary>
    internal static string Kind(SourceRecord record) => Kind(record.Metadata.Json);

    /// <summary>
    /// Reads the persisted source-kind discriminator from observation metadata.
    /// </summary>
    internal static string Kind(CollectedObservation record) => Kind(record.Metadata.Json);

    /// <summary>
    /// Reads the persisted source-kind discriminator directly from metadata JSON without cloning a JsonElement.
    /// </summary>
    internal static string Kind(string metadataJson)
    {
        using JsonDocument document = JsonDocument.Parse(metadataJson);
        return document.RootElement.GetProperty("value").GetProperty("kind").GetString()!;
    }

    /// <summary>
    /// Reads the optional source-kind discriminator from metadata JSON, returning empty when a module omits it.
    /// </summary>
    internal static string TryKind(string metadataJson)
    {
        using JsonDocument document = JsonDocument.Parse(metadataJson);
        return document.RootElement.TryGetProperty("value", out JsonElement value) &&
               value.ValueKind == JsonValueKind.Object &&
               value.TryGetProperty("kind", out JsonElement kind) &&
               kind.ValueKind == JsonValueKind.String
            ? kind.GetString()!
            : "";
    }

    /// <summary>
    /// Builds a stable case-insensitive site/Web scope key without changing native file identity.
    /// </summary>
    internal static string WebKey(string siteUrl, string webUrl) =>
        siteUrl.TrimEnd('/').ToLowerInvariant() + "|" + webUrl.ToLowerInvariant();
}