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
