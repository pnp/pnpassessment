#nullable enable
using System.Text;
using System.Text.Json;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.ClassicPages.Analysis.Audit;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Storage.Pipeline;

namespace PnP.Scanning.Core.ClassicPages.Compatibility;

/// <summary>
/// Keeps unfiltered physical ASPX inventory separate from the user's exact native Page export predicate.
/// </summary>
internal static class ClassicReportCsvProjection
{
    internal const string AspxCsv = "aspx.csv";
    internal const string PagesCsv = "classicpages.csv";
    internal const string SummaryJson = "classicpagessummary.json";
    internal const string UsageCsv = "classicpageauditusage.csv";
    internal const string OmittedCsv = "classicpagesomitted.csv";

    /// <summary>
    /// Writes all physical ASPX SQL facts and then exports Pages from the latest verified native publication.
    /// Historical assessments without a pipeline retain their existing labelled legacy CSV, never a fabricated native result.
    /// </summary>
    internal static async Task ExportAsync(
        ScanContext context,
        Guid assessmentId,
        string directory,
        CsvConfiguration configuration,
        CancellationToken token = default)
    {
        // Validate the native publication (if any) BEFORE opening or overwriting any output CSV files.
        await using ClassicReportStream? stream = await PipelineStore.OpenClassicReportStreamAsync(context, assessmentId, token);
        await ExportWithOpenedStreamAsync(context, assessmentId, stream, directory, configuration, token);
    }

    internal static async Task ExportWithOpenedStreamAsync(
        ScanContext context,
        Guid assessmentId,
        ClassicReportStream? stream,
        string directory,
        CsvConfiguration configuration,
        CancellationToken token = default)
    {
        await ExportAspxAsync(context, assessmentId, directory, configuration, token);
        if (stream == null)
        {
            long count = 0;
            await using StreamWriter legacyWriter = new(
                Path.Combine(directory, PagesCsv),
                false,
                new UTF8Encoding(false));
            using CsvWriter legacyCsv = new(legacyWriter, configuration);
            legacyCsv.WriteHeader<ClassicPage>();
            await legacyCsv.NextRecordAsync();
            await foreach (ClassicPage page in context.ClassicPages.AsNoTracking()
                               .Where(page => page.ScanId == assessmentId)
                               .OrderBy(page => page.SiteUrl)
                               .ThenBy(page => page.WebUrl)
                               .ThenBy(page => page.PageUrl)
                               .AsAsyncEnumerable()
                               .WithCancellation(token))
            {
                legacyCsv.WriteRecord(page);
                await legacyCsv.NextRecordAsync();
                count++;
            }

            await WriteSummaryAsync(
                directory,
                new PageExportSummary(
                    "classic-pages-csv/v1",
                    assessmentId,
                    "LegacyContract;NativeSourceUnavailable",
                    null,
                    null,
                    count,
                    0,
                    0,
                    0,
                    0,
                    0,
                    count,
                    0,
                    0,
                    null,
                    null),
                token);
            return;
        }

        await ExportStreamedAsync(context, stream, directory, configuration, token);
    }

