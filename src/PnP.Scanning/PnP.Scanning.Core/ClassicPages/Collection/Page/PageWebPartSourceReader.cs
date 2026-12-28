using PnP.Scanning.Core.ClassicPages.Collection.List;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
#nullable enable
using Microsoft.SharePoint.Client;
using Microsoft.SharePoint.Client.WebParts;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;


namespace PnP.Scanning.Core.ClassicPages.Collection.Page;

/// <summary>
/// Captures CSOM web-part definitions, properties, and original export XML for offline analysis.
/// </summary>
internal static class PageWebPartSourceReader
{
    /// <summary>
    /// Captures page-specific CSOM web parts, original export XML, properties, and explicit read outcomes.
    /// SharePoint refuses the read of every web part with its properties when it cannot read the properties of one of
    /// them (the list view web part of a list that is not there). That read is tried in an exception handling scope
    /// whose catch reads the parts without their properties; when the scope caught, each part is read again on its
    /// own, so a part SharePoint cannot read is kept without its properties and the page keeps its other parts and its
    /// property bag. Each export is sent in a scope of its own, so one export that fails does not fail the page.
    /// </summary>
    internal static async Task<(Dictionary<string, SourceField> Properties, ClassicPageWebPartSource[] Parts)>
        ReadAsync(
            ClientContext context,
            string pageUrl,
            string pageType,
            Dictionary<string, SourceField> fields,
            CancellationToken token,
            bool includeTitleBar = false,
            Guid? expectedFileUniqueId = null)
    {
        token.ThrowIfCancellationRequested();
        Dictionary<string, SourceField>? properties = new Dictionary<string, SourceField>();
        List<(string? ControlId, WebPartDefinition Definition)>? definitions =
            new List<(string? ControlId, WebPartDefinition Definition)>();
        List<WikiWebPartPlaceholder>? placeholders = pageType == ClassicPageRules.WikiPage
            ? WikiContentParser.Parse(fields.GetValueOrDefault("WikiField")?.Text).Placeholders
            : null;
        if (placeholders?.Count == 0) return (properties, []);
        bool verifyFileId = expectedFileUniqueId is Guid expectedId && expectedId != Guid.Empty;
        Microsoft.SharePoint.Client.File? file = verifyFileId
            ? context.Web.GetFileById(expectedFileUniqueId!.Value)
            : CsomFileLocator.GetFile(context.Web, pageUrl);
        if (verifyFileId) context.Load(file, f => f.UniqueId);
        LimitedWebPartManager? manager = file.GetLimitedWebPartManager(PersonalizationScope.Shared);
        // Set when SharePoint refused the read of the parts with their properties and the catch read them without.
        bool partsWithoutProperties = false;
        if (pageType == ClassicPageRules.WikiPage)
        {
            context.Load(manager);
            foreach (WikiWebPartPlaceholder? placeholder in placeholders!)
            {
                ExceptionHandlingScope? scope = new ExceptionHandlingScope(context);
                using (scope.StartScope())
                {
                    using (scope.StartTry())
                    {
                        WebPartDefinition? part = manager.WebParts.GetByControlId(placeholder.ControlId);
                        context.Load(
                            part,
                            x => x.Id,
                            x => x.WebPart.ExportMode,
                            x => x.WebPart.Title,
                            x => x.WebPart.ZoneIndex,
                            x => x.WebPart.IsClosed,
                            x => x.WebPart.Hidden,
                            x => x.WebPart.Properties);
                        definitions.Add((placeholder.ControlId, part));
                    }

                    using (scope.StartCatch())
                    {
                    }
                }
            }

            await context.ExecuteQueryAsync();
            if (verifyFileId)
                ValidateObservedFileIdentity(
                    expectedFileUniqueId,
                    file.ServerObjectIsNull != true,
                    file.ServerObjectIsNull == true ? Guid.Empty : file.UniqueId);
        }
        else
        {
            if (pageType == ClassicPageRules.WebPartPage) context.Load(file.Properties);
            if (pageType == ClassicPageRules.PublishingPage) context.Load(file.ListItemAllFields);
            context.Load(manager);
            ExceptionHandlingScope partsScope = new ExceptionHandlingScope(context);
            IEnumerable<WebPartDefinition>? whole = null;
            IEnumerable<WebPartDefinition>? bare = null;
            using (partsScope.StartScope())
            {
                using (partsScope.StartTry())
                {
                    whole = context.LoadQuery(
                        manager.WebParts.IncludeWithDefaultProperties(
                            x => x.Id,
                            x => x.ZoneId,
                            x => x.WebPart.ExportMode,
                            x => x.WebPart.Title,
                            x => x.WebPart.ZoneIndex,
                            x => x.WebPart.IsClosed,
                            x => x.WebPart.Hidden,
                            x => x.WebPart.Properties));
                }

                using (partsScope.StartCatch())
                {
                    bare = context.LoadQuery(
                        manager.WebParts.IncludeWithDefaultProperties(
                            x => x.Id,
                            x => x.ZoneId,
                            x => x.WebPart.ExportMode,
                            x => x.WebPart.Title,
                            x => x.WebPart.ZoneIndex,
                            x => x.WebPart.IsClosed,
                            x => x.WebPart.Hidden));
                }
            }

            await context.ExecuteQueryAsync();
            if (verifyFileId)
                ValidateObservedFileIdentity(
                    expectedFileUniqueId,
                    file.ServerObjectIsNull != true,
                    file.ServerObjectIsNull == true ? Guid.Empty : file.UniqueId);
            partsWithoutProperties = partsScope.HasException;
            IEnumerable<WebPartDefinition> parts =
                (partsWithoutProperties ? bare : whole) ?? Enumerable.Empty<WebPartDefinition>();
            definitions.AddRange(parts.Select(x => ((string?)null, x)));
            if (pageType == ClassicPageRules.WebPartPage)
                properties = ListItemContentReader.Fields(file.Properties.FieldValues);
            if (pageType == ClassicPageRules.PublishingPage &&
                file.ListItemAllFields.FieldValues.TryGetValue("PublishingPageLayout", out object? layout))
            {
                // Retain the original URL field, including its friendly description.
                fields["PublishingPageLayout"] =
                    ListItemContentReader.Fields(new Dictionary<string, object> { ["PublishingPageLayout"] = layout })[
                        "PublishingPageLayout"];
            }
        }

        token.ThrowIfCancellationRequested();
        Dictionary<Guid, (ExceptionHandlingScope Scope, WebPartDefinition Part)> reads =
            new Dictionary<Guid, (ExceptionHandlingScope Scope, WebPartDefinition Part)>();
        Dictionary<Guid, (ExceptionHandlingScope Scope, ClientResult<string> Xml)> exports =
            new Dictionary<Guid, (ExceptionHandlingScope Scope, ClientResult<string> Xml)>();
        foreach ((string? _, WebPartDefinition? part) in
                 definitions.Where(x => x.Definition.ServerObjectIsNull == false))
        {
            if (partsWithoutProperties)
            {
                // Each part on its own, by its id: a part SharePoint cannot read fails its own scope only.
                ExceptionHandlingScope readScope = new ExceptionHandlingScope(context);
                WebPartDefinition? byId = null;
                using (readScope.StartScope())
                {
                    using (readScope.StartTry())
                    {
                        byId = manager.WebParts.GetById(part.Id);
                        context.Load(byId, x => x.WebPart.Properties);
                    }

                    using (readScope.StartCatch())
                    {
                    }
                }

                reads[part.Id] = (readScope, byId!);
            }

            if (part.WebPart.ExportMode == WebPartExportMode.All && !(pageType == ClassicPageRules.WebPartPage &&
                                                                      !includeTitleBar &&
                                                                      part.ZoneId.Equals(
                                                                          "TitleBar",
                                                                          StringComparison.OrdinalIgnoreCase)))
            {
                ExceptionHandlingScope exportScope = new ExceptionHandlingScope(context);
                ClientResult<string>? xml = null;
                using (exportScope.StartScope())
                {
                    using (exportScope.StartTry())
                    {
                        xml = manager.ExportWebPart(part.Id);
                    }

                    using (exportScope.StartCatch())
                    {
                    }
                }

                exports[part.Id] = (exportScope, xml!);
            }
        }

        if (reads.Count > 0 || exports.Count > 0) await context.ExecuteQueryAsync();
        token.ThrowIfCancellationRequested();
        ClassicPageWebPartSource[]? output = definitions.Where(x => x.Definition.ServerObjectIsNull == false)
            .Select(x =>
            {
                Dictionary<string, SourceField> partProperties = new Dictionary<string, SourceField>();
                SourceReadState? propertiesState = null;
                if (!partsWithoutProperties)
                {
                    partProperties = ListItemContentReader.Fields(x.Definition.WebPart.Properties.FieldValues);
                }
                else if (reads.TryGetValue(x.Definition.Id, out (ExceptionHandlingScope Scope, WebPartDefinition Part) read))
                {
                    if (read.Scope.HasException)
                        propertiesState = ScopeFailure(read.Scope);
                    else
                        partProperties = ListItemContentReader.Fields(read.Part.WebPart.Properties.FieldValues);
                }

                string? xml = null;
                SourceReadState exportState = SourceReadState.NotAttempted;
                if (exports.TryGetValue(x.Definition.Id, out (ExceptionHandlingScope Scope, ClientResult<string> Xml) export))
                {
                    if (export.Scope.HasException)
                    {
                        exportState = ScopeFailure(export.Scope);
                    }
                    else
                    {
                        xml = export.Xml.Value;
                        exportState = SourceReadState.Complete;
                    }
                }

                return new ClassicPageWebPartSource(
                    x.Definition.Id,
                    x.ControlId,
                    x.ControlId == null ? x.Definition.ZoneId : "",
                    x.Definition.WebPart.ZoneIndex,
                    x.Definition.WebPart.Title,
                    x.Definition.WebPart.Hidden,
                    x.Definition.WebPart.IsClosed,
                    x.Definition.WebPart.ExportMode.ToString(),
                    partProperties,
                    xml,
                    exportState,
                    propertiesState);
            })
            .ToArray();
        if (partsWithoutProperties)
        {
            // One line for this fallback: what was tried and how it ended.
            ClassicPageWebPartSource[] unread = output.Where(part => part.PropertiesState != null).ToArray();
            Serilog.Log.Information(
                "[WebParts] page {Page}: SharePoint refused the read of its web parts with their properties, so each " +
                "of its {Parts} web part(s) was read on its own: {Unread} without its properties ({Titles}), the " +
                "page is assessed with the others",
                pageUrl,
                output.Length,
                unread.Length,
                unread.Length == 0 ? "none" : string.Join(", ", unread.Select(part => "'" + part.Title + "'")));
        }

        return (properties, output);
    }

