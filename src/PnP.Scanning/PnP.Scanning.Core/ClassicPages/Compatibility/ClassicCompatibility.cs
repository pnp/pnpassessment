using PnP.Scanning.Core.ClassicPages.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
#nullable enable
using PnP.Scanning.Core.Storage;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.ClassicPages.Analysis.Audit;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using System.Text.Json.Nodes;
using PnP.Scanning.Core.Scanners;

namespace PnP.Scanning.Core.ClassicPages.Compatibility;

// This adapter retains the existing database/report contract. It does not define a new CSV shape.
/// <summary>
/// Binds deterministic analysis output to the existing Classic storage and report contracts.
/// </summary>
internal sealed record ClassicCompatibilityPayload(
    ClassicPageRow[] Pages,
    ClassicPageWebPart[] Parts,
    ClassicPageDiscovery[] Discovery,
    SPFile[] Files,
    WebFacts[] Webs,
    ClassicCollectionScope Scope,
    ClassicComponentSource[] Components,
    ClassicAuditPageStats[] Audit);

/// <summary>Scope-level compatibility publication row holding collection scope, site-level discovery, coverage, and audit chunk IDs.</summary>
internal sealed record ClassicCompatibilityScopePayload(
    ClassicCollectionScope Scope,
    ClassicPageDiscovery[] ScopeDiscovery,
    Guid[]? AuditChunkObservationIds = null);

/// <summary>Single-Web compatibility publication row so analysis finalization, materialization, and export stay O(1 Web) in RAM.</summary>
internal sealed record ClassicCompatibilityWebPayload(
    WebFacts Web,
    ClassicPageRow[] Pages,
    ClassicPageWebPart[] Parts,
    ClassicPageDiscovery[] Discovery,
    SPFile[] Files,
    ClassicComponentSource? Components);

/// <summary>
/// Builds the narrow existing-report projection from fixed source and committed results.
/// </summary>
internal static class ClassicCompatibility
{
    internal const string ScopeKind = "ClassicCompatibilityScope";
    internal const string WebKind = "ClassicCompatibilityWeb";
    internal const string DiscoveryKind = "ClassicCompatibilityDiscovery";
    internal const string AuditKind = "ClassicCompatibilityAudit";

    internal static readonly Scanners.WebPartMapping.WebPartMappingManager MappingManager = new();

    /// <summary>Direct property copy to legacy web-part row without JSON round-trip overhead.</summary>
    internal static ClassicPageWebPart ToLegacyWebPart(ClassicPageWebPartRow row) =>
        new()
        {
            ScanId = row.ScanId,
            SiteUrl = row.SiteUrl,
            WebUrl = row.WebUrl,
            PageUrl = row.PageUrl,
            WebPartIndex = row.WebPartIndex,
            WebPartType = row.WebPartType,
            WebPartTypeShort = row.WebPartTypeShort,
            WebPartTitle = row.WebPartTitle,
            WebPartProperties = row.WebPartProperties,
            ZoneId = row.ZoneId,
            Row = row.Row,
            Column = row.Column,
            Order = row.Order,
            Hidden = row.Hidden,
            IsClosed = row.IsClosed,
            IsMappable = row.IsMappable,
        };

    /// <summary>Direct property copy to SPFile row without JSON round-trip overhead.</summary>
    internal static SPFile ToSPFile(PhysicalFileFacts file) =>
        new()
        {
            SiteCollectionId = file.SiteCollectionId,
            FileUniqueId = file.FileUniqueId,
            ScanId = file.ScanId,
            WebId = file.WebId,
            ListId = file.ListId,
            FolderUniqueId = file.FolderUniqueId,
            ListItemId = file.ListItemId,
            Length = file.Length,
            SiteUrl = file.SiteUrl,
            WebUrl = file.WebUrl,
            ServerRelativeUrl = file.ServerRelativeUrl,
            FileName = file.FileName,
            ContentTypeId = file.ContentTypeId,
            CustomizedPageStatus = file.CustomizedPageStatus,
            SetupPath = file.SetupPath,
            FileReadState = file.FileReadState ?? ClassicAspxReadStates.NotAttempted,
            FileErrorCodes = file.FileErrorCodes,
            FileErrorDetail = file.FileErrorDetail,
            ProvenanceJson = file.ProvenanceJson,
            CoverageState = file.CoverageState ?? ClassicAspxCoverageStates.Unknown,
            FirstObservedAtUtc = file.FirstObservedAtUtc,
            ObservedAtUtc = file.ObservedAtUtc,
            ClientSideApplicationId = file.ClientSideApplicationId,
            HtmlFileType = file.HtmlFileType,
            FileType = file.FileType,
            BSN = file.BSN,
            WikiFieldHasValue = file.WikiFieldHasValue,
            ItemMetadataReadState = file.ItemMetadataReadState ?? ClassicAspxReadStates.NotAttempted,
            ItemMetadataFieldStatesJson = file.ItemMetadataFieldStatesJson,
            NoExecuteRaw = file.NoExecuteRaw,
            NoExecuteSource = file.NoExecuteSource,
            NoExecuteReadState = file.NoExecuteReadState ?? ClassicAspxReadStates.NotAttempted,
            AspxEvidenceJson = file.AspxEvidenceJson,
        };

