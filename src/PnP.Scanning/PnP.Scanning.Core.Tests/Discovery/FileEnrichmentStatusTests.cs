using FluentAssertions;
using PnP.Scanning.Core.ClassicPages.Collection.Module;
using PnP.Scanning.Core.ClassicPages.Collection.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
using PnP.Scanning.Core.Pipeline.Collection.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using Xunit;

namespace PnP.Scanning.Core.Tests.Discovery;

/// <summary>
/// The status the collection records for the read of a page, which the Issues column of <c>list</c> counts as a read
/// incomplete when it is not Complete. A page that has no list item has no item metadata to read; only a read that
/// could have happened and did not is incomplete.
/// </summary>
public sealed class FileEnrichmentStatusTests
{
    private static readonly SourceReadState Failed = new("Failed", "ServerException: the web parts could not be read");

    /// <summary>Builds the evidence of one page read at file level, or with its list item.</summary>
    private static FilePageEvidence Page(
        bool fileLevelOnly,
        SourceReadState metadata,
        SourceReadState webParts,
        Guid? listId = null,
        bool? owningListMatched = null,
        string[] listRoots = null) =>
        new(
            "https://contoso.sharepoint.com/sites/a",
            "/",
            "page:a",
            listId,
            null,
            null,
            new(),
            new(),
            [],
            metadata,
            webParts,
            null,
            SourceReadState.NotAttempted,
            FileLevelOnly: fileLevelOnly,
            ListRootFolderUrls: listRoots,
            OwningListMatched: owningListMatched);

    /// <summary>
    /// A page outside any list, and a page in a list that has no item for it, are read completely when their web parts
    /// were read or not needed, and incompletely only when their web parts could not be read.
    /// </summary>
    [Fact]
    public void A_page_without_a_list_item_is_incomplete_only_when_its_web_parts_could_not_be_read()
    {
        Guid library = Guid.NewGuid();
        foreach (FilePageEvidence page in new[]
                 {
                     Page(true, SourceReadState.NotAttempted, SourceReadState.Complete, listRoots: []),
                     Page(true, SourceReadState.NotAttempted, SourceReadState.Complete),
                     Page(true, SourceReadState.NotAttempted, SourceReadState.Complete, library, true),
                 })
        {
            ClassicContentCollectionModule.FileEnrichmentStatus(page).Should().Be(AcquisitionStatus.Complete);
            ClassicContentCollectionModule.FileEnrichmentStatus(page with { WebPartsState = SourceReadState.NotAttempted })
                .Should()
                .Be(AcquisitionStatus.Complete, "a page served from a list view or form template has no web parts read");
            ClassicContentCollectionModule.FileEnrichmentStatus(page with { WebPartsState = Failed })
                .Should()
                .Be(AcquisitionStatus.Partial);
            ClassicContentCollectionModule.FileEnrichmentStatus(page with { WebPartsState = new("Denied", "403") })
                .Should()
                .Be(AcquisitionStatus.Partial);
        }
    }

    /// <summary>
    /// A page inside a loaded list whose list association was not observed, and a page that names a list this web does
    /// not hold, keep their metadata read gap.
    /// </summary>
    [Fact]
    public void A_page_whose_list_item_may_exist_keeps_its_read_gap()
    {
        FilePageEvidence insideAList = Page(
            true,
            SourceReadState.NotAttempted,
            SourceReadState.Complete,
            listRoots: ["/sites/a/Shared Documents"]);
        FilePageEvidence unmatchedList =
            Page(true, SourceReadState.NotAttempted, SourceReadState.Complete, Guid.NewGuid(), false);

        ClassicContentCollectionModule.FileEnrichmentStatus(insideAList).Should().Be(AcquisitionStatus.NotAttempted);
        ClassicContentCollectionModule.FileEnrichmentStatus(unmatchedList).Should().Be(AcquisitionStatus.NotAttempted);
        ClassicContentCollectionModule.ListItemAbsenceConfirmed(insideAList).Should().BeFalse();
        ClassicContentCollectionModule.ListItemAbsenceConfirmed(unmatchedList).Should().BeFalse();
    }