    /// <summary>
    /// Streams native report CSVs and rollups one Web at a time so export memory stays O(1 Web) even on huge tenants.
    /// </summary>
    private static async Task ExportStreamedAsync(
        ScanContext context,
        ClassicReportStream stream,
        string directory,
        CsvConfiguration configuration,
        CancellationToken token)
    {
        Guid assessment = stream.AssessmentId;
        string? usageStatus = stream.Scope.Options.SkipUsageInformation
            ? null
            : UsageStatus(stream.Scope.Options.SkipUsageInformation, stream.AuditChunks);
        string? skipReason = usageStatus == null ? null : UsageSkipReason(stream.AuditChunks, usageStatus);
        string effectiveUsageStatus = usageStatus ?? "skipped";

        using EphemeralWebPartCounter webPartCounter = new();

        await using StreamWriter pagesWriter = new(Path.Combine(directory, PagesCsv), false, new UTF8Encoding(false));
        using CsvWriter pagesCsv = new(pagesWriter, configuration);
        pagesCsv.WriteHeader<ClassicPageCsvRow>();
        await pagesCsv.NextRecordAsync();

        await using StreamWriter omittedWriter = new(Path.Combine(directory, OmittedCsv), false, new UTF8Encoding(false));
        using CsvWriter omittedCsv = new(omittedWriter, configuration);
        omittedCsv.WriteHeader<ClassicPageOmission>();
        await omittedCsv.NextRecordAsync();

        await using StreamWriter partsWriter = new(
            Path.Combine(directory, "classicpagewebparts.csv"),
            false,
            new UTF8Encoding(false));
        using CsvWriter partsCsv = new(partsWriter, configuration);
        partsCsv.WriteHeader<ClassicPageWebPart>();
        await partsCsv.NextRecordAsync();

        await using StreamWriter websWriter = new(
            Path.Combine(directory, "classicwebsummaries.csv"),
            false,
            new UTF8Encoding(false));
        using CsvWriter websCsv = new(websWriter, configuration);
        websCsv.WriteHeader<ClassicWebSummary>();
        await websCsv.NextRecordAsync();

        await using StreamWriter sitesWriter = new(
            Path.Combine(directory, "classicsitesummaries.csv"),
            false,
            new UTF8Encoding(false));
        using CsvWriter sitesCsv = new(sitesWriter, configuration);
        sitesCsv.WriteHeader<ClassicSiteSummary>();
        await sitesCsv.NextRecordAsync();

        await using StreamWriter publishingWriter = new(
            Path.Combine(directory, "classicpublishingsitesummaries.csv"),
            false,
            new UTF8Encoding(false));
        using CsvWriter publishingCsv = new(publishingWriter, configuration);
        publishingCsv.WriteHeader<ClassicPublishingSiteSummary>();
        await publishingCsv.NextRecordAsync();

        StreamWriter? usageWriter = null;
        CsvWriter? usageCsv = null;
        if (!stream.Scope.Options.SkipUsageInformation)
        {
            usageWriter = new StreamWriter(Path.Combine(directory, UsageCsv), false, new UTF8Encoding(false));
            usageCsv = new CsvWriter(usageWriter, configuration);
            usageCsv.WriteHeader<UsageCsvRow>();
            await usageCsv.NextRecordAsync();
        }

        long exportedPageCount = 0;
        long aspxPageCount = 0;
        long postsPageCount = 0;
        long noExecuteTrueCount = 0;
        long noExecuteFalseCount = 0;
        long noExecuteUnknownCount = 0;
        long physicalAspxCount = 0;
        long omittedPageCount = 0;

        string? currentSiteUrl = null;
        ClassicCompatibility.SiteSummaryAccumulator siteAccumulator = new();
        int sitePublishingPages = 0;
        SortedSet<string> sitePublishingLayouts = new(StringComparer.Ordinal);
        DateTime? siteLastPublishingUpdate = null;

        // Ordered merge cursor over ClassicPublishingSiteSummaries avoids holding an O(sites) emitted set in RAM.
        await using IAsyncEnumerator<ClassicPublishingSiteSummary> extraPubCursor = context.ClassicPublishingSiteSummaries
            .AsNoTracking()
            .Where(site => site.ScanId == assessment)
            .OrderBy(site => site.SiteUrl)
            .AsAsyncEnumerable()
            .GetAsyncEnumerator(token);
        bool hasExtraPub = await extraPubCursor.MoveNextAsync();

        async Task EmitExtraPublishingBeforeAsync(string? upToSiteUrlExclusive)
        {
            while (hasExtraPub &&
                   (upToSiteUrlExclusive == null ||
                    AnalysisReportDigest.Utf8Ordinal.Compare(extraPubCursor.Current.SiteUrl, upToSiteUrlExclusive) < 0))
            {
                ClassicPublishingSiteSummary extraPub = extraPubCursor.Current;
                extraPub.NumberOfPages = 0;
                extraPub.NumberOfWebs = 0;
                extraPub.UsedPageLayouts = string.Empty;
                extraPub.LastPageUpdateDate = null;
                publishingCsv.WriteRecord(extraPub);
                await publishingCsv.NextRecordAsync();
                hasExtraPub = await extraPubCursor.MoveNextAsync();
            }
        }

        async Task FlushSiteAsync()
        {
            if (currentSiteUrl == null) return;
            if (siteAccumulator.WebCount > 0)
            {
                sitesCsv.WriteRecord(siteAccumulator.Build(assessment, currentSiteUrl));
                await sitesCsv.NextRecordAsync();
            }

            await EmitExtraPublishingBeforeAsync(currentSiteUrl);
            ClassicPublishingSiteSummary? existingPub = null;
            if (hasExtraPub && string.Equals(extraPubCursor.Current.SiteUrl, currentSiteUrl, StringComparison.Ordinal))
            {
                existingPub = extraPubCursor.Current;
                hasExtraPub = await extraPubCursor.MoveNextAsync();
            }

            if (existingPub != null || sitePublishingPages > 0)
            {
                ClassicPublishingSiteSummary pub = existingPub ?? new ClassicPublishingSiteSummary
                {
                    ScanId = assessment,
                    SiteUrl = currentSiteUrl,
                };
                pub.NumberOfPages = sitePublishingPages;
                pub.NumberOfWebs = siteAccumulator.PublishingWebCount;
                pub.UsedPageLayouts = string.Join(',', sitePublishingLayouts);
                pub.LastPageUpdateDate = sitePublishingPages == 0 ? null : siteLastPublishingUpdate;
                publishingCsv.WriteRecord(pub);
                await publishingCsv.NextRecordAsync();
            }

            siteAccumulator.Reset();
            sitePublishingPages = 0;
            sitePublishingLayouts.Clear();
            siteLastPublishingUpdate = null;
        }

        try
        {
            await foreach ((string webKey, ClassicCompatibilityWebPayload webPayload) in stream.StreamWebsAsync(token))
            {
                token.ThrowIfCancellationRequested();
                if (currentSiteUrl != null && currentSiteUrl != webPayload.Web.SiteUrl)
                    await FlushSiteAsync();
                currentSiteUrl = webPayload.Web.SiteUrl;

                IReadOnlyDictionary<PageIdentity, ClassicPageMeasurements> measurements =
                    await stream.ReadMeasurementsForWebAsync(webKey, webPayload, token);
                physicalAspxCount += webPayload.Files.LongCount(IsAspx);

                ClassicPageCsvRow[] kept = SelectWebPages(
                    assessment,
                    stream.AnalysisRunId,
                    stream.SnapshotId,
                    stream.Scope,
                    effectiveUsageStatus,
                    stream.AuditLookup,
                    stream.TryClaimListItemAuditKey,
                    webPayload,
                    measurements,
                    out ClassicPageOmission[] omitted);

                HashSet<string> selectedUrls = new(StringComparer.Ordinal);
                foreach (ClassicPageCsvRow row in kept)
                {
                    pagesCsv.WriteRecord(row);
                    await pagesCsv.NextRecordAsync();
                    exportedPageCount++;
                    if (row.ObjectKind == nameof(PageObjectKind.File)) aspxPageCount++;
                    else if (row.ObjectKind == nameof(PageObjectKind.ListItem)) postsPageCount++;
                    if (row.NoExecute == true) noExecuteTrueCount++;
                    else if (row.NoExecute == false) noExecuteFalseCount++;
                    else if (row.ObjectKind == nameof(PageObjectKind.File)) noExecuteUnknownCount++;
                    if (row.PageUrl != null) selectedUrls.Add(row.PageUrl);

                    if (row.PageType == "PublishingPage")
                    {
                        sitePublishingPages++;
                        if (!string.IsNullOrEmpty(row.Layout)) sitePublishingLayouts.Add(row.Layout);
                        if (siteLastPublishingUpdate == null || row.ModifiedAt > siteLastPublishingUpdate)
                            siteLastPublishingUpdate = row.ModifiedAt;
                    }

                    if (usageCsv != null)
                    {
                        usageCsv.WriteRecord(new UsageCsvRow(
                            row.ScanId,
                            row.SiteUrl,
                            row.PageUrl,
                            row.AuditViewsCount,
                            row.AuditCreatesCount,
                            row.AuditEditsCount,
                            row.AuditUniqueUsers,
                            row.AuditWindowStart,
                            row.AuditWindowEnd,
                            row.UsageQueryStatus,
                            row.UsageAttributionState,
                            row.UsageQueryStatus == "succeeded" ? null : skipReason));
                        await usageCsv.NextRecordAsync();
                    }
                }

                foreach (ClassicPageOmission item in omitted)
                {
                    omittedCsv.WriteRecord(item);
                    await omittedCsv.NextRecordAsync();
                    omittedPageCount++;
                }

                Dictionary<string, HashSet<string>> webPartPagesInWeb = new(StringComparer.Ordinal);
                foreach (ClassicPageWebPart part in webPayload.Parts)
                {
                    if (!selectedUrls.Contains(part.PageUrl)) continue;
                    partsCsv.WriteRecord(part);
                    await partsCsv.NextRecordAsync();
                    if (!webPartPagesInWeb.TryGetValue(part.WebPartType, out HashSet<string>? urls))
                    {
                        urls = new(StringComparer.Ordinal);
                        webPartPagesInWeb.Add(part.WebPartType, urls);
                    }

                    urls.Add(part.PageUrl);
                }

                foreach (KeyValuePair<string, HashSet<string>> pair in webPartPagesInWeb)
                    webPartCounter.Add(pair.Key, pair.Value.Count);

                ClassicWebSummary? webSummary = await context.ClassicWebSummaries.AsNoTracking()
                    .SingleOrDefaultAsync(
                        web => web.ScanId == assessment &&
                               web.SiteUrl == webPayload.Web.SiteUrl &&
                               web.WebUrl == webPayload.Web.WebUrl,
                        token);
                if (webSummary != null)
                {
                    webSummary.ClassicPages = kept.Length;
                    webSummary.ClassicWikiPages = kept.Count(page => page.PageType == "WikiPage");
                    webSummary.ClassicASPXPages = kept.Count(page => page.PageType == "ASPXPage");
                    webSummary.ClassicBlogPages = kept.Count(page => page.PageType == "BlogPage");
                    webSummary.ClassicWebPartPages = kept.Count(page => page.PageType == "WebPartPage");
                    webSummary.ClassicPublishingPages = kept.Count(page => page.PageType == "PublishingPage");
                    ClassicPageCsvRow[] withWebParts = kept
                        .Where(page => page.WebPartCount > 0)
                        .ToArray();
                    ClassicPageCsvRow[] measured = withWebParts
                        .Where(page => page.MappingPercentage.HasValue)
                        .ToArray();
                    webSummary.PagesWithWebParts = withWebParts.Length;
                    webSummary.MappableWebPartPages = measured.Count(page => page.MappingPercentage == 100);
                    webSummary.UnmappedWebPartPages = measured.Length - webSummary.MappableWebPartPages;
                    webSummary.AvgMappingPercentage = measured.Length == 0
                        ? 0
                        : measured.Average(page =>
                            page.MappingPercentage ??
                            throw new SnapshotIntegrityException("A measured readiness row has no mapping percentage."));
                    webSummary.UncustomizedHomePages = kept.Count(page => page.UncustomizedHomePage == true);
                    webSummary.AggregatedRemediationCodes = string.Join(
                        ',',
                        (webSummary.AggregatedRemediationCodes ?? "").Split(',')
                        .Where(code => !string.IsNullOrEmpty(code) &&
                                       code is not ("CP1" or "CP2" or "CP3" or "CP4" or "CP5"))
                        .Concat(kept.Select(page => page.RemediationCode).Where(code => !string.IsNullOrEmpty(code)))
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(code => code, StringComparer.Ordinal));
                    websCsv.WriteRecord(webSummary);
                    await websCsv.NextRecordAsync();
                    siteAccumulator.Add(webSummary);
                }
            }

            await FlushSiteAsync();

            // Emit any remaining ClassicPublishingSiteSummary rows whose site had no webs in the streamed publication.
            await EmitExtraPublishingBeforeAsync(null);
        }
        finally
        {
            usageCsv?.Dispose();
            if (usageWriter != null) await usageWriter.DisposeAsync();
        }

        await using (StreamWriter uniqueWriter = new(
                         Path.Combine(directory, "classicwebpartunique.csv"),
                         false,
                         new UTF8Encoding(false)))
        using (CsvWriter uniqueCsv = new(uniqueWriter, configuration))
        {
            uniqueCsv.WriteHeader<ClassicWebPartUnique>();
            await uniqueCsv.NextRecordAsync();
            foreach ((string webPartType, int pageCount) in webPartCounter.ReadOrdered())
            {
                bool? mapped = await context.ClassicWebPartUniques.AsNoTracking()
                    .Where(part => part.ScanId == assessment && part.WebPartType == webPartType)
                    .Select(part => (bool?)part.InMappingFile)
                    .SingleOrDefaultAsync(token);
                if (!mapped.HasValue)
                    throw new SnapshotIntegrityException("Selected web-part type has no committed mapping summary.");
                uniqueCsv.WriteRecord(new ClassicWebPartUnique
                {
                    ScanId = assessment,
                    WebPartType = webPartType,
                    InMappingFile = mapped.Value,
                    PageCount = pageCount,
                });
                await uniqueCsv.NextRecordAsync();
            }
        }

        await WriteSummaryAsync(
            directory,
            new PageExportSummary(
                "classic-pages-csv/v1",
                assessment,
                "NativePublication;NoExecuteIsNotTrueAndExactHandlerAndNotListFamilyUnionPosts301",
                stream.AnalysisRunId,
                stream.SnapshotId,
                exportedPageCount,
                aspxPageCount,
                postsPageCount,
                noExecuteTrueCount,
                noExecuteFalseCount,
                noExecuteUnknownCount,
                0,
                physicalAspxCount,
                omittedPageCount,
                usageStatus,
                skipReason,
                stream.UnrecognizedAuditRecordCount),
            token);
    }