    /// <summary>Creates one detached per-Web report row without exposing Storage types to analysis modules.</summary>
    internal static AnalysisReportRow CreateWebReportRow(
        string webKey,
        int ordinal,
        WebFacts web,
        ClassicPageRow[] pages,
        ClassicPageWebPartRow[] parts,
        DiscoveryEvidence[] discovery,
        PhysicalFileFacts[] files,
        ClassicComponentSource? components)
    {
        ClassicCompatibilityWebPayload payload = new(
            web,
            pages,
            parts.Select(ToLegacyWebPart).ToArray(),
            discovery.Select(DiscoveryEvidenceMapper.ToLegacy).ToArray(),
            files.Select(ToSPFile).ToArray(),
            components);
        return new(WebKind, webKey, ordinal, VersionedJson.From(payload));
    }

    /// <summary>Creates the scope-and-coverage report row without exposing Storage types to analysis modules.</summary>
    internal static AnalysisReportRow CreateScopeReportRow(
        ClassicCollectionScope scope,
        DiscoveryEvidence[] scopeDiscovery,
        IReadOnlyList<Guid>? auditChunkObservationIds = null)
    {
        ClassicCompatibilityScopePayload payload = new(
            scope,
            scopeDiscovery.Select(DiscoveryEvidenceMapper.ToLegacy).ToArray(),
            auditChunkObservationIds?.ToArray());
        return new(ScopeKind, "assessment", 0, VersionedJson.From(payload));
    }

    /// <summary>Creates one chunked non-Page discovery report row so large Webs with tens of thousands of Scope/Pagination rows never build giant JSON blobs.</summary>
    internal static AnalysisReportRow CreateDiscoveryChunkReportRow(
        string webKey,
        int chunkOrdinal,
        int globalOrdinal,
        DiscoveryEvidence[] discovery) =>
        new(
            DiscoveryKind,
            $"{webKey}|{chunkOrdinal:D6}",
            globalOrdinal,
            VersionedJson.From(discovery.Select(DiscoveryEvidenceMapper.ToLegacy).ToArray()));

    /// <summary>Creates one chunked audit-stats report row.</summary>
    internal static AnalysisReportRow CreateAuditReportRow(int ordinal, ClassicAuditPageStats[] stats) =>
        new(AuditKind, $"audit:{ordinal:D8}", ordinal, VersionedJson.From(stats));

    /// <summary>
    /// Adapts optional backing-list metadata to the historical storage shape only; the required legacy sentinel never becomes native Page identity.
    /// </summary>
    internal static ClassicPage ToLegacyPage(ClassicPageRow page)
    {
        JsonObject values = JsonSerializer.SerializeToNode(page)?.AsObject() ??
                            throw new SnapshotIntegrityException(
                                "Page compatibility serialization returned no object.");
        values[nameof(ClassicPage.ListId)] = JsonSerializer.SerializeToNode(page.ListId ?? Guid.Empty);
        return values.Deserialize<ClassicPage>() ??
               throw new SnapshotIntegrityException("Page compatibility serialization failed.");
    }

    /// <summary>
    /// Builds the legacy URL-keyed rows; canonical native objects remain in immutable analysis publication.
    /// </summary>
    internal static ClassicPage[] LegacyPages(ClassicPageRow[] pages) => LegacyPages(pages, out _);