    /// <summary>
    /// H4: A library page found only by a reduced listing that omitted ListItemAllFields has ListId matched and
    /// ListItemId null, yet its backing item absence is NOT confirmed — it keeps its metadata read gap.
    /// </summary>
    [Fact]
    public void A_list_owned_page_whose_list_item_metadata_was_omitted_keeps_its_read_gap()
    {
        FilePageEvidence omitted = Page(
            true,
            new SourceReadState("NotAttempted", "ListItemAllFields omitted"),
            SourceReadState.Complete,
            Guid.NewGuid(),
            owningListMatched: true) with { ListItemMetadataOmitted = true };

        ClassicContentCollectionModule.ListItemAbsenceConfirmed(omitted).Should().BeFalse();
        ClassicContentCollectionModule.FileEnrichmentStatus(omitted).Should().Be(AcquisitionStatus.NotAttempted);
        ClassicContentCollectionModule.FileEnrichmentStatus(omitted with { MetadataState = Failed })
            .Should()
            .Be(AcquisitionStatus.Failed);
    }

    /// <summary>
    /// R2 #2: A reduced-listing item-backed page whose item ID is still omitted is never classified as a registered
    /// list view solely due to a hidden view registration, and IsListViewOrFormWithoutItem does not bypass recovery.
    /// </summary>
    [Fact]
    public void Hidden_list_view_does_not_exclude_a_page_with_omitted_list_item_id()
    {
        Guid listId = Guid.NewGuid();
        Guid siteId = Guid.NewGuid();
        Guid fileId = Guid.NewGuid();
        AspxPageEnricher.ViewRegistration[] hiddenOnOwner = [new(listId, Hidden: true)];

        // R3 #4: Confirmed non-item (false) -> true; confirmed item (true) -> false; omitted (null) -> undecided (null),
        // never a definitive non-view classification.
        AspxPageEnricher.ClassifyListViewPage(hiddenOnOwner, listId, isListItem: false).Should().BeTrue();
        AspxPageEnricher.ClassifyListViewPage(hiddenOnOwner, listId, isListItem: true).Should().BeFalse();
        AspxPageEnricher.ClassifyListViewPage(hiddenOnOwner, listId, isListItem: null).Should().BeNull();
        AspxPageEnricher.IsListViewPage(hiddenOnOwner, listId, isListItem: null).Should().BeFalse();
        PnP.Scanning.Core.ClassicPages.Analysis.Page.AspxPageClassifier
            .Classify("System.Web.UI.Page", null, null, false, false)
            .Reason.Should().Be("RoleEvidenceIncomplete");

        DiscoveryEvidence omittedCandidate = new()
        {
            SiteCollectionId = siteId,
            FileUniqueId = fileId,
            ListId = listId,
            ListItemId = null,
            ErrorCodes = PnP.Scanning.Core.Discovery.SetupPathEvidence.ListItemNotReadCode,
        };
        HashSet<(Guid, Guid)> viewsAndForms = [(siteId, fileId)];
        ClassicContentCollectionModule.IsListViewOrFormWithoutItem(omittedCandidate, viewsAndForms).Should().BeFalse();
    }