    /// <summary>
    /// Verifies that the CSOM file loaded for web-part acquisition matches the originally discovered File.UniqueId so
    /// a replacement file at the same URL can never donate its web parts or property bag to the original page.
    /// </summary>
    internal static void ValidateObservedFileIdentity(
        Guid? expectedFileUniqueId,
        bool fileExists,
        Guid observedFileUniqueId)
    {
        if (expectedFileUniqueId is not Guid expected || expected == Guid.Empty) return;
        if (!fileExists)
            throw new InvalidDataException(
                $"changed_during_scan: File {expected:D} no longer exists during web-part acquisition.");
        if (observedFileUniqueId != expected)
            throw new InvalidDataException(
                $"changed_during_scan: File UniqueId changed between discovery ({expected:D}) and web-part read ({observedFileUniqueId:D}).");
    }

    /// <summary>What SharePoint said when a scope caught: the type of its exception, short, and its message.</summary>
    private static SourceReadState ScopeFailure(ExceptionHandlingScope scope)
    {
        string? type = scope.ServerErrorTypeName;
        if (!string.IsNullOrEmpty(type) && type.Contains('.')) type = type[(type.LastIndexOf('.') + 1)..];
        return new SourceReadState(
            "Failed",
            string.IsNullOrEmpty(type) ? scope.ErrorMessage : type + ": " + scope.ErrorMessage);
    }
}
