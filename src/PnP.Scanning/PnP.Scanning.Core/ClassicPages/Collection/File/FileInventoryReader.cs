using PnP.Scanning.Core.ClassicPages.Collection.Module;
using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
using PnP.Scanning.Core.Discovery;
#nullable enable
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Core.Auth;
using PnP.Core.Services;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Collection.Page;
using PnP.Scanning.Core.Pipeline.Collection.Shared;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;


namespace PnP.Scanning.Core.ClassicPages.Collection.File;

/// <summary>Collects native physical inventory, discovery receipts and original ASPX evidence for one Web.</summary>
internal sealed class FileInventoryReader(
    CollectionContext context,
    CollectionServices services,
    ExternalAuthenticationProvider auth,
    PublishingLayoutReader layoutReader)
{
    /// <summary>
    /// Tells whether a file's source needs no further read: its bytes were captured, or the file is a registered
    /// list view or list form whose source is left unread.
    /// </summary>
    internal static bool IsSettledSource(string sourceReadState) =>
        sourceReadState == ClassicAspxReadStates.Available || sourceReadState == ClassicAspxReadStates.NotRequested;

    /// <summary>
    /// Acquires journaled physical-file and ASPX discovery evidence under the selected native Web scope.
    /// </summary>
    internal async Task<WebFileInventory> ReadAsync(WebFacts web, AcquisitionJournal journal, CancellationToken token)
    {
        Dictionary<string, DiscoveryEvidence>? rows = new Dictionary<string, DiscoveryEvidence>(StringComparer.Ordinal);
        Dictionary<(Guid Site, Guid File), PhysicalFileFacts>? files =
            new Dictionary<(Guid Site, Guid File), PhysicalFileFacts>();
        AssessmentDiscoveryWriter? writer = new AssessmentDiscoveryWriter(
            (batch, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                foreach (DiscoveryEvidence? row in batch)
                {
                    if (rows.TryGetValue(row.RecordKey, out DiscoveryEvidence? previous))
                        DiscoveryEvidenceRules.Reconcile(previous, row);
                    rows[row.RecordKey] = row;
                }

                return Task.CompletedTask;
            },
            (batch, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                foreach (PhysicalFileFacts? file in batch)
                {
                    if (file.SiteCollectionId != web.SiteCollectionId || file.WebId.HasValue && file.WebId != web.WebId)
                        throw new SnapshotIntegrityException(
                            "A physical file observation belongs to a foreign Web scope.");
                    if (file.SiteUrl != web.SiteUrl || file.WebUrl != web.WebUrl)
                    {
                        System.Text.Json.JsonElement[]? evidence =
                            System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement[]>(
                                file.ProvenanceJson) ?? throw new SnapshotIntegrityException(
                                "Physical file provenance must be an evidence array.");
                        file.ProvenanceJson = System.Text.Json.JsonSerializer.Serialize(
                            evidence.Cast<object>()
                                .Append(
                                    new
                                    {
                                        source = "SnapshotWebScope",
                                        rawSiteUrl = file.SiteUrl,
                                        rawWebUrl = file.WebUrl
                                    }));
                        file.SiteUrl = web.SiteUrl;
                        file.WebUrl = web.WebUrl;
                    }

                    (Guid SiteCollectionId, Guid FileUniqueId) key = (file.SiteCollectionId, file.FileUniqueId);
                    files[key] = PhysicalFileConsolidator.Consolidate(files.GetValueOrDefault(key), file);
                    layoutReader.Seed(web.SiteCollectionId, file.ServerRelativeUrl, file.CustomizedPageStatus);
                }

                return Task.CompletedTask;
            });
        Uri? uri = new Uri(web.SiteUrl.TrimEnd('/') + (web.WebUrl == "/" ? "" : web.WebUrl));
        using ClassicPageDiscoveryJournal? factory = new ClassicPageDiscoveryJournal(
            new PnPContextSharePointAspxRestClientFactory(
                services.ContextFactory,
                auth,
                throttlePolicy: SharePointRestThrottlePolicy.Collection),
            journal);
        using SharePointLiveAspxDiscoveryProvider? provider = new SharePointLiveAspxDiscoveryProvider(
            new(
                "assessment:" + context.AssessmentId,
                "scheduled-web",
                "classic-assessment",
                DiscoveryHash.Of(
                    "classic-assessment",
                    context.AssessmentId.ToString("D"),
                    web.SiteCollectionId.ToString("D"),
                    web.WebId.ToString("D")),
                Intent: ClassicPageModule.Options(context.Options).HomePageOnly
                    ? AspxDiscoveryIntent.HomePageOnly
                    : AspxDiscoveryIntent.FullInventory),
            factory,
            new(web.SiteCollectionId, new Uri(web.SiteUrl), web.WebId, uri, uri.AbsolutePath, web.WebTemplate));
        await new AssessmentWebDiscovery(context.AssessmentId, web.SiteUrl, web.WebUrl, writer).RunAsync(
            provider,
            token);
        try
        {
            using PnPContext? pnp = await services.ContextFactory.CreateAsync(
                uri,
                auth,
                token,
                new PnPContextOptions
                {
                    Properties = new Dictionary<string, object> { ["PipelineAssessmentId"] = context.AssessmentId }
                });
            using ClassicContentReader.CsomLease? csom = ClassicContentReader.Csom(pnp, services, token);
            // Resolve omitted ListItemIds (from reduced folder listings) BEFORE role classification and source reads
            // so a content page hosting a hidden list view is never mistaken for a list's own view page.
            HashSet<(Guid SiteCollectionId, Guid FileUniqueId)> omittedItemFiles = [];
            foreach (DiscoveryEvidence candidate in rows.Values.Where(row =>
                         row.RowType == DiscoveryRowType.Page &&
                         row.ListId != null &&
                         row.ListItemId == null &&
                         (!string.IsNullOrWhiteSpace(row.Url) || row.FileUniqueId is Guid fid && fid != Guid.Empty) &&
                         SetupPathEvidence.HasCode(row.ErrorCodes, SetupPathEvidence.ListItemNotReadCode)))
            {
                FilePageSourceReader.ListItemIdLookupResult lookup =
                    await FilePageSourceReader.TryResolveListItemIdAsync(
                        csom.Context,
                        candidate.Url ?? string.Empty,
                        candidate.FileUniqueId,
                        token);
                if (lookup.ListItemId is int foundId)
                {
                    candidate.ListItemId = foundId;
                    candidate.ErrorCodes = SetupPathEvidence.RemoveCode(
                        candidate.ErrorCodes,
                        SetupPathEvidence.ListItemNotReadCode);
                    if (candidate.SiteCollectionId is Guid sid && candidate.FileUniqueId is Guid fid &&
                        files.TryGetValue((sid, fid), out PhysicalFileFacts? physical))
                    {
                        physical.ListItemId = foundId;
                    }
                }
                else if (lookup.ConfirmedAbsent)
                {
                    candidate.ErrorCodes = SetupPathEvidence.RemoveCode(
                        candidate.ErrorCodes,
                        SetupPathEvidence.ListItemNotReadCode);
                }
                else
                {
                    if (lookup.ChangedDuringScan)
                    {
                        AssessmentWebDiscovery.AddError(
                            candidate,
                            "PageItemMetadata",
                            DiscoveryGapCodes.ChangedDuringScan,
                            lookup.Failure?.Error ?? "File UniqueId changed between discovery and list-item recovery.");
                    }

                    AssessmentWebDiscovery.AddError(
                        candidate,
                        "PageItemMetadata",
                        SetupPathEvidence.LookupFailedCode(lookup.Failure?.Status ?? "Failed"),
                        lookup.Failure?.Error ?? lookup.Failure?.Status);
                    if (candidate.SiteCollectionId is Guid sid && candidate.FileUniqueId is Guid fid)
                    {
                        omittedItemFiles.Add((sid, fid));
                    }
                }
            }

            AspxPageEnricher? enricher = new AspxPageEnricher(pnp, csom.Context, new Uri(web.SiteUrl), uri);
            if (!ClassicPageModule.Options(context.Options).HomePageOnly) await enricher.LoadRolesAsync(token);
            foreach (PhysicalFileFacts? file in
                     files.Values.Where(f => SharePointAspxUrlPolicy.IsAspxPath(f.ServerRelativeUrl)))
            {
                bool itemIdOmitted = omittedItemFiles.Contains((file.SiteCollectionId, file.FileUniqueId));
                string fullEvidenceJson = await journal.ReadOrAcquireAsync(
                    "AspxSource",
                    file.SiteCollectionId.ToString("D") + "|" + file.FileUniqueId.ToString("D"),
                    () => enricher.ReadAsync(file, token, itemIdOmitted),
                    token,
                    json => IsSettledSource(
                        System.Text.Json.JsonSerializer.Deserialize<AspxPageEvidence>(json)!.SourceReadState)
                        ? AcquisitionStatus.Complete
                        : AcquisitionStatus.Partial);
                // Keep raw OriginalBytes only once in the dedicated AspxSource observation; FileInventory carries
                // compact role/read-state metadata so large Webs never embed multi-MB base64 payloads.
                file.AspxEvidenceJson = StripOriginalBytes(fullEvidenceJson);
            }
        }
        catch (Exception error) when (PnP.Scanning.Core.Storage.StorageExceptionClassifier.IsAcquisitionFailure(error, token))
        {
            Serilog.Log.Warning(error, "ASPX enrichment context failed for {WebUrl}; retaining discovered files", uri);
            foreach (PhysicalFileFacts? file in files.Values.Where(f =>
                         SharePointAspxUrlPolicy.IsAspxPath(f.ServerRelativeUrl) && f.AspxEvidenceJson == null))
                file.AspxEvidenceJson = System.Text.Json.JsonSerializer.Serialize(
                    new AspxPageEvidence(
                        "Failed",
                        null,
                        null,
                        "Unresolved",
                        null,
                        AssessmentWebDiscovery.ErrorDetail(error),
                        null,
                        null,
                        null,
                        null,
                        "Failed",
                        DateTime.UtcNow));
        }

        token.ThrowIfCancellationRequested();
        return new(
            web.SiteUrl,
            web.WebUrl,
            rows.Values.OrderBy(x => x.RecordKey, StringComparer.Ordinal).ToArray(),
            files.Values.OrderBy(x => x.SiteCollectionId).ThenBy(x => x.FileUniqueId).ToArray());
    }

    /// <summary>Strips OriginalBytes from AspxEvidenceJson so WebFileInventory never embeds raw ASPX payloads.</summary>
    internal static string StripOriginalBytes(string evidenceJson)
    {
        AspxPageEvidence? evidence = System.Text.Json.JsonSerializer.Deserialize<AspxPageEvidence>(evidenceJson);
        return evidence?.OriginalBytes == null
            ? evidenceJson
            : System.Text.Json.JsonSerializer.Serialize(evidence with { OriginalBytes = null });
    }
}