    /// <summary>
    /// R3 #1 &amp; #2: Structural item absence is confirmed ONLY on explicit ServerObjectIsNull; every exception
    /// (including SPException / HRESULT -2146232832, which SharePoint also uses for unrelated errors) stays unresolved,
    /// and a File.UniqueId mismatch during recovery is rejected as changed_during_scan.
    /// </summary>
    [Fact]
    public void Unrelated_server_error_and_file_replacement_never_confirm_absence_or_cross_link_items()
    {
        // R3 #1: -2146232832 (also standard ApplicationException / missing form digest HRESULT) stays unresolved.
        Exception hresultCollision = new ApplicationException("The security validation for this page is invalid.");
        var fromCollision = FilePageSourceReader.ClassifyLookupException(hresultCollision);
        fromCollision.ConfirmedAbsent.Should().BeFalse();
        fromCollision.ListItemId.Should().BeNull();
        fromCollision.Failure.Should().NotBeNull();
        fromCollision.Failure!.Succeeded.Should().BeFalse();

        // R3 #2: Replacement file at the same URL has a different File.UniqueId -> reject as changed_during_scan.
        Guid originalFileId = Guid.NewGuid();
        Guid replacementFileId = Guid.NewGuid();
        var replaced = FilePageSourceReader.ValidateRecoveredFileIdentity(
            originalFileId,
            fileExists: true,
            observedFileUniqueId: replacementFileId,
            itemIsNull: false,
            itemId: 99);
        replaced.ListItemId.Should().BeNull();
        replaced.ConfirmedAbsent.Should().BeFalse();
        replaced.ChangedDuringScan.Should().BeTrue();
        replaced.Failure.Should().NotBeNull();
        replaced.Failure!.Error.Should().Contain("changed_during_scan");

        // Matching GUID + explicit item ServerObjectIsNull confirms structural absence.
        var confirmedAbsent = FilePageSourceReader.ValidateRecoveredFileIdentity(
            originalFileId,
            fileExists: true,
            observedFileUniqueId: originalFileId,
            itemIsNull: true,
            itemId: null);
        confirmedAbsent.ConfirmedAbsent.Should().BeTrue();
        confirmedAbsent.Failure.Should().BeNull();

        // Matching GUID + positive item ID returns the recovered item ID.
        var recovered = FilePageSourceReader.ValidateRecoveredFileIdentity(
            originalFileId,
            fileExists: true,
            observedFileUniqueId: originalFileId,
            itemIsNull: false,
            itemId: 42);
        recovered.ListItemId.Should().Be(42);
        recovered.ConfirmedAbsent.Should().BeFalse();
        recovered.Failure.Should().BeNull();

        // R4 #1: Web-part acquisition also rejects mismatched File.UniqueId and skips fallback reads after changed_during_scan.
        Action mismatchWebPart = () => PageWebPartSourceReader.ValidateObservedFileIdentity(
            originalFileId,
            fileExists: true,
            observedFileUniqueId: replacementFileId);
        mismatchWebPart.Should().Throw<InvalidDataException>().WithMessage("*changed_during_scan*");
        DiscoveryEvidence changedCandidate = new()
        {
            FileUniqueId = originalFileId,
            ErrorCodes = PnP.Scanning.Core.Discovery.DiscoveryGapCodes.ChangedDuringScan,
        };
        FilePageSourceReader.CanReadFileLevelWebParts(changedCandidate, changedDuringScan: false).Should().BeFalse();
        FilePageSourceReader.CanReadFileLevelWebParts(new DiscoveryEvidence(), changedDuringScan: true).Should().BeFalse();
    }

    /// <summary>
    /// R4 #3: A MetadataState failure carried forward from inventory does not cause WebSessionPool to discard a healthy
    /// kept connection or repeat a successful web-part read, while still retaining the metadata gap for Issues.
    /// </summary>
    [Fact]
    public async Task Carried_forward_inventory_metadata_failure_does_not_discard_healthy_session()
    {
        int sessionsOpened = 0;
        int sessionsDisposed = 0;
        int enrichmentReads = 0;
        using WebSessionPool<TrackingSession> pool = new(4);
        FilePageEvidence carried = Page(
            true,
            new SourceReadState("Denied", "403 from early inventory lookup"),
            SourceReadState.Complete,
            Guid.NewGuid(),
            owningListMatched: true) with
        {
            ListItemMetadataOmitted = true,
            MetadataFailureCarriedFromInventory = true,
        };

        ClassicContentReader.IsAcceptedFromKeptConnection(carried).Should().BeTrue();
        ClassicContentReader.IsReusableAfter(carried).Should().BeTrue();
        ClassicContentCollectionModule.FileEnrichmentStatus(carried).Should().Be(AcquisitionStatus.Denied);

        // Two sequential files on the same web reuse one session without opening a second connection or repeating reads.
        for (int i = 0; i < 2; i++)
        {
            FilePageEvidence result = await pool.ReadAsync(
                "web-1",
                _ => true,
                () =>
                {
                    sessionsOpened++;
                    return Task.FromResult(new TrackingSession(() => sessionsDisposed++));
                },
                _ =>
                {
                    enrichmentReads++;
                    return Task.FromResult(carried);
                },
                ClassicContentReader.IsAcceptedFromKeptConnection,
                ClassicContentReader.IsReusableAfter,
                CancellationToken.None);
            result.MetadataState.Status.Should().Be("Denied");
        }

        sessionsOpened.Should().Be(1);
        sessionsDisposed.Should().Be(0);
        enrichmentReads.Should().Be(2);
    }