    private static ClassicPageCsvRow[] SelectWebPages(
        Guid assessmentId,
        Guid analysisRunId,
        Guid snapshotId,
        Contracts.Module.ClassicCollectionScope scope,
        string usageQueryStatus,
        Func<string, string?, string?, AggregatedAuditUsage?>? auditLookup,
        Func<string, string, bool>? tryClaimListItemKey,
        ClassicCompatibilityWebPayload webPayload,
        IReadOnlyDictionary<PageIdentity, ClassicPageMeasurements> measurements,
        out ClassicPageOmission[] omitted)
    {
        Dictionary<PageIdentity, ClassicPageRow> pages = webPayload.Pages.ToDictionary(page =>
            page.Identity?.Validated() ?? throw new SnapshotIntegrityException("CSV Page has no native identity."));
        if (webPayload.Files.Any(file => file.ScanId != assessmentId) ||
            pages.Values.Any(page => page.ScanId != assessmentId))
            throw new SnapshotIntegrityException("Native report objects belong to a different assessment.");

        List<ClassicPageCsvRow> selected = [];
        List<ClassicPageOmission> left = [];
        foreach (SPFile facts in webPayload.Files.Where(IsAspx))
        {
            AspxCsvRow file = new(facts);
            string? type = SelectedPageType(file);
            if (type == null) continue;
            PageIdentity identity = PageIdentity.File(facts.SiteCollectionId, facts.FileUniqueId);
            if (!pages.TryGetValue(identity, out ClassicPageRow? page))
            {
                left.Add(ClassicPageOmission.Of(facts, identity, type));
                continue;
            }

            selected.Add(
                new(
                    page,
                    file,
                    type,
                    analysisRunId,
                    snapshotId,
                    measurements.GetValueOrDefault(identity)));
        }

        foreach (ClassicPageRow page in
                 pages.Values.Where(page => page.Identity!.ObjectKind == PageObjectKind.ListItem))
        {
            if (page.ListTemplate != 301)
                throw new SnapshotIntegrityException("Independent Page export requires an observed Posts template.");
            selected.Add(new(page, null, "BlogPage", analysisRunId, snapshotId));
        }

        Dictionary<(string Site, string Web, string Url), PageIdentity> owners = ClassicCompatibility.AddressOwners(
            selected.Select(row => (row.Identity, row.SiteUrl, row.WebUrl, row.PageUrl)));
        List<ClassicPageCsvRow> kept = [];
        foreach (ClassicPageCsvRow row in selected)
        {
            if (string.IsNullOrWhiteSpace(row.PageUrl))
            {
                left.Add(ClassicPageOmission.Of(row, ClassicPageOmission.NoAddress));
                continue;
            }

            PageIdentity owner = owners[ClassicCompatibility.AddressKey(
                row.SiteUrl,
                row.WebUrl,
                row.PageUrl,
                row.Identity.ObjectKind)];
            if (owner != row.Identity)
            {
                left.Add(ClassicPageOmission.Of(row, ClassicPageOmission.SharedAddress, owner));
                continue;
            }

            kept.Add(row);
        }

        Contracts.Web.WebFacts web = webPayload.Web;
        ClassicPageCsvRow[] orderedKept = kept.OrderBy(row => row.ContentKey, StringComparer.Ordinal).ToArray();
        foreach (ClassicPageCsvRow row in orderedKept)
        {
            ApplyAggregatedUsage(row, scope, usageQueryStatus, auditLookup, tryClaimListItemKey);
            bool sameWeb = web.SiteCollectionId == row.SiteCollectionId && web.WebId == row.WebId;
            row.CanModernizeReadState = sameWeb ? web.CanModernizeState.Status : "NotAcquired";
            row.WebHomeFallbackReadState = sameWeb ? web.HomeFallbackState.Status : "NotAcquired";
            if (row.HomePage == true && sameWeb && web.CanModernizeState.Succeeded)
                row.UncustomizedHomePage = web.CanModernizeHomepage;
            else if (row.HomePage == true && measurements.GetValueOrDefault(row.Identity)?.HomeFallbackKnown == true)
                row.UncustomizedHomePage = pages[row.Identity].UncustomizedHomePage;
        }

        omitted = left.OrderBy(row => row.ContentKey, StringComparer.Ordinal).ToArray();
        return orderedKept;
    }

