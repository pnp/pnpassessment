#nullable enable
using System.Text.Json;

namespace PnP.Scanning.Core.Pipeline.Contracts.Shared;

/// <summary>Preserves a versioned module payload independently of the database schema version.</summary>
internal sealed record VersionedJson
{
    public static VersionedJson Empty { get; } = From(new { });

    public VersionedJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("schemaVersion", out var version) ||
            version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var number) || number < 1 ||
            !root.TryGetProperty("value", out _))
            throw new ArgumentException("Module JSON requires a positive schemaVersion and a value.", nameof(json));
        Json = root.GetRawText();
        SchemaVersion = number;
    }

    private VersionedJson(string json, int schemaVersion)
    {
        Json = json;
        SchemaVersion = schemaVersion;
    }

    public string Json { get; }
    public int SchemaVersion { get; }
    public JsonElement Value
    {
        get
        {
            using var document = JsonDocument.Parse(Json);
            return document.RootElement.GetProperty("value").Clone();
        }
    }

    /// <summary>Deserializes the envelope value directly without cloning the backing JsonDocument.</summary>
    public T? DeserializeValue<T>()
    {
        using var document = JsonDocument.Parse(Json);
        return document.RootElement.GetProperty("value").Deserialize<T>();
    }

    public static VersionedJson From<T>(T value, int schemaVersion = 1)
    {
        if (schemaVersion < 1)
            throw new ArgumentException("Module JSON requires a positive schemaVersion and a value.", nameof(schemaVersion));
        return new(JsonSerializer.Serialize(new { schemaVersion, value }), schemaVersion);
    }
}
