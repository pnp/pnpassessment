using PnP.Scanning.Core.ClassicPages.Contracts.Shared;

#nullable enable


namespace PnP.Scanning.Core.ClassicPages.Contracts.Page;

/// <summary>
/// Says how the web parts of a page were read when SharePoint read some of them and not others. A web part whose
/// properties SharePoint cannot read (the list view web part of a list that is not there) is kept with what the page
/// says of it, and the read of the page's web parts is <see cref="Partial"/>, not Failed: its other web parts were read
/// whole. SharePoint cannot read that part on any run, so the page is no read incomplete; it says the part instead.
/// </summary>
internal static class ClassicWebPartReadStates
{
    /// <summary>The web parts of the page were read, and the properties of at least one of them were not.</summary>
    internal const string Partial = "Partial";

    /// <summary>The code of a page with a web part whose properties SharePoint could not read.</summary>
    internal const string PropertiesUnreadableCode = "web_part_properties_unreadable";

    /// <summary>The assessment stage that names such a web part.</summary>
    internal const string PropertiesStage = "WebPartProperties";

    /// <summary>The code of a page where at least one web part's export XML could not be parsed while sibling parts were kept.</summary>
    internal const string ExportXmlUnreadableCode = "web_part_export_xml_unreadable";

    /// <summary>The assessment stage for a partial web-part export XML parse failure that preserves known part count.</summary>
    internal const string ExportXmlStage = "WebPartExportXml";

    /// <summary>Whether the web parts of a page were read, whole or in part.</summary>
    internal static bool Read(SourceReadState state) => state.Succeeded || IsPartial(state);

    /// <summary>Whether the web parts of a page were read in part.</summary>
    internal static bool IsPartial(SourceReadState state) => state.Status == Partial;

    /// <summary>
    /// The read state of a page's web parts: Complete when each part was read with its properties, else Partial, naming
    /// each part whose properties SharePoint did not read and what SharePoint said.
    /// </summary>
    internal static SourceReadState Of(IReadOnlyCollection<ClassicPageWebPartSource> parts)
    {
        string[] unread = parts.Where(part => part.PropertiesState is { Succeeded: false })
            .Select(part => "'" + (string.IsNullOrWhiteSpace(part.Title) ? part.Id.ToString("D") : part.Title) + "' (" +
                            (part.PropertiesState!.Error ?? part.PropertiesState.Status) + ")")
            .ToArray();
        return unread.Length == 0
            ? SourceReadState.Complete
            : new SourceReadState(
                Partial,
                "SharePoint could not read the properties of " + unread.Length + " of the " + parts.Count +
                " web part(s) of this page: " + string.Join("; ", unread) +
                ". The page and its other web parts were assessed; a web part without its properties has the type " +
                "Unknown and is not mapped.");
    }
}
