#nullable enable
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    /// Deserializes a required versioned source artifact (gzip-compressed or plain UTF-8 JSON) using System.Text.Json's
    /// resumable stream reader so large payloads never buffer a whole-document <see cref="JsonDocument"/> DOM in memory.
    /// </summary>
    internal static T Read<T>(byte[]? bytes)
    {
        if (bytes == null)
            throw new SnapshotIntegrityException("A required Classic Page source artifact was not acquired.");
        if (bytes.Length == 0)
            throw new SnapshotIntegrityException("Classic Page source artifact is empty.");

        using MemoryStream input = new(bytes, writable: false);
        CollectionEnvelope<T>? envelope;
        if (!IsGzip(bytes))
        {
            envelope = DeserializeStream<T>(input, bytes);
        }
        else
        {
            if (bytes.Length < 18)
                throw new SnapshotIntegrityException("Classic Page source artifact has a truncated gzip frame.");
            try
            {
                using GZipStream gzip = new(input, CompressionMode.Decompress, leaveOpen: true);
                envelope = DeserializeStream<T>(gzip, bytes);
            }
            catch (InvalidDataException ex)
            {
                throw new SnapshotIntegrityException($"Classic Page source artifact has invalid gzip data: {ex.Message}", ex);
            }
        }

        if (envelope == null ||
            !envelope.HasValue ||
            envelope.SchemaVersion is not { ValueKind: JsonValueKind.Number } version ||
            !version.TryGetInt32(out int number) ||
            number < 1)
            throw new ArgumentException("Module JSON requires a positive schemaVersion and a value.", nameof(bytes));
        if (envelope.Value == null)
            throw new SnapshotIntegrityException("Classic Page source artifact is empty.");
        return envelope.Value;
    }

    private static CollectionEnvelope<T>? DeserializeStream<T>(Stream stream, byte[] rawBytes)
    {
        try
        {
            return JsonSerializer.Deserialize<CollectionEnvelope<T>>(stream);
        }
        catch (InvalidDataException ex)
        {
            throw new SnapshotIntegrityException($"Classic Page source artifact has invalid gzip data: {ex.Message}", ex);
        }
        catch (JsonException ex)
        {
            Exception classified = ClassifyJsonFailure(rawBytes, ex);
            if (ReferenceEquals(classified, ex))
                throw;
            throw classified;
        }
    }

    /// <summary>
    /// Runs only when deserialization fails with <see cref="JsonException"/>: streams the raw bytes through
    /// <see cref="Utf8JsonReader"/> to separate malformed/truncated JSON syntax (<see cref="SnapshotIntegrityException"/>)
    /// and non-object roots (<see cref="ArgumentException"/>) from syntactically valid payloads rejected by domain
    /// converters (<see cref="JsonException"/>).
    /// </summary>
    private static Exception ClassifyJsonFailure(byte[] bytes, JsonException original)
    {
        using MemoryStream input = new(bytes, writable: false);
        Stream stream = IsGzip(bytes)
            ? new GZipStream(input, CompressionMode.Decompress, leaveOpen: true)
            : input;
        try
        {
            byte[] buffer = new byte[16 * 1024];
            int buffered = 0;
            bool isFinalBlock = false;
            bool checkedBom = false;
            JsonReaderState state = default;
            JsonTokenType firstToken = JsonTokenType.None;
            bool sawAnyToken = false;

            while (true)
            {
                if (!isFinalBlock)
                {
                    if (buffered == buffer.Length)
                    {
                        if (buffer.Length == Array.MaxLength)
                            return new SnapshotIntegrityException(
                                $"Classic Page source artifact has an oversized JSON token: {original.Message}",
                                original);
                        int nextSize = buffer.Length > Array.MaxLength / 2 ? Array.MaxLength : buffer.Length * 2;
                        Array.Resize(ref buffer, nextSize);
                    }

                    int read = stream.Read(buffer, buffered, buffer.Length - buffered);
                    if (read == 0)
                        isFinalBlock = true;
                    else
                        buffered += read;
                }

                if (!checkedBom)
                {
                    if (buffered < 3 && !isFinalBlock)
                        continue;
                    checkedBom = true;
                    if (buffered >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                    {
                        buffered -= 3;
                        if (buffered > 0)
                            Buffer.BlockCopy(buffer, 3, buffer, 0, buffered);
                    }
                }

                Utf8JsonReader reader = new(buffer.AsSpan(0, buffered), isFinalBlock, state);
                while (reader.Read())
                {
                    if (!sawAnyToken)
                    {
                        firstToken = reader.TokenType;
                        sawAnyToken = true;
                    }
                }

                int consumed = (int)reader.BytesConsumed;
                int remaining = buffered - consumed;
                if (remaining > 0 && consumed > 0)
                    Buffer.BlockCopy(buffer, consumed, buffer, 0, remaining);
                buffered = remaining;
                state = reader.CurrentState;

                if (isFinalBlock)
                    break;
            }

            if (!sawAnyToken)
                return new SnapshotIntegrityException($"Classic Page source artifact has invalid JSON: {original.Message}", original);
            if (firstToken != JsonTokenType.StartObject)
                return new ArgumentException("Module JSON requires a positive schemaVersion and a value.", "bytes", original);

            // Syntactically valid JSON object root: preserve the original domain/converter JsonException.
            return original;
        }
        catch (InvalidDataException ex)
        {
            return new SnapshotIntegrityException($"Classic Page source artifact has invalid gzip data: {ex.Message}", ex);
        }
        catch (JsonException syntaxEx)
        {
            return new SnapshotIntegrityException($"Classic Page source artifact has invalid JSON: {syntaxEx.Message}", syntaxEx);
        }
        finally
        {
            if (!ReferenceEquals(stream, input))
                stream.Dispose();
        }
    }

    private sealed class CollectionEnvelope<T>
    {
        private T? value;

        [JsonPropertyName("schemaVersion")]
        public JsonElement? SchemaVersion { get; set; }

        [JsonPropertyName("value")]
        public T? Value
        {
            get => value;
            set
            {
                this.value = value;
                HasValue = true;
            }
        }

        [JsonIgnore]
        public bool HasValue { get; private set; }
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