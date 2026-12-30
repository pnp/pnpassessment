#nullable enable
using System.Xml;
using System.Xml.Linq;

namespace PnP.Scanning.Core.PageDependencies;

/// <summary>
/// Reads the export of a classic web part. Both export formats are read: properties named by attribute (.webpart)
/// and properties written as elements (.dwp).
/// </summary>
internal static class WebPartExport
{
    /// <summary>The full type name the export declares, without its assembly, or an empty string when it does not say.</summary>
    internal static string TypeName(string exportXml)
    {
        XDocument? document = Parse(exportXml);
        if (document is null)
            return string.Empty;

        string? named = document.Descendants().FirstOrDefault(element => element.Name.LocalName == "type")
                            ?.Attribute("name")?.Value ??
                        document.Descendants().FirstOrDefault(element => element.Name.LocalName == "TypeName")?.Value;
        return (named ?? string.Empty).Split(',')[0].Trim();
    }

    /// <summary>The short type name: the full type name after its last dot.</summary>
    internal static string ShortTypeName(string typeName)
    {
        string type = typeName.Split(',')[0].Trim();
        return type[(type.LastIndexOf('.') + 1)..];
    }

    /// <summary>
    /// Every property of the export with its value, by name without regard to case. The first value of a name wins.
    /// Text that is not XML has no properties.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> Properties(string exportXml)
    {
        Dictionary<string, string> found = new(StringComparer.OrdinalIgnoreCase);
        XDocument? document = Parse(exportXml);
        if (document is null)
            return found;

        foreach (XElement element in document.Descendants())
        {
            if (element.HasElements)
                continue;

            string name = element.Name.LocalName == "property"
                ? element.Attribute("name")?.Value ?? string.Empty
                : element.Name.LocalName;
            if (name.Length > 0)
                found.TryAdd(name, element.Value);
        }

        return found;
    }

    // Parses without resolving any document type or external entity; text that is not XML gives null.
    private static XDocument? Parse(string exportXml)
    {
        if (string.IsNullOrWhiteSpace(exportXml) || !exportXml.TrimStart().StartsWith('<'))
            return null;

        try
        {
            using StringReader text = new(exportXml);
            using XmlReader reader = XmlReader.Create(
                text,
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }
    }
}