    private static void ApplyAggregatedUsage(
        ClassicPageCsvRow row,
        Contracts.Module.ClassicCollectionScope scope,
        string queryStatus,
        Func<string, string?, string?, AggregatedAuditUsage?>? auditLookup,
        Func<string, string, bool>? tryClaimListItemKey)
    {
        row.AuditWindowStart = scope.AuditWindowStart;
        row.AuditWindowEnd = scope.AuditWindowEnd;
        row.UsageQueryStatus = queryStatus;
        if (auditLookup == null) return;
        string? locator = CanonicalPageAuditLocator(row.SiteUrl, row.PageUrl);
        bool isListItem = row.ObjectKind == nameof(PageObjectKind.ListItem);
        string? absoluteKey = locator == null
            ? null
            : isListItem
                ? ClassicPageAuditAnalysis.AuditUriKey(locator)
                : ClassicPageAuditAnalysis.PhysicalPageAuditKey(locator, row.SiteUrl);
        AggregatedAuditUsage? stats = null;
        if (absoluteKey != null &&
            (!isListItem || tryClaimListItemKey == null || tryClaimListItemKey(row.SiteUrl, absoluteKey)))
            stats = auditLookup(row.SiteUrl, absoluteKey, null);
        if (isListItem && stats == null)
        {
            row.UsageAttributionState = "ItemLocatorNotObserved";
            return;
        }

        row.UsageAttributionState = stats == null ? "CoveredFileNoEvents" : "ExactContentLocator";
        row.AuditViewsCount = stats?.Views ?? 0;
        row.AuditCreatesCount = stats?.Creates ?? 0;
        row.AuditEditsCount = stats?.Edits ?? 0;
        row.AuditUniqueUsers = stats?.UniqueUsers ?? 0;
    }

    private sealed record UsageCsvRow(
        Guid ScanId,
        string SiteUrl,
        string? PageUrl,
        int? AuditViewsCount,
        int? AuditCreatesCount,
        int? AuditEditsCount,
        int? AuditUniqueUsers,
        DateTime? AuditWindowStart,
        DateTime? AuditWindowEnd,
        string? QueryStatus,
        string? UsageAttributionState,
        string? SkipReason);

    /// <summary>
    /// Counts, by cause, the .aspx files of an assessment whose retirement impact cannot be determined because required
    /// evidence is missing or unparseable (no page source read, unparseable page source, or no list role read). Parsed
    /// unmapped handlers keep PageHandler in aspx.csv (internal Experience = Unknown, ImpactStatus = Excluded) without
    /// warning. The files are read one at a time.
    /// </summary>
    internal static async Task<Analysis.Page.UnclassifiedPages.Counts> CountUnclassifiedPagesAsync(
        ScanContext context,
        Guid assessmentId,
        CancellationToken token = default)
    {
        Analysis.Page.UnclassifiedPages.Counts counts = new();
        await foreach (SPFile facts in context.SPFiles.AsNoTracking()
                           .Where(file => file.ScanId == assessmentId)
                           .AsAsyncEnumerable()
                           .WithCancellation(token))
        {
            string? reason = UnclassifiedReason(facts, out string? sourceReadState);
            counts.Add(reason, sourceReadState);
        }
        return counts;
    }

    /// <summary>
    /// The classifier's reason for an .aspx file it cannot place, from the stored facts aspx.csv shows (PageHandler,
    /// ListTemplate, IsListView, IsListForm, IsCatalog), using the exact same ASPX path predicate and web-relative path
    /// calculation as the analyzer; null for any other file.
    /// </summary>
    internal static string? UnclassifiedReason(SPFile facts) => UnclassifiedReason(facts, out _);

    /// <summary>
    /// The classifier's reason and stored SourceReadState for an .aspx file it cannot place; null for any other file.
    /// </summary>
    internal static string? UnclassifiedReason(SPFile facts, out string? sourceReadState)
    {
        sourceReadState = null;
        if (!Analysis.Page.PhysicalFileAnalysisRules.IsClassifiableAspxPath(facts.ServerRelativeUrl)) return null;
        AspxCsvRow file = new(facts);
        sourceReadState = file.SourceReadState;
        Analysis.Page.AspxPageClassification? classification = Analysis.Page.PhysicalFileAnalysisRules.ClassifyFile(
            facts.SiteUrl,
            facts.WebUrl,
            facts.ServerRelativeUrl,
            file.PageHandler,
            file.ListTemplate,
            file.IsListView,
            file.IsListForm,
            file.IsCatalog);
        return Analysis.Page.UnclassifiedPages.IsUnclassified(classification) ? classification!.Reason : null;
    }

    /// <summary>
    /// Strictly validates and reads the summary JSON written into a private staging directory before publication so a
    /// missing, unreadable, malformed, or foreign-assessment staged summary fails export rather than silently dropping
    /// omitted-page or usage warnings.
    /// </summary>
    internal static (long OmittedPages, string? UsageStatus, string? UsageReason) ReadStagedSummaryStrict(
        string stagingDirectory,
        Guid expectedAssessmentId)
    {
        string path = Path.Combine(stagingDirectory, SummaryJson);
        if (!File.Exists(path))
            throw new InvalidDataException($"Staged Classic report summary '{SummaryJson}' is missing.");
        using JsonDocument summary = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement root = summary.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(nameof(PageExportSummary.SchemaVersion), out JsonElement schema) ||
            schema.ValueKind != JsonValueKind.String ||
            !string.Equals(schema.GetString(), "classic-pages-csv/v1", StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Staged Classic report summary '{SummaryJson}' does not declare expected schema 'classic-pages-csv/v1'.");
        }

        if (!root.TryGetProperty(nameof(PageExportSummary.ScanId), out JsonElement scan) ||
            scan.ValueKind != JsonValueKind.String ||
            !scan.TryGetGuid(out Guid id) ||
            id != expectedAssessmentId)
        {
            throw new InvalidDataException(
                $"Staged Classic report summary '{SummaryJson}' does not match assessment {expectedAssessmentId}.");
        }

        if (!root.TryGetProperty(nameof(PageExportSummary.OmittedPageCount), out JsonElement count) ||
            count.ValueKind != JsonValueKind.Number ||
            !count.TryGetInt64(out long omitted) ||
            omitted < 0)
        {
            throw new InvalidDataException(
                $"Staged Classic report summary '{SummaryJson}' is missing a valid non-negative {nameof(PageExportSummary.OmittedPageCount)}.");
        }

        string? usageStatus = ReadRequiredNullableString(root, nameof(PageExportSummary.UsageQueryStatus));
        if (usageStatus != null &&
            usageStatus is not ("succeeded" or "partial" or "failed" or "skipped" or "notcollected" or "unavailable" or "timed_out"))
        {
            throw new InvalidDataException(
                $"Staged Classic report summary '{SummaryJson}' has unsupported {nameof(PageExportSummary.UsageQueryStatus)} '{usageStatus}'.");
        }

        string? usageReason = ReadRequiredNullableString(root, nameof(PageExportSummary.UsageSkipReason));
        return (omitted, usageStatus, usageReason);

        static string? ReadRequiredNullableString(JsonElement owner, string name)
        {
            if (!owner.TryGetProperty(name, out JsonElement value))
                throw new InvalidDataException($"Staged Classic report summary '{SummaryJson}' is missing required property '{name}'.");
            if (value.ValueKind == JsonValueKind.Null)
                return null;
            if (value.ValueKind != JsonValueKind.String)
                throw new InvalidDataException($"Staged Classic report summary '{SummaryJson}' has non-string property '{name}'.");
            return value.GetString();
        }
    }