    /// <summary>
    /// Builds the legacy URL-keyed rows and names every Page they cannot carry: a Page without an address, and every
    /// Page but one of those sharing a legacy URL key. Such a Page is left out and reported with its reason, so it
    /// no longer stops the assessment; canonical native objects remain in immutable analysis publication.
    /// </summary>
    internal static ClassicPage[] LegacyPages(ClassicPageRow[] pages, out ClassicPageOmission[] omitted)
    {
        (ClassicPageRow Page, PageIdentity Identity)[] classic = pages
            .Where(page => page.PageType != ClassicPageRules.ModernPage)
            .Select(page => (page,
                page.Identity?.Validated() ??
                throw new SnapshotIntegrityException("Compatibility output requires native Page identity.")))
            .ToArray();
        Dictionary<(string Site, string Web, string Url), PageIdentity> owners = AddressOwners(
            classic.Select(row => (row.Identity, row.Page.SiteUrl, row.Page.WebUrl, row.Page.PageUrl)));
        List<ClassicPage> legacy = [];
        List<ClassicPageOmission> left = [];
        foreach ((ClassicPageRow page, PageIdentity identity) in classic)
        {
            if (string.IsNullOrWhiteSpace(page.PageUrl))
            {
                left.Add(ClassicPageOmission.Of(page, identity, ClassicPageOmission.NoAddress));
                continue;
            }

            PageIdentity owner = owners[AddressKey(page.SiteUrl, page.WebUrl, page.PageUrl)];
            if (owner != identity)
            {
                left.Add(ClassicPageOmission.Of(page, identity, ClassicPageOmission.SharedAddress, owner));
                continue;
            }

            legacy.Add(ToLegacyPage(page));
        }

        omitted = left.ToArray();
        return legacy.ToArray();
    }

    /// <summary>Builds the historical report key: site and web without case, path without case, query and fragment unchanged.</summary>
    internal static (string Site, string Web, string Url) AddressKey(string siteUrl, string webUrl, string pageUrl) =>
        (siteUrl.ToUpperInvariant(), webUrl.ToUpperInvariant(), ClassicPageAuditAnalysis.LocatorKey(pageUrl));

    /// <summary>
    /// Names the one native identity that keeps the report row for each legacy URL key: the lowest content key, so the
    /// choice is the same for every reader of the same publication and independent of the order the Pages arrive in.
    /// </summary>
    internal static Dictionary<(string Site, string Web, string Url), PageIdentity> AddressOwners(
        IEnumerable<(PageIdentity Identity, string SiteUrl, string WebUrl, string? PageUrl)> pages)
    {
        Dictionary<(string Site, string Web, string Url), PageIdentity> owners = [];
        foreach ((PageIdentity identity, string siteUrl, string webUrl, string? pageUrl) in pages)
        {
            if (string.IsNullOrWhiteSpace(pageUrl)) continue;
            (string Site, string Web, string Url) key = AddressKey(siteUrl, webUrl, pageUrl);
            if (!owners.TryGetValue(key, out PageIdentity? owner) ||
                string.CompareOrdinal(identity.Key, owner.Key) < 0)
                owners[key] = identity;
        }

        return owners;
    }

