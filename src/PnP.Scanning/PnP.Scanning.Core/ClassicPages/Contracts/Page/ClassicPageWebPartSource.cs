using System.Text.Json.Serialization;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;

#nullable enable


namespace PnP.Scanning.Core.ClassicPages.Contracts.Page;

/// <summary>
/// Retains an acquired web-part definition, original export, properties, and read outcome.
/// <paramref name="PropertiesState"/> is set only when SharePoint could not read the part's properties; a part read
/// with its properties leaves it null, so its stored shape is the one earlier versions wrote.
/// </summary>
internal sealed record ClassicPageWebPartSource(
    Guid Id,
    string? ControlId,
    string ZoneId,
    int ZoneIndex,
    string? Title,
    bool Hidden,
    bool IsClosed,
    string ExportMode,
    Dictionary<string, SourceField> Properties,
    string? ExportXml,
    SourceReadState ExportState,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    SourceReadState? PropertiesState = null);