    /// <summary>
    /// Reads how many Pages the export in this folder left out for this assessment. A missing summary, or one written
    /// for another assessment, counts as none.
    /// </summary>
    internal static long ReadOmittedPageCount(string directory, Guid assessmentId)
    {
        string path = Path.Combine(directory, SummaryJson);
        if (!File.Exists(path)) return 0;
        try
        {
            using JsonDocument summary = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = summary.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   root.TryGetProperty(nameof(PageExportSummary.ScanId), out JsonElement scan) &&
                   scan.ValueKind == JsonValueKind.String && scan.TryGetGuid(out Guid id) && id == assessmentId &&
                   root.TryGetProperty(nameof(PageExportSummary.OmittedPageCount), out JsonElement count) &&
                   count.ValueKind == JsonValueKind.Number && count.TryGetInt64(out long value)
                ? value
                : 0;
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Reads the usage state and its reason that the export in this folder recorded for this assessment. A missing
    /// summary, one written for another assessment, and an export without requested usage have neither.
    /// </summary>
    internal static (string? Status, string? Reason) ReadUsageState(string directory, Guid assessmentId)
    {
        string path = Path.Combine(directory, SummaryJson);
        if (!File.Exists(path)) return (null, null);
        try
        {
            using JsonDocument summary = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = summary.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty(nameof(PageExportSummary.ScanId), out JsonElement scan) ||
                scan.ValueKind != JsonValueKind.String || !scan.TryGetGuid(out Guid id) || id != assessmentId)
                return (null, null);
            return (Text(root, nameof(PageExportSummary.UsageQueryStatus)),
                Text(root, nameof(PageExportSummary.UsageSkipReason)));
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            return (null, null);
        }

        // Reads a text member; an absent member and one that holds no text have no value.
        static string? Text(JsonElement owner, string name) =>
            owner.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
    }

    /// <summary>
    /// Words the recorded usage state and its reason for the person reading the report. Complete usage, and usage
    /// that was left out on request, have no message.
    /// </summary>
    internal static string? UsageWarning(string? status, string? reason)
    {
        string? message = status switch
        {
            null or "succeeded" => null,
            "partial" => "Usage data covers only part of the audit window, so the usage counts in the report are " +
                         "incomplete",
            _ => "Usage data could not be read, so the usage columns in the report are empty",
        };
        return message == null || string.IsNullOrEmpty(reason) ? message : message + ". Reason: " + reason;
    }

    /// <summary>
    /// Reads how many Purview audit log records could not be recognized or attributed to a page during the export in
    /// this folder for this assessment. A missing summary, or one written for another assessment, counts as none.
    /// </summary>
    internal static long ReadUnrecognizedAuditRecordCount(string directory, Guid assessmentId)
    {
        string path = Path.Combine(directory, SummaryJson);
        if (!File.Exists(path)) return 0;
        try
        {
            using JsonDocument summary = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = summary.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   root.TryGetProperty(nameof(PageExportSummary.ScanId), out JsonElement scan) &&
                   scan.ValueKind == JsonValueKind.String && scan.TryGetGuid(out Guid id) && id == assessmentId &&
                   root.TryGetProperty(nameof(PageExportSummary.UnrecognizedAuditRecordCount), out JsonElement count) &&
                   count.ValueKind == JsonValueKind.Number && count.TryGetInt64(out long value) && value > 0
                ? value
                : 0;
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Words one export warning when Purview audit records could not be recognized or attributed to a page.
    /// </summary>
    internal static string? UnrecognizedAuditWarning(long unrecognizedCount) =>
        unrecognizedCount <= 0
            ? null
            : $"{unrecognizedCount} Purview audit log record(s) could not be recognized or attributed to a page. " +
              "Check the assessment log for details and please report this issue at " +
              "https://github.com/pnp/pnpassessment/issues";

    /// <summary>
    /// Derives the export-wide usage state from the stored usage queries: <c>skipped</c> when usage was left out on
    /// request or no query could be sent, <c>notcollected</c> without any query, <c>succeeded</c> when every query
    /// succeeded, <c>partial</c> when some did, and <c>failed</c> otherwise.
    /// </summary>
    internal static string UsageStatus(ClassicReportSource source) =>
        UsageStatus(source.Publication.Scope.Options.SkipUsageInformation, source.AuditChunks);

    internal static string UsageStatus(
        bool skipUsageInformation,
        Contracts.Audit.ClassicPageAuditChunkSource[] auditChunks)
    {
        if (skipUsageInformation) return "skipped";
        if (auditChunks.Length == 0) return "notcollected";
        int succeeded = auditChunks.Count(chunk => chunk.Status == "succeeded");
        return succeeded == auditChunks.Length
            ? "succeeded"
            : succeeded > 0
                ? "partial"
                : auditChunks.All(chunk => chunk.Status == "skipped")
                    ? "skipped"
                    : "failed";
    }

    /// <summary>
    /// Gives the reason usage is missing or incomplete, from the reasons the usage queries recorded. Reasons of the
    /// same kind (the text before the first colon) are listed once with the number of queries; up to three kinds
    /// are listed and the remaining ones are counted. Each reason is one line of at most 200 characters. Complete
    /// usage has no reason.
    /// </summary>
    internal static string? UsageSkipReason(ClassicReportSource source, string status) =>
        UsageSkipReason(source.AuditChunks, status);

    internal static string? UsageSkipReason(
        Contracts.Audit.ClassicPageAuditChunkSource[] auditChunks,
        string status)
    {
        if (status == "succeeded") return null;
        string[] reasons = auditChunks.Select(chunk => OneLine(chunk.Error))
            .Where(reason => reason.Length > 0)
            .GroupBy(reason => reason.Split(':')[0], StringComparer.Ordinal)
            .OrderBy(kind => kind.Key, StringComparer.Ordinal)
            .Select(kind => kind.Min(StringComparer.Ordinal) +
                            (kind.Count() > 1 ? $" ({kind.Count()} queries)" : ""))
            .ToArray();
        if (reasons.Length == 0) return "No usage query result was recorded for this assessment";
        string listed = string.Join("; ", reasons.Take(3));
        return reasons.Length > 3 ? listed + $"; and {reasons.Length - 3} more" : listed;
    }

    /// <summary>Puts a recorded reason on one line and keeps its first 200 characters.</summary>
    internal static string OneLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        // Scan incrementally without allocating a full-string Split array when a multi-MiB error body is passed.
        StringBuilder sb = new(204);
        bool inToken = false;
        bool hasOutput = false;
        foreach (char ch in text)
        {
            if (ch is '\r' or '\n' or '\t')
            {
                inToken = false;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!inToken) continue;
                inToken = false;
                continue;
            }

            if (!inToken && hasOutput)
            {
                if (sb.Length >= 200)
                {
                    sb.Append("...");
                    return sb.ToString();
                }

                sb.Append(' ');
            }

            if (sb.Length >= 200)
            {
                sb.Append("...");
                return sb.ToString();
            }

            sb.Append(ch);
            inToken = true;
            hasOutput = true;
        }

        return sb.ToString();
    }

    /// <summary>Writes a fixed related CSV schema from its selected native projection, including the header for empty results.</summary>
    private static async Task WriteRowsAsync<T>(
        string directory,
        string file,
        IEnumerable<T> rows,
        CsvConfiguration configuration,
        CancellationToken token)
    {
        await using StreamWriter writer = new(Path.Combine(directory, file), false, new UTF8Encoding(false));
        using CsvWriter csv = new(writer, configuration);
        csv.WriteHeader<T>();
        await csv.NextRecordAsync();
        foreach (T row in rows)
        {
            token.ThrowIfCancellationRequested();
            csv.WriteRecord(row);
            await csv.NextRecordAsync();
        }
    }

    /// <summary>
    /// Streams native SQL file rows once; the only admission condition is the physical ASPX extension.
    /// Modern, catalog, registered forms/views, poisoned, denied and unknown files are all retained.
    /// </summary>
    internal static async Task ExportAspxAsync(
        ScanContext context,
        Guid assessmentId,
        string directory,
        CsvConfiguration configuration,
        CancellationToken token = default)
    {
        await using StreamWriter writer = new(Path.Combine(directory, AspxCsv), false, new UTF8Encoding(false));
        using CsvWriter csv = new(writer, configuration);
        csv.Context.TypeConverterCache.AddConverter<string>(new ClassicAspxNullableStringConverter());
        csv.WriteHeader<AspxCsvRow>();
        await csv.NextRecordAsync();
        long count = 0, blocked = 0, allowed = 0, unknown = 0;
        await foreach (SPFile file in context.SPFiles.AsNoTracking()
                           .Where(file => file.ScanId == assessmentId)
                           .OrderBy(file => file.SiteCollectionId)
                           .ThenBy(file => file.FileUniqueId)
                           .AsAsyncEnumerable()
                           .WithCancellation(token))
        {
            if (!IsAspx(file.FileName, file.ServerRelativeUrl)) continue;
            AspxCsvRow row = new(file);
            csv.WriteRecord(row);
            await csv.NextRecordAsync();
            count++;
            if (row.NoExecute == true)
                blocked++;
            else if (row.NoExecute == false)
                allowed++;
            else
                unknown++;
        }

        await File.WriteAllTextAsync(
            Path.Combine(directory, "aspxsummary.json"),
            JsonSerializer.Serialize(
                new AspxExportSummary(
                    "physical-aspx-csv/v1",
                    assessmentId,
                    count,
                    blocked,
                    allowed,
                    unknown,
                    "PhysicalAspxExtensionOnly;NoBusinessFilters",
                    ClassicAspxNullableStringConverter.EncodingVersion),
                new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false),
            token);
    }

    /// <summary>
    /// Selects file Pages whose NoExecute is not true, whose source handler is one of the exact four, and which are
    /// outside the List product family (a registered list view or form); then unions actual Posts items.
    /// Unknown NoExecute and unknown list-role evidence are selected. Catalog role, experience, official status and
    /// item availability stay outside the predicate, and distinct native objects are never merged by URL.
    /// </summary>
    internal static ClassicPageCsvRow[] SelectPages(ClassicReportSource source) => SelectPages(source, out _);

    /// <summary>
    /// Selects the Pages as above and names every selected Page the URL-keyed CSV cannot carry: a selected file with
    /// no analyzed Page, a Page without an address, and every Page but one of those sharing a site, web and address.
    /// Such a Page is left out of the rows and returned with its reason, so the export continues and stays countable.
    /// </summary>
    internal static ClassicPageCsvRow[] SelectPages(ClassicReportSource source, out ClassicPageOmission[] omitted)
    {
        Dictionary<PageIdentity, ClassicPageRow> pages = source.Publication.Pages.ToDictionary(page =>
            page.Identity?.Validated() ?? throw new SnapshotIntegrityException("CSV Page has no native identity."));
        if (source.Publication.Files.Any(file => file.ScanId != source.AssessmentId) ||
            pages.Values.Any(page => page.ScanId != source.AssessmentId))
            throw new SnapshotIntegrityException("Native report objects belong to a different assessment.");
        List<ClassicPageCsvRow> selected = [];
        List<ClassicPageOmission> left = [];
        foreach (SPFile facts in source.Publication.Files.Where(IsAspx))
        {
            AspxCsvRow file = new(facts);
            string? type = SelectedPageType(file);
            if (type == null) continue;
            PageIdentity identity = PageIdentity.File(facts.SiteCollectionId, facts.FileUniqueId);
            if (!pages.TryGetValue(identity, out ClassicPageRow? page))
            {
                left.Add(ClassicPageOmission.Of(facts, identity, type));
                continue;
            }

            selected.Add(
                new(
                    page,
                    file,
                    type,
                    source.AnalysisRunId,
                    source.SnapshotId,
                    source.Measurements.GetValueOrDefault(identity)));
        }

        foreach (ClassicPageRow page in
                 pages.Values.Where(page => page.Identity!.ObjectKind == PageObjectKind.ListItem))
        {
            if (page.ListTemplate != 301)
                throw new SnapshotIntegrityException("Independent Page export requires an observed Posts template.");
            selected.Add(new(page, null, "BlogPage", source.AnalysisRunId, source.SnapshotId));
        }

        Dictionary<(string Site, string Web, string Url), PageIdentity> owners = ClassicCompatibility.AddressOwners(
            selected.Select(row => (row.Identity, row.SiteUrl, row.WebUrl, row.PageUrl)));
        List<ClassicPageCsvRow> kept = [];
        foreach (ClassicPageCsvRow row in selected)
        {
            if (string.IsNullOrWhiteSpace(row.PageUrl))
            {
                left.Add(ClassicPageOmission.Of(row, ClassicPageOmission.NoAddress));
                continue;
            }

            PageIdentity owner = owners[ClassicCompatibility.AddressKey(
                row.SiteUrl,
                row.WebUrl,
                row.PageUrl,
                row.Identity.ObjectKind)];
            if (owner != row.Identity)
            {
                left.Add(ClassicPageOmission.Of(row, ClassicPageOmission.SharedAddress, owner));
                continue;
            }

            kept.Add(row);
        }

        UsageIndex usage = UsageIndex.Create(source);
        HashSet<string> claimedListItemKeys = new(StringComparer.Ordinal);
        foreach (ClassicPageCsvRow row in kept
                     .OrderBy(r => r.SiteUrl, AnalysisReportDigest.Utf8Ordinal)
                     .ThenBy(r => r.WebUrl, AnalysisReportDigest.Utf8Ordinal)
                     .ThenBy(r => r.ContentKey, StringComparer.Ordinal))
        {
            ApplyUsage(row, source, usage, (site, key) => claimedListItemKeys.Add(OwnerScopedAuditKey(site, key)));
            Contracts.Web.WebFacts? web = source.Publication.Webs.SingleOrDefault(web =>
                web.SiteCollectionId == row.SiteCollectionId && web.WebId == row.WebId);
            row.CanModernizeReadState = web?.CanModernizeState.Status ?? "NotAcquired";
            row.WebHomeFallbackReadState = web?.HomeFallbackState.Status ?? "NotAcquired";
            if (row.HomePage == true && web?.CanModernizeState.Succeeded == true)
                row.UncustomizedHomePage = web.CanModernizeHomepage;
            else if (row.HomePage == true &&
                     source.Measurements.GetValueOrDefault(row.Identity)?.HomeFallbackKnown == true)
                row.UncustomizedHomePage = pages[row.Identity].UncustomizedHomePage;
        }

        omitted = left.OrderBy(row => row.ContentKey, StringComparer.Ordinal).ToArray();
        return kept.OrderBy(row => row.ContentKey, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Names the page label the report gives a physical file, or null for a file the report leaves out: one served
    /// as a download, one with another handler than the four selected ones, and a list view or list form.
    /// </summary>
    internal static string? SelectedPageType(AspxCsvRow file)
    {
        string? type = PageTypeForHandler(file.PageHandler);
        return file.NoExecute == true || file.IsListFamily ? null : type;
    }

    /// <summary>
    /// Names the page label the report gives each stored physical file of an assessment, keyed by site collection
    /// and file. Null means the assessment has no native analysis, so its stored page rows are the report.
    /// <paramref name="handlers"/>, when given, receives the number of .aspx files per page handler.
    /// </summary>
    internal static Dictionary<(Guid SiteCollectionId, Guid FileUniqueId), string>? SelectedFilePageTypes(
        ScanContext context,
        Dictionary<string, int>? handlers = null) =>
        context.PhaseRuns.AsNoTracking().Any(run => run.ModuleKey == ClassicPageModule.Key)
            ? SelectedFilePageTypes(context.SPFiles.AsNoTracking(), handlers)
            : null;

    /// <summary>
    /// Names the page label the report gives each physical file, keyed by site collection and file. Files the
    /// report leaves out have no entry. The files are read one at a time. <paramref name="handlers"/>, when given,
    /// receives the number of .aspx files per page handler, the PageHandler column of <c>aspx.csv</c>, with the
    /// empty name for a file whose handler is unknown.
    /// </summary>
    internal static Dictionary<(Guid SiteCollectionId, Guid FileUniqueId), string> SelectedFilePageTypes(
        IEnumerable<SPFile> files,
        Dictionary<string, int>? handlers = null)
    {
        Dictionary<(Guid SiteCollectionId, Guid FileUniqueId), string> selected = [];
        foreach (SPFile facts in files)
        {
            if (!IsAspx(facts)) continue;
            AspxCsvRow row = new(facts);
            if (handlers != null)
            {
                string handler = row.PageHandler ?? "";
                handlers[handler] = handlers.GetValueOrDefault(handler) + 1;
            }

            string? type = SelectedPageType(row);
            if (type != null) selected[(facts.SiteCollectionId, facts.FileUniqueId)] = type;
        }

        return selected;
    }

    /// <summary>Maps exact fully qualified handler names to familiar page labels without guessing aliases or metadata types.</summary>
    internal static string? PageTypeForHandler(string? handler) =>
        handler switch
        {
            "Microsoft.SharePoint.WebPartPages.WikiEditPage" => "WikiPage",
            "Microsoft.SharePoint.WebPartPages.WebPartPage" => "WebPartPage",
            "Microsoft.SharePoint.Publishing.TemplateRedirectionPage" => "PublishingPage",
            "System.Web.UI.Page" => "ASPXPage",
            _ => null,
        };

    /// <summary>Recognizes extension membership only, not a business classification or source-read success state.</summary>
    internal static bool IsAspx(string? name, string? path) =>
        name?.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase) == true ||
        path?.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Tests the original physical-file facts without assigning a final page family.</summary>
    private static bool IsAspx(SPFile file) => IsAspx(file.FileName, file.ServerRelativeUrl);

    /// <summary>
    /// Joins usage to the exact content locator including the Posts item query, never to its shared renderer.
    /// Failed, skipped and uncollected queries retain null counts; partial counts remain explicitly labelled partial.
    /// </summary>
    private static void ApplyUsage(
        ClassicPageCsvRow row,
        ClassicReportSource source,
        UsageIndex usage,
        Func<string, string, bool>? tryClaimListItemKey) =>
        ApplyUsageCore(
            row,
            source.Publication.Scope,
            usage.QueryStatus,
            usage.Stats == null ? null : key => usage.Stats[key],
            tryClaimListItemKey);

    private static string OwnerScopedAuditKey(string ownerSiteUrl, string auditKey) =>
        PipelineStore.NormalizeOwnerSiteKey(ownerSiteUrl) + "\x02" + auditKey;

    private static void ApplyUsageCore(
        ClassicPageCsvRow row,
        Contracts.Module.ClassicCollectionScope scope,
        string queryStatus,
        Func<string, IEnumerable<ClassicAuditPageStats>>? lookupByLocatorKey,
        Func<string, string, bool>? tryClaimListItemKey)
    {
        row.AuditWindowStart = scope.AuditWindowStart;
        row.AuditWindowEnd = scope.AuditWindowEnd;
        row.UsageQueryStatus = queryStatus;
        if (lookupByLocatorKey == null) return;
        string? locator = CanonicalPageAuditLocator(row.SiteUrl, row.PageUrl);
        bool isListItem = row.ObjectKind == nameof(PageObjectKind.ListItem);
        // Valid relative and explicit-:443 audit events are normalized and scoped to their owning site at index time.
        List<ClassicAuditPageStats> stats = [];
        if (locator != null)
        {
            string lookupKey = isListItem
                ? ClassicPageAuditAnalysis.AuditUriKey(locator)
                : ClassicPageAuditAnalysis.PhysicalPageAuditKey(locator, row.SiteUrl);
            if (!isListItem || tryClaimListItemKey == null || tryClaimListItemKey(row.SiteUrl, lookupKey))
                stats.AddRange(lookupByLocatorKey(OwnerScopedAuditKey(row.SiteUrl, lookupKey)));
        }
        if (isListItem && stats.Count == 0)
        {
            row.UsageAttributionState = "ItemLocatorNotObserved";
            return;
        }

        row.UsageAttributionState = stats.Count == 0 ? "CoveredFileNoEvents" : "ExactContentLocator";
        row.AuditViewsCount = stats.Sum(stat => stat.Views);
        row.AuditCreatesCount = stats.Sum(stat => stat.Creates);
        row.AuditEditsCount = stats.Sum(stat => stat.Edits);
        row.AuditUniqueUsers = Math.Min(
            ClassicPageAuditAnalysis.MaxUniqueUsers,
            stats.Count == 1
                ? stats[0].UserHashes.Distinct(StringComparer.Ordinal).Count()
                : stats.SelectMany(stat => stat.UserHashes).Distinct(StringComparer.Ordinal).Count());
    }

    private static string? CanonicalPageAuditLocator(string siteUrl, string? pageUrl)
    {
        if (string.IsNullOrWhiteSpace(pageUrl)) return null;
        string candidate = pageUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? pageUrl
            : Uri.TryCreate(siteUrl, UriKind.Absolute, out Uri? siteUri)
                ? siteUri.GetLeftPart(UriPartial.Authority) + pageUrl
                : pageUrl;
        return PipelineStore.TryCanonicalizeAuditLocator(candidate, out string? canonical) ? canonical : candidate;
    }

    /// <summary>
    /// Holds the export-wide usage state and the audit statistics grouped once by their canonical full-locator key,
    /// enforcing the same authority-attribution and verified-HTTPS rules as SQLite materialization.
    /// </summary>
    private sealed record UsageIndex(string QueryStatus, ILookup<string, ClassicAuditPageStats>? Stats)
    {
        /// <summary>Derives the shared query status once and indexes statistics only when a succeeded chunk exists.</summary>
        internal static UsageIndex Create(ClassicReportSource source)
        {
            string status = UsageStatus(source);
            if (status is not ("succeeded" or "partial")) return new(status, null);
            string? uniqueAuthority = PipelineStore.TryResolveUniqueAuditAuthority(
                source.Publication.Scope.SiteCollectionUrls);
            Dictionary<string, string> siteLookup = PipelineStore.BuildSitePrefixLookup(
                source.Publication.Scope.SiteCollectionUrls);
            List<(string Key, ClassicAuditPageStats Stat)> normalized = [];
            foreach (ClassicAuditPageStats stat in source.Publication.Audit)
            {
                if ((long)stat.Views + stat.Creates + stat.Edits <= 0)
                    continue;
                if (!PipelineStore.TryNormalizeAuditLocator(stat.PageUrl, uniqueAuthority, out string? canonical, out _))
                    continue;
                string? ownerSite = PipelineStore.ResolveOwnerSite(canonical!, siteLookup);
                if (ownerSite == null)
                    continue;
                normalized.Add((OwnerScopedAuditKey(ownerSite, ClassicPageAuditAnalysis.AuditUriKey(canonical!)), stat));
            }

            return new(status, normalized.ToLookup(item => item.Key, item => item.Stat, StringComparer.Ordinal));
        }
    }

    /// <summary>Writes counts from the exact selected/written CSV set rather than legacy-table or raw-inventory denominators.</summary>
    private static Task WriteSummaryAsync(string directory, PageExportSummary summary, CancellationToken token) =>
        File.WriteAllTextAsync(
            Path.Combine(directory, SummaryJson),
            JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false),
            token);

    /// <summary>Separates the Pages numerator, raw ASPX denominator, unknown values and historical compatibility state.</summary>
    private sealed record PageExportSummary(
        string SchemaVersion,
        Guid ScanId,
        string SelectionState,
        Guid? AnalysisRunId,
        Guid? SnapshotId,
        long ExportedPageCount,
        long AspxPageCount,
        long PostsPageCount,
        long NoExecuteTrueCount,
        long NoExecuteFalseCount,
        long NoExecuteUnknownCount,
        long LegacyPageCount,
        long PhysicalAspxCount,
        long OmittedPageCount,
        string? UsageQueryStatus,
        string? UsageSkipReason,
        long UnrecognizedAuditRecordCount = 0);

    /// <summary>
    /// File-backed ephemeral SQLite counter for distinct web-part types during CSV export so export memory stays O(1)
    /// even when a tenant has thousands of distinct custom web-part types.
    /// </summary>
    private sealed class EphemeralWebPartCounter : IDisposable
    {
        private readonly string path;
        private readonly SqliteConnection connection;
        private readonly SqliteCommand upsert;
        private readonly SqliteParameter pType;
        private readonly SqliteParameter pCount;

        internal EphemeralWebPartCounter()
        {
            path = "";
            connection = new SqliteConnection("Data Source=;Pooling=False;");
            connection.Open();
            try
            {
                using SqliteCommand setup = connection.CreateCommand();
                setup.CommandText =
                    """
                    PRAGMA journal_mode = OFF;
                    PRAGMA synchronous = OFF;
                    PRAGMA temp_store = FILE;
                    PRAGMA cache_size = -2000;
                    CREATE TABLE WebPartCounts (
                        WebPartType TEXT PRIMARY KEY,
                        PageCount INTEGER NOT NULL
                    ) WITHOUT ROWID;
                    """;
                setup.ExecuteNonQuery();

                upsert = connection.CreateCommand();
                upsert.CommandText =
                    """
                    INSERT INTO WebPartCounts (WebPartType, PageCount) VALUES ($t, $c)
                    ON CONFLICT(WebPartType) DO UPDATE SET PageCount = PageCount + excluded.PageCount;
                    """;
                pType = upsert.Parameters.Add("$t", SqliteType.Text);
                pCount = upsert.Parameters.Add("$c", SqliteType.Integer);
            }
            catch
            {
                connection.Dispose();
                TryDelete(path);
                throw;
            }
        }

        internal void Add(string webPartType, int pageCount)
        {
            pType.Value = webPartType;
            pCount.Value = pageCount;
            upsert.ExecuteNonQuery();
        }

        internal IEnumerable<(string WebPartType, int PageCount)> ReadOrdered()
        {
            using SqliteCommand query = connection.CreateCommand();
            query.CommandText = "SELECT WebPartType, PageCount FROM WebPartCounts ORDER BY WebPartType;";
            using SqliteDataReader reader = query.ExecuteReader();
            while (reader.Read())
                yield return (reader.GetString(0), reader.GetInt32(1));
        }

        public void Dispose()
        {
            try { upsert.Dispose(); } catch { }
            try { connection.Dispose(); } catch { }
            TryDelete(path);
        }

        private static void TryDelete(string file)
        {
            try
            {
                if (File.Exists(file)) File.Delete(file);
            }
            catch
            {
                // Best-effort cleanup of temp scratch file.
            }
        }
    }

    /// <summary>Counts every raw SQL ASPX row actually written, including blocked, allowed and unknown NoExecute observations.</summary>
    private sealed record AspxExportSummary(
        string SchemaVersion,
        Guid ScanId,
        long ExportedAspxCount,
        long NoExecuteTrueCount,
        long NoExecuteFalseCount,
        long NoExecuteUnknownCount,
        string SelectionState,
        string NullableStringEncoding);
}