    /// <summary>
    /// Builds existing Web totals while retaining captured non-page component results.
    /// </summary>
    internal static ClassicWebSummary BuildWeb(
        Guid assessment,
        WebFacts source,
        ClassicPage[] pages,
        ClassicPageDiscovery[] discovery,
        ClassicWebSummary? other)
    {
        ClassicWebSummary? row = other ?? new ClassicWebSummary();
        row.ScanId = assessment;
        row.SiteUrl = source.SiteUrl;
        row.WebUrl = source.WebUrl;
        row.Template = source.WebTemplate;
        row.LastItemUserModifiedDate = source.LastItemUserModifiedDate;
        ClassicPage[]? selected = pages.Where(x => x.SiteUrl == source.SiteUrl && x.WebUrl == source.WebUrl).ToArray();
        row.ClassicPages = selected.Length;
        row.ClassicWikiPages = selected.Count(x => x.PageType == ClassicPageRules.WikiPage);
        row.ClassicASPXPages = selected.Count(x => x.PageType == ClassicPageRules.ASPXPage);
        row.ClassicBlogPages =
            selected.Count(x => x.PageType is ClassicPageRules.BlogPage or ClassicPageRules.DelveBlogPage);
        row.ClassicWebPartPages = selected.Count(x => x.PageType == ClassicPageRules.WebPartPage);
        row.ClassicPublishingPages = selected.Count(x => x.PageType == ClassicPageRules.PublishingPage);
        row.ModernPages = discovery.Count(x => x.SiteUrl == source.SiteUrl && x.WebUrl == source.WebUrl &&
                                               x.RowType == "Page" && x.PageType == ClassicPageRules.ModernPage);
        SiteType type = ClassicScanner.GetSiteType(source.WebTemplate);
        row.IsClassicPublishingSite = type == SiteType.Publishing;
        row.IsModernSite = type == SiteType.Modern;
        row.IsModernCommunicationSite = type == SiteType.Communication;
        row.RemediationCode = type == SiteType.Publishing
            ? "CS2"
            : type == SiteType.Blog
                ? "CS1"
                : null;
        row.AggregatedRemediationCodes = string.Join(
            ',',
            selected.Select(x => x.RemediationCode)
                .Append(row.RemediationCode)
                .Concat((row.AggregatedRemediationCodes ?? "").Split(','))
                .Where(x => !string.IsNullOrEmpty(x))
                .Distinct()
                .OrderBy(x => x, StringComparer.Ordinal));
        return row;
    }

    /// <summary>
    /// Aggregates existing Web summaries into the established per-site counts and weighted readiness totals.
    /// </summary>
    internal static ClassicSiteSummary BuildSite(
        Guid assessment,
        string siteUrl,
        IReadOnlyCollection<ClassicWebSummary> webs)
    {
        ClassicWebSummary? root = webs.FirstOrDefault(x => x.WebUrl == "/");
        ClassicWebSummary[] sub = webs.Where(x => x.WebUrl != "/").ToArray();
        int weighted = webs.Sum(x => x.PagesWithWebParts);
        return new()
        {
            ScanId = assessment,
            SiteUrl = siteUrl,
            RootWebTemplate = root?.Template,
            SubWebTemplates = string.Join(',', sub.Select(x => x.Template).Distinct()),
            SubWebCount = sub.Length,
            SubWebDepth = sub.Length == 0 ? 0 : sub.Max(x => x.WebUrl.Count(c => c == '/')),
            LastItemUserModifiedDate = webs.Max(x => x.LastItemUserModifiedDate),
            ClassicLists = webs.Sum(x => x.ClassicLists),
            ModernLists = webs.Sum(x => x.ModernLists),
            ClassicPages = webs.Sum(x => x.ClassicPages),
            ModernPages = webs.Sum(x => x.ModernPages),
            ClassicWikiPages = webs.Sum(x => x.ClassicWikiPages),
            ClassicASPXPages = webs.Sum(x => x.ClassicASPXPages),
            ClassicBlogPages = webs.Sum(x => x.ClassicBlogPages),
            ClassicWebPartPages = webs.Sum(x => x.ClassicWebPartPages),
            ClassicPublishingPages = webs.Sum(x => x.ClassicPublishingPages),
            PagesWithWebParts = weighted,
            MappableWebPartPages = webs.Sum(x => x.MappableWebPartPages),
            UnmappedWebPartPages = webs.Sum(x => x.UnmappedWebPartPages),
            UncustomizedHomePages = webs.Sum(x => x.UncustomizedHomePages),
            AvgMappingPercentage =
                weighted == 0 ? 0 : webs.Sum(x => x.AvgMappingPercentage * x.PagesWithWebParts) / weighted,
            ClassicWorkflows = webs.Sum(x => x.ClassicWorkflows),
            ClassicInfoPathForms = webs.Sum(x => x.ClassicInfoPathForms),
            ClassicExtensibilities = webs.Sum(x => x.ClassicExtensibilities),
            SharePointAddIns = webs.Sum(x => x.SharePointAddIns),
            AzureACSPrincipals = webs.Sum(x => x.AzureACSPrincipals),
            AggregatedRemediationCodes = string.Join(
                ',',
                webs.SelectMany(x => (x.AggregatedRemediationCodes ?? "").Split(','))
                    .Where(x => !string.IsNullOrEmpty(x))
                    .Distinct()
                    .OrderBy(x => x, StringComparer.Ordinal)),
        };
    }
}