    /// <summary>
    /// R4 #4: Omitted item metadata with an unmatched owning list derives ListItemMetadataOmitted independently of list
    /// visibility, preserves the original failure status (e.g., Denied), emits owning_list_unresolved, and suppresses
    /// contradictory list_item_absent.
    /// </summary>
    [Fact]
    public void Omitted_item_metadata_with_unmatched_list_preserves_status_and_suppresses_list_item_absent()
    {
        Guid siteId = Guid.NewGuid();
        Guid webId = Guid.NewGuid();
        Guid listId = Guid.NewGuid();
        Guid fileId = Guid.NewGuid();
        DiscoveryEvidence candidate = new()
        {
            ScanId = Guid.NewGuid(),
            SiteUrl = "https://contoso.sharepoint.com/sites/a",
            WebUrl = "/",
            RecordKey = "page:unmatched-omitted",
            RowType = DiscoveryRowType.Page,
            ScopeType = "File",
            Url = "/sites/a/Pages/missing-list.aspx",
            FileName = "missing-list.aspx",
            SiteCollectionId = siteId,
            WebId = webId,
            ListId = listId,
            FileUniqueId = fileId,
            ListItemId = null,
            SetupPath = @"SiteTemplates\STS\default.aspx",
            DiscoveryStatus = "Discovered",
            ErrorCodes = PnP.Scanning.Core.Discovery.SetupPathEvidence.ListItemNotReadCode + ";" +
                         PnP.Scanning.Core.Discovery.SetupPathEvidence.LookupFailedCode("Denied"),
            ErrorDetail = "Access denied during early item lookup",
        };

        var (omittedFlag, metadataState, carried) = FilePageSourceReader.BuildFileLevelOmissionState(
            candidate,
            listItemOmitted: true,
            itemLookupFailure: null,
            carriedFromInventory: false);

        omittedFlag.Should().BeTrue();
        metadataState.Status.Should().Be("Denied");
        carried.Should().BeTrue();

        FilePageEvidence input = Page(
            true,
            metadataState,
            SourceReadState.Complete,
            listId,
            owningListMatched: false) with
        {
            ListItemMetadataOmitted = omittedFlag,
            MetadataFailureCarriedFromInventory = carried,
        };
        ClassicContentCollectionModule.FileEnrichmentStatus(input).Should().Be(AcquisitionStatus.Denied);

        PnP.Scanning.Core.ClassicPages.Contracts.Web.WebFacts web = new(
            "https://contoso.sharepoint.com/sites/a",
            "/",
            "STS#0",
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
            SourceReadState.Complete);
        var analyzed = PnP.Scanning.Core.ClassicPages.Analysis.Page.FilePageProjection.Analyze(
            candidate.ScanId,
            web,
            candidate,
            input,
            new ClassicCollectionOptions(false, true, true, false, 14),
            new PnP.Scanning.Core.Scanners.WebPartMapping.WebPartMappingManager());

        analyzed.Discovery!.AssessmentStatus.Should().Be("Failed");
        analyzed.Discovery.ErrorCodes.Should()
            .Contain(PnP.Scanning.Core.ClassicPages.Analysis.Page.FileLevelPageProjection.OwningListUnresolvedCode)
            .And.Contain("Denied")
            .And.NotContain(PnP.Scanning.Core.ClassicPages.Analysis.Page.FileLevelPageProjection.ListItemAbsentCode);
    }

    private sealed class TrackingSession(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    /// <summary>A page read with its list item keeps the status of that read, as before.</summary>
    [Fact]
    public void A_page_read_with_its_list_item_keeps_the_status_of_that_read()
    {
        Guid library = Guid.NewGuid();
        ClassicContentCollectionModule.FileEnrichmentStatus(
                Page(false, SourceReadState.Complete, SourceReadState.NotAttempted, library, true))
            .Should()
            .Be(AcquisitionStatus.Complete);
        ClassicContentCollectionModule.FileEnrichmentStatus(Page(false, SourceReadState.Complete, Failed, library, true))
            .Should()
            .Be(AcquisitionStatus.Partial);
        ClassicContentCollectionModule.FileEnrichmentStatus(
                Page(false, SourceReadState.NotAttempted, SourceReadState.NotAttempted, library, true))
            .Should()
            .Be(AcquisitionStatus.NotAttempted);
        ClassicContentCollectionModule.FileEnrichmentStatus(
                Page(false, new("Denied", "403"), SourceReadState.NotAttempted, library, true))
            .Should()
            .Be(AcquisitionStatus.Denied);
    }
}
