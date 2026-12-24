using PnP.Scanning.Core.ClassicPages.Analysis.Page;
using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
using PnP.Scanning.Core.ClassicPages.Collection.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.ClassicPages.Analysis.Module;
using PnP.Scanning.Core.Pipeline.Collection.Module;
#nullable enable
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Dataflow;
using PnP.Scanning.Core.ClassicPages.Contracts.List;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.ClassicPages.Contracts.Site;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;


namespace PnP.Scanning.Core.ClassicPages.Collection.Module;

/// <summary>
/// Acquires object facts and discovery evidence with durable receipts; only analysis decides which objects become Pages.
/// </summary>
internal sealed class ClassicContentCollectionModule(
    Func<CollectionContext, CancellationToken, Task<IClassicContentReader>>? online = null,
    long aggregateInlineScopeByteLimit = 256 * 1024)
    : ICollectionModule, ICollectionSnapshotValidator
{
    internal const string FindingSites = "Finding sites";
    internal const string ReadingSites = "Reading sites";
    internal const string ReadingUsage = "Reading usage data";
    private Guid assessmentId;
    public string ModuleKey => ClassicPageModule.Key;
    public string InputVersion => ClassicPageModule.InputVersion;

    /// <summary>
    /// Freezes typed Web scopes, then acquires each Web's file inventory, file enrichment, selected items, and audit receipts.
    /// Reports site collections expanded, then Webs read out of the frozen total, as live progress.
    /// The usage queries are sent once the scope is frozen and are checked while the Webs are read.
    /// </summary>
    public async IAsyncEnumerable<CollectionRecord> CollectAsync(
        CollectionContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        assessmentId = context.AssessmentId;
        Action<PhaseProgress>? report = context.Progress;
        report?.Invoke(new(FindingSites));
        AcquisitionJournal journal = new(context);
        await journal.InitializeAsync(cancellationToken);
        await using IClassicContentReader reader = online == null
            ? new ClassicContentReader(context, await context.Environment.OpenAsync(context.Options, cancellationToken))
            : await online(context, cancellationToken);
        ClassicCollectionScope selection = await journal.ReadOrAcquireAsync(
            "CollectionPlan",
            "assessment",
            () => reader.ReadSiteSelectionAsync(ClassicPageModule.Options(context.Options), cancellationToken),
            cancellationToken);
        List<SiteCollectionScope> siteCollections = [];
        int siteCollectionsRead = 0;
        int websTotal = 0;
        long cumulativeInlineScopeBytes = 0;
        bool anySiteDetailsDeferred = false;
        bool anySiteWebsDeferred = false;
        const int inlineSiteEntryByteLimit = 16 * 1024;
        // Reserve 128 bytes for scope-level deferral flags so total inline details + Web catalogs across ALL sites
        // stay within the 256 KiB budget even on large tenants with tens of thousands of Webs.
        long inlineAggregateBudget = Math.Max(128L, aggregateInlineScopeByteLimit - 128L);
        foreach (string siteCollectionUrl in selection.SiteCollectionUrls)
        {
            SiteCollectionScope siteScope = await journal.ReadOrAcquireAsync(
                "SiteCollectionScope",
                siteCollectionUrl.ToLowerInvariant(),
                () => reader.ReadWebScopesAsync(siteCollectionUrl, cancellationToken),
                cancellationToken,
                value => AcquisitionJournal.Status(value.State),
                value => value.State.Error);
            if (siteScope.Webs.Any(web => !string.Equals(
                    web.SiteCollectionUrl,
                    siteCollectionUrl,
                    StringComparison.OrdinalIgnoreCase)))
                throw new SnapshotIntegrityException("A Web scope belongs to a different site collection.");
            websTotal += siteScope.Webs.Length;

            bool hasInlineDetails =
                !string.IsNullOrEmpty(siteScope.State.Error) ||
                (siteScope.Evidence != null && siteScope.Evidence.Length > 0);
            bool hasInlineWebs = siteScope.Webs.Length > 0;
            bool deferDetailsToReceipt = false;
            bool deferWebsToReceipt = false;

            if (hasInlineDetails || hasInlineWebs)
            {
                SiteCollectionScope minimalBase = siteScope with
                {
                    Webs = [],
                    State = siteScope.State with { Error = null },
                    Evidence = [],
                    DetailsInReceipt = false,
                };
                long baseBytes = MeasureUtf8JsonBytes(minimalBase);

                if (hasInlineDetails)
                {
                    SiteCollectionScope detailOnly = minimalBase with
                    {
                        State = siteScope.State,
                        Evidence = siteScope.Evidence,
                    };
                    long detailBytes = Math.Max(0L, MeasureUtf8JsonBytes(detailOnly) - baseBytes);
                    deferDetailsToReceipt =
                        detailBytes > inlineSiteEntryByteLimit ||
                        cumulativeInlineScopeBytes + detailBytes > inlineAggregateBudget;
                    if (!deferDetailsToReceipt)
                        cumulativeInlineScopeBytes += detailBytes;
                    else
                        anySiteDetailsDeferred = true;
                }

                if (hasInlineWebs)
                {
                    SiteCollectionScope websOnly = minimalBase with { Webs = siteScope.Webs };
                    long websBytes = Math.Max(0L, MeasureUtf8JsonBytes(websOnly) - baseBytes);
                    deferWebsToReceipt =
                        websBytes > inlineSiteEntryByteLimit ||
                        cumulativeInlineScopeBytes + websBytes > inlineAggregateBudget;
                    if (!deferWebsToReceipt)
                        cumulativeInlineScopeBytes += websBytes;
                    else
                        anySiteWebsDeferred = true;
                }
            }

            SiteCollectionScope storedSite = siteScope;
            if (deferDetailsToReceipt)
                storedSite = storedSite with
                {
                    State = storedSite.State with { Error = null },
                    Evidence = [],
                    DetailsInReceipt = false,
                };
            if (deferWebsToReceipt)
                storedSite = storedSite with { Webs = [] };
            siteCollections.Add(storedSite);
            report?.Invoke(
                new(FindingSites, ++siteCollectionsRead, selection.SiteCollectionUrls.Length, "site collections"));
        }

        ClassicCollectionScope scope = selection with
        {
            SiteCollections = siteCollections.ToArray(),
            SiteDetailsDeferredToReceipts = anySiteDetailsDeferred,
            SiteWebsDeferredToReceipts = anySiteWebsDeferred,
        };
        // Emit CollectionScopeV2 whenever any site's Error/Evidence/Webs are deferred to SiteCollectionScope receipts
        // so downlevel analyzers that read only CollectionScope:assessment fail closed instead of silently losing
        // deferred PolicyExcluded/discovery evidence or Web catalogs.
        string scopeKind = anySiteDetailsDeferred || anySiteWebsDeferred
            ? ClassicCollectionScope.DeferredScopeKind
            : ClassicCollectionScope.InlineScopeKind;
        ClassicCollectionScope? existingScope =
            await journal.TryReadAsync<ClassicCollectionScope>(ClassicCollectionScope.DeferredScopeKind, "assessment", cancellationToken) ??
            await journal.TryReadAsync<ClassicCollectionScope>(ClassicCollectionScope.InlineScopeKind, "assessment", cancellationToken);
        scope = existingScope ?? await journal.ReadOrAcquireAsync(
            scopeKind,
            "assessment",
            () => Task.FromResult(scope),
            cancellationToken);
        // The audit service takes minutes to answer a usage query. The queries are sent before the first Web is
        // read and checked while the Webs are read, so that wait runs beside the reading. A new assessment has
        // signed in to find its Webs by now, so the usage read asks for its access after that sign-in.
        await using BackgroundRead? usage = scope.Options.SkipUsageInformation
            ? null
            : BackgroundRead.Start(token => reader.CollectAuditAsync(scope, journal, token), cancellationToken);
        int websRead = 0;
        object progressGate = new();
        report?.Invoke(new(ReadingSites, 0, websTotal, "webs"));
        ActionBlock<WebScope> workers = new(
            async webScope =>
            {
                await CollectWebAsync(webScope, scope, reader, journal, cancellationToken);
                // Count and report under one lock so parallel Webs never publish a lower count after a higher one.
                lock (progressGate) report?.Invoke(new(ReadingSites, ++websRead, websTotal, "webs"));
            },
            new ExecutionDataflowBlockOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = context.Options.Threads,
                BoundedCapacity = Math.Max(1, context.Options.Threads * 2),
            });
        try
        {
            bool stopped = false;
            if (scope.SiteWebsDeferredToReceipts)
            {
                // Stream all SiteCollectionScope receipts once in byte-bounded SQLite prefix batches instead of
                // issuing one non-pooled point lookup per deferred site.
                await foreach (SiteCollectionScope receipt in journal.StreamKindAsync<SiteCollectionScope>(
                                   "SiteCollectionScope",
                                   cancellationToken))
                {
                    foreach (WebScope webScope in receipt.Webs)
                    {
                        if (!await workers.SendAsync(webScope, cancellationToken))
                        {
                            stopped = true;
                            break;
                        }
                    }

                    if (stopped) break;
                }
            }
            else
            {
                foreach (SiteCollectionScope siteEntry in scope.SiteCollections)
                {
                    foreach (WebScope webScope in siteEntry.Webs)
                    {
                        if (!await workers.SendAsync(webScope, cancellationToken))
                        {
                            stopped = true;
                            break;
                        }
                    }

                    if (stopped) break;
                }
            }
        }
        finally
        {
            workers.Complete();
            await workers.Completion;
        }

        if (usage != null)
        {
            // The Webs are read. What is left is the wait for usage queries that are still running.
            if (!usage.IsCompleted) report?.Invoke(new(ReadingUsage));
            await usage.WaitAsync();
        }

        yield return new(null, VersionedJson.From(new { stage = "ClassicObjectCollectionComplete" }));
    }

    /// <summary>
    /// Acquires one fixed Web's identity, file inventory, optional enrichment and paged native items with durable receipts.
    /// </summary>
    private static async Task CollectWebAsync(
        WebScope webScope,
        ClassicCollectionScope scope,
        IClassicContentReader reader,
        AcquisitionJournal journal,
        CancellationToken cancellationToken)
    {
        string webKey = CollectionJson.WebKey(webScope.SiteCollectionUrl, webScope.WebUrl);
        WebFacts identity = await journal.ReadOrAcquireAsync(
            "WebIdentity",
            webKey,
            async () =>
            {
                try
                {
                    return await reader.ReadIdentityAsync(webScope, cancellationToken);
                }
                catch (Exception error) when (IsAcquisitionFailure(error, cancellationToken))
                {
                    return UnavailableWeb(webScope, Guid.Empty, Guid.Empty, ClassicContentReader.Failure(error));
                }
            },
            cancellationToken,
            value => AcquisitionJournal.Status(value.State),
            value => value.State.Error);
        WebFileInventory inventory = identity.State.Succeeded
            ? await journal.ReadOrAcquireAsync(
                "FileInventory",
                webKey,
                () => reader.ReadFileInventoryAsync(identity, journal, cancellationToken),
                cancellationToken,
                FileInventoryStatus,
                FileInventoryError)
            : new(webScope.SiteCollectionUrl, webScope.WebUrl, [], []);
        WebFacts web = await journal.ReadOrAcquireAsync(
            "WebFacts",
            webKey,
            async () =>
            {
                if (!identity.State.Succeeded) return identity;
                try
                {
                    return await reader.ReadWebFactsAsync(webScope, cancellationToken);
                }
                catch (Exception error) when (IsAcquisitionFailure(error, cancellationToken))
                {
                    return UnavailableWeb(
                        webScope,
                        identity.SiteCollectionId,
                        identity.WebId,
                        ClassicContentReader.Failure(error));
                }
            },
            cancellationToken,
            value => AcquisitionJournal.Status(value.State),
            value => value.State.Error);
        if (scope.ClassicComponentsRequested)
            await journal.ReadOrAcquireAsync(
                "ClassicComponents",
                webKey,
                async () =>
                {
                    if (!web.State.Succeeded) return UnavailableComponents(web, web.State);
                    try
                    {
                        return await reader.ReadClassicComponentsAsync(web, cancellationToken);
                    }
                    catch (Exception error) when (IsAcquisitionFailure(error, cancellationToken))
                    {
                        return UnavailableComponents(web, ClassicContentReader.Failure(error));
                    }
                },
                cancellationToken,
                value => AcquisitionJournal.Status(value.State),
                value => value.State.Error);
        HashSet<(Guid SiteCollectionId, Guid FileUniqueId)> listViewsAndForms = ListViewsAndForms(inventory);
        foreach (DiscoveryEvidence candidate in inventory.Evidence.Where(evidence =>
                     evidence.RowType == DiscoveryRowType.Page))
            await journal.ReadOrAcquireAsync(
                "FileEnrichment",
                webKey + "|" + candidate.RecordKey,
                async () =>
                {
                    if (!web.State.Succeeded)
                        return FilePageSourceReader.UnavailableFileEnrichment(web, candidate, web.State);
                    if (IsListViewOrFormWithoutItem(candidate, listViewsAndForms))
                        return FilePageSourceReader.ListViewOrFormEnrichment(web, candidate);
                    try
                    {
                        return await reader.ReadFileEnrichmentAsync(
                            web,
                            candidate,
                            scope.Options.SkipUserInformation,
                            cancellationToken);
                    }
                    catch (Exception error) when (IsAcquisitionFailure(error, cancellationToken))
                    {
                        return FilePageSourceReader.UnavailableFileEnrichment(
                            web,
                            candidate,
                            ClassicContentReader.Failure(error));
                    }
                },
                cancellationToken,
                FileEnrichmentStatus,
                value => value.MetadataState.Error ?? value.WebPartsState.Error);
        WebListItemQueries queries = await journal.ReadOrAcquireAsync(
            "ListItemQueries",
            webKey,
            async () =>
            {
                if (!web.State.Succeeded) return new(web.SiteUrl, web.WebUrl, [], web.State);
                if (scope.Options.HomePageOnly) return new(web.SiteUrl, web.WebUrl, [], SourceReadState.NotAttempted);
                try
                {
                    return await reader.ReadListItemQueriesAsync(web, cancellationToken);
                }
                catch (Exception error) when (IsAcquisitionFailure(error, cancellationToken))
                {
                    return new(web.SiteUrl, web.WebUrl, [], ClassicContentReader.Failure(error));
                }
            },
            cancellationToken,
            value => AcquisitionJournal.Status(value.State),
            value => value.State.Error);
        foreach (ListItemQueryScope query in queries.Queries)
        {
            string? continuation = null;
            int ordinal = 0;
            HashSet<string> continuations = new(StringComparer.Ordinal);
            do
            {
                int batchOrdinal = ordinal++;
                string? requestContinuation = continuation;
                ListItemBatch batch = await journal.ReadOrAcquireAsync(
                    "ListItems",
                    webKey + "|" + query.ListId.ToString("D") + "|" + batchOrdinal,
                    async () =>
                    {
                        try
                        {
                            return (await reader.ReadListItemBatchAsync(
                                    web,
                                    query,
                                    requestContinuation,
                                    scope.Options.SkipUserInformation,
                                    cancellationToken)) with
                                {
                                    PageOrdinal = batchOrdinal, PagingToken = requestContinuation
                                };
                        }
                        catch (Exception error) when (IsAcquisitionFailure(error, cancellationToken))
                        {
                            return new(
                                web.SiteUrl,
                                web.WebUrl,
                                query.ListId,
                                query.ListTitle,
                                query.ListUrl,
                                [],
                                null,
                                ClassicContentReader.Failure(error),
                                query.QueryKind,
                                query.ListTemplate,
                                query.DisplayFormUrl,
                                batchOrdinal,
                                requestContinuation,
                                query.ContentTypeForms);
                        }
                    },
                    cancellationToken,
                    value => AcquisitionJournal.Status(value.State),
                    value => value.State.Error);
                continuation = batch.NextPage;
                if (continuation != null && !continuations.Add(continuation))
                    throw new SnapshotIntegrityException("List-item pagination repeated a continuation.");
            } while (continuation != null);
        }
    }

    /// <summary>
    /// Limits the retained-component boundary to source acquisition faults; cancellation, local storage and
    /// snapshot-integrity errors still stop the assessment.
    /// </summary>
    private static bool IsAcquisitionFailure(Exception error, CancellationToken cancellationToken) =>
        PnP.Scanning.Core.Storage.StorageExceptionClassifier.IsAcquisitionFailure(error, cancellationToken);

    /// <summary>
    /// Decides whether a web's finalized discovery inventory has an unresolved coverage gap after fallback and
    /// recovery have run. Recovered throttled requests stay Complete so they do not inflate Issues counters.
    /// </summary>
    internal static AcquisitionStatus FileInventoryStatus(WebFileInventory inventory) =>
        CoverageGapRules.AnyGap(inventory.Evidence) ? AcquisitionStatus.Partial : AcquisitionStatus.Complete;

    /// <summary>
    /// Names the latest unresolved discovery issue for a web whose finalized inventory still holds a coverage gap.
    /// </summary>
    internal static string? FileInventoryError(WebFileInventory inventory)
    {
        if (!CoverageGapRules.AnyGap(inventory.Evidence)) return null;
        DiscoveryEvidence? throttled = inventory.Evidence.FirstOrDefault(row =>
            row.RowType == DiscoveryRowType.Pagination &&
            row.DiscoveryStatus != AssessmentWebDiscovery.RecoveredStatus &&
            row.ErrorCodes != null &&
            row.ErrorCodes.Contains("json_throttle_", StringComparison.Ordinal));
        if (throttled != null)
            return "Throttling stopped a folder listing (" + throttled.ErrorCodes + "): " + throttled.Url;
        return "Discovery coverage includes incomplete listing evidence.";
    }

    /// <summary>
    /// Retains an explicit failed or denied component receipt for one Web without fabricating component rows.
    /// </summary>
    private static ClassicComponentSource UnavailableComponents(WebFacts web, SourceReadState state) =>
        new(web.SiteUrl, web.WebUrl, state, new Dictionary<string, System.Text.Json.JsonElement[]>());

    /// <summary>
    /// Names the files of one Web that its inventory recorded as a registered list view or list form.
    /// </summary>
    internal static HashSet<(Guid SiteCollectionId, Guid FileUniqueId)> ListViewsAndForms(WebFileInventory inventory)
    {
        HashSet<(Guid SiteCollectionId, Guid FileUniqueId)> files = [];
        foreach (PhysicalFileFacts file in inventory.Files ?? [])
        {
            if (file.AspxEvidenceJson == null) continue;
            // Only the two role flags are read, so the captured source bytes stay encoded.
            using System.Text.Json.JsonDocument evidence = System.Text.Json.JsonDocument.Parse(file.AspxEvidenceJson);
            if (IsTrue(evidence.RootElement, nameof(AspxPageEvidence.IsListView)) ||
                IsTrue(evidence.RootElement, nameof(AspxPageEvidence.IsListForm)))
                files.Add((file.SiteCollectionId, file.FileUniqueId));
        }

        return files;

        static bool IsTrue(System.Text.Json.JsonElement root, string name) =>
            root.ValueKind == System.Text.Json.JsonValueKind.Object &&
            root.TryGetProperty(name, out System.Text.Json.JsonElement value) &&
            value.ValueKind == System.Text.Json.JsonValueKind.True;
    }

    /// <summary>
    /// Recognizes a registered list view or list form that has no backing list item. It has no item fields to read
    /// and never becomes a Page, so its second read is recorded without contacting SharePoint. A view or form that
    /// is a list item keeps its item read, which is where its NoExecute value comes from.
    /// </summary>
    internal static bool IsListViewOrFormWithoutItem(
        DiscoveryEvidence candidate,
        HashSet<(Guid SiteCollectionId, Guid FileUniqueId)> listViewsAndForms) =>
        candidate.ListItemId == null &&
        !PnP.Scanning.Core.Discovery.SetupPathEvidence.HasCode(
            candidate.ErrorCodes,
            PnP.Scanning.Core.Discovery.SetupPathEvidence.ListItemNotReadCode) &&
        candidate.SiteCollectionId is Guid site &&
        candidate.FileUniqueId is Guid file && listViewsAndForms.Contains((site, file));

    /// <summary>
    /// Retains failed metadata and partial web-part acquisition without implying unread page content is complete.
    /// A registered list view or list form recorded without a second read is complete as recorded. A file that has no
    /// list item has no item metadata to read, so only its web parts can leave its read incomplete; a file whose list
    /// association was not observed, or that names a list this web does not hold, keeps its metadata read gap.
    /// </summary>
    internal static AcquisitionStatus FileEnrichmentStatus(FilePageEvidence source)
    {
        if (source.FileLevelOnly && source.WebPartsState.Status == ClassicAspxReadStates.NotRequested)
            return AcquisitionStatus.Complete;
        bool partsIncomplete = source.WebPartsState.Status is "Failed" or "Denied";
        if (source.FileLevelOnly && ListItemAbsenceConfirmed(source))
            return partsIncomplete ? AcquisitionStatus.Partial : AcquisitionStatus.Complete;
        if (!source.MetadataState.Succeeded) return AcquisitionJournal.Status(source.MetadataState);
        return partsIncomplete
            ? AcquisitionStatus.Partial
            : AcquisitionStatus.Complete;
    }

    /// <summary>
    /// Checks whether a file read at file level has no list item by its nature, as the page assessment decides it
    /// (<c>list_association_absent</c> or <c>list_item_absent</c>): it names a list this web holds and has no item
    /// there (and its listing actually requested list item metadata rather than omitting it), or it names no list and
    /// lies outside every list's root folder.
    /// </summary>
    internal static bool ListItemAbsenceConfirmed(FilePageEvidence source) =>
        !source.ListItemMetadataOmitted &&
        (source.ListId != null
            ? source.OwningListMatched == true
            : source.ListRootFolderUrls is not { Length: > 0 });

    /// <summary>
    /// Validates relationships across the exact committed object receipts one Web at a time without loading the tenant into RAM.
    /// </summary>
    public async Task ValidateAsync(ICollectionJournal journal, CancellationToken cancellationToken)
    {
        async IAsyncEnumerable<byte[]?> ReadPrefix(
            string prefix,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (CollectedObservation item in journal.ReadByPrefixAsync(prefix, ct))
                yield return item.RawBytes;
        }

        ClassicWebStreaming.ObservationSource source = ClassicWebStreaming.ObservationSource.Create(
            async (id, ct) => (await journal.TryReadByIdentityAsync(id, ct))?.RawBytes,
            ReadPrefix,
            ct => journal.StreamHeadersAsync(ct));
        _ = await ClassicWebStreaming.ValidateAsync(source, assessmentId, cancellationToken);
    }

    /// <summary>
    /// Retains an unavailable Web read under its fixed locator and observed template; it never creates physical file identity.
    /// </summary>
    private static WebFacts UnavailableWeb(WebScope scope, Guid siteId, Guid webId, SourceReadState state) =>
        new(
            scope.SiteCollectionUrl,
            scope.WebUrl,
            scope.WebTemplate,
            siteId,
            webId,
            default,
            [],
            [],
            null,
            SourceReadState.NotAttempted,
            null,
            SourceReadState.NotAttempted,
            null,
            0,
            null,
            SourceReadState.NotAttempted,
            state);

    private static long MeasureUtf8JsonBytes<T>(T value)
    {
        using CountingStream counter = new();
        System.Text.Json.JsonSerializer.Serialize(counter, value);
        return counter.Length;
    }

    private sealed class CountingStream : Stream
    {
        private long length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => length;
        public override long Position { get => length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => length += count;
        public override void Write(ReadOnlySpan<byte> buffer) => length += buffer.Length;
    }
}