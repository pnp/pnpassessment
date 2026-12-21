using PnP.Scanning.Core.ClassicPages.Compatibility;
using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.Storage;
using PnP.Scanning.Core.Discovery;
using System.Net;
using System.Text.Json;
using Xunit;

namespace PnP.Scanning.Core.Tests.Discovery;

/// <summary>Proves physical folder authority, overlapping-root evidence and declaration-only enrichment without live SharePoint calls.</summary>
[Trait("Category", "ClassicDiscoveryIntegration")]
public sealed partial class SharePointLiveAspxDiscoveryProviderTests
{
    private static readonly Uri WebUrl = new("https://contoso.sharepoint.com/sites/a");
    private static readonly Guid ListId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid FolderId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const string RootPath = "/sites/a/Docs";

    /// <summary>Every observed list root is admitted regardless of classification metadata, hidden state or catalog/page template.</summary>
    [Theory]
    [InlineData(0, 100, false, false)]
    [InlineData(1, 101, true, false)]
    [InlineData(1, 116, true, true)]
    [InlineData(1, 119, false, false)]
    [InlineData(1, 850, false, false)]
    [InlineData(2, 600, true, false)]
    [InlineData(null, 100, false, false)]
    public async Task Classification_does_not_filter_authorized_physical_roots(
        int? baseType,
        int template,
        bool hidden,
        bool catalog)
    {
        using var factory = new FolderFactory();
        factory.Client.Lists = new[] { ListRow(RootPath, baseType, template, hidden, catalog) };
        factory.Client.Files[RootPath] = new[] { FileRow(1, RootPath + "/page.aspx") };
        using var provider = Provider(factory);

        var result = await TraverseAsync(provider);

        result.Records.Should()
            .ContainSingle(record => record.PhysicalLocator == RootPath + "/page.aspx" && record.ListId == ListId);
        factory.Client.Requests.Should()
            .NotContain(uri => uri.AbsolutePath.EndsWith("/items", StringComparison.OrdinalIgnoreCase));
        factory.Client.Resolutions.Should().Be(0);
    }

    /// <summary>Web-root, list-root and explicit Forms entrances retain distinct parent scopes but share each complete physical read and file fact.</summary>
    [Fact]
    public async Task Overlapping_roots_preserve_parent_evidence_without_duplicate_requests_or_files()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Files[RootPath] = new[] { FileRow(1, RootPath + "/root.aspx") };
        factory.Client.Files[RootPath + "/Forms"] = new[] { FileRow(2, RootPath + "/Forms/DispForm.aspx") };
        factory.Client.Folders[RootPath] = new[] { FolderRow(RootPath + "/Forms"), FolderRow(RootPath + "/Deep") };
        factory.Client.Folders[RootPath + "/Deep"] = new[] { FolderRow(RootPath + "/Deep/Deeper") };
        factory.Client.Files[RootPath + "/Deep/Deeper"] = new[] { FileRow(3, RootPath + "/Deep/Deeper/custom.aspx") };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        (List<DiscoveryScopeRegistration> Scopes, List<RawDiscoveryRecord> Records) result =
            await TraverseAsync(provider);

        result.Scopes.GroupBy(scope => scope.ScopeKey).Should().OnlyContain(group => group.Count() == 1);
        result.Scopes.Where(scope => scope.Locator == RootPath + "/Forms")
            .Select(scope => scope.ParentScopeKey)
            .Distinct()
            .Should()
            .HaveCountGreaterThan(1);
        result.Records.Should().HaveCount(3).And.OnlyContain(record => record.ListId == ListId);
        result.Records.Select(record => record.FileUniqueId).Should().OnlyHaveUniqueItems();
        foreach (IGrouping<string, Uri> group in factory.Client.Requests.Where(IsFolderCollection)
                     .GroupBy(uri => uri.AbsoluteUri))
        {
            group.Should().ContainSingle();
        }

        AspxSurfaceDenominatorRow[] reused = provider.ReferenceCollector.ReadSurfaceEvidence()
            .Where(row => row.ActualMethod == "CACHE")
            .ToArray();
        reused.Should()
            .NotBeEmpty()
            .And.OnlyContain(row =>
                row.ParentScopeKey != null && row.EvidenceRefs.Any(value => value.StartsWith(
                    "reused-surface=",
                    StringComparison.Ordinal)));
        foreach (AspxSurfaceDenominatorRow row in reused)
        {
            string sourceId =
                row.EvidenceRefs.Single(value => value.StartsWith("reused-surface=", StringComparison.Ordinal))[15..];
            provider.ReferenceCollector.ReadSurfaceEvidence()
                .Should()
                .Contain(source =>
                    source.SurfaceId == sourceId && source.PaginationChainHash == row.PaginationChainHash);
            provider.ReferenceCollector.ReadPaginationEvidence()
                .Should()
                .Contain(receipt => receipt.CollectionScopeKey == sourceId);
        }
    }

    /// <summary>Both folder collections drain every continuation before aliases may reuse their successful coverage proof.</summary>
    [Fact]
    public async Task Files_and_folders_pagination_is_retained_and_reused_without_reissuing_HTTP()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.Files[RootPath] =
            new[] { FileRow(1, RootPath + "/first.aspx"), FileRow(2, RootPath + "/second.aspx") };
        factory.Client.Folders[RootPath] = new[] { FolderRow(RootPath + "/One"), FolderRow(RootPath + "/Two") };
        factory.Client.PageRootCollections = true;
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);

        (List<DiscoveryScopeRegistration> Scopes, List<RawDiscoveryRecord> Records) result =
            await TraverseAsync(provider);

        result.Records.Should().HaveCount(2);
        factory.Client.Requests.Count(uri => FolderPath(uri) == RootPath && uri.AbsolutePath.EndsWith("/Files"))
            .Should()
            .Be(3);
        factory.Client.Requests.Count(uri => FolderPath(uri) == RootPath && uri.AbsolutePath.EndsWith("/Folders"))
            .Should()
            .Be(2);
        IGrouping<string, AspxPaginationPageReceipt>[] paged = provider.ReferenceCollector.ReadPaginationEvidence()
            .GroupBy(receipt => receipt.CollectionScopeKey)
            .Where(group => group.Count() > 1)
            .ToArray();
        paged.Should().HaveCount(2);
        paged.Select(group => group.Count()).Should().BeEquivalentTo(new[] { 3, 2 });
        foreach (IGrouping<string, AspxPaginationPageReceipt> receipts in paged)
        {
            AspxPaginationPageReceipt[] ordered = receipts.OrderBy(receipt => receipt.PageOrdinal).ToArray();
            for (int index = 1; index < ordered.Length; index++)
            {
                ordered[index - 1].NextTokenHash.Should().Be(ordered[index].RequestTokenHash);
            }

            ordered[^1].TerminalFlag.Should().BeTrue();
            AspxPaginationContract.Validate(ordered, DiscoveryTerminalOutcome.Complete).GapCodes.Should().BeEmpty();
        }
    }

    /// <summary>Forms, Views, default-display, CT-display and full-inventory welcome locators are references even if file resolution could succeed.</summary>
    [Fact]
    public async Task Metadata_only_references_never_mint_physical_inventory()
    {
        using var factory = new FolderFactory();
        factory.Client.ReferencePath = RootPath + "/metadata-only.aspx";
        factory.Client.WelcomePage = "Docs/metadata-only.aspx";
        using var provider = Provider(factory);

        var result = await TraverseAsync(provider);

        result.Records.Should().BeEmpty();
        factory.Client.Resolutions.Should().Be(0);
        var references = provider.ReferenceCollector.ReadReferenceEvidence();
        references.Should().Contain(reference => reference.SourceKind == AspxReferenceSourceKinds.ListForm);
        references.Should().Contain(reference => reference.SourceKind == AspxReferenceSourceKinds.ListView);
        references.Should()
            .Contain(reference => reference.SourceKind == AspxReferenceSourceKinds.ListDefaultDisplayForm);
        references.Should()
            .Contain(reference => reference.SourceKind == AspxReferenceSourceKinds.ContentTypeDisplayForm &&
                                  reference.ContentTypeId == "0x0101");
        references.Should().Contain(reference => reference.SourceKind == AspxReferenceSourceKinds.WebWelcomePage);
        references.Should()
            .OnlyContain(reference => reference.LinkedFileUniqueId == null &&
                                      reference.Disposition == AspxReferenceDispositions.Declared);
    }

    /// <summary>Optional role metadata failures retain denied evidence without preventing the independent physical folder census.</summary>
    [Fact]
    public async Task Optional_metadata_failure_does_not_block_physical_folder_census()
    {
        using var factory = new FolderFactory();
        factory.Client.DenyExpandedLists = true;
        factory.Client.DenyReferences = true;
        factory.Client.ThrowWelcome = true;
        factory.Client.Files[RootPath] = new[] { FileRow(1, RootPath + "/physical.aspx") };
        using var provider = Provider(factory);

        var result = await TraverseAsync(provider);

        result.Records.Should().ContainSingle(record => record.PhysicalLocator == RootPath + "/physical.aspx");
        provider.ReferenceCollector.ReadSurfaceEvidence()
            .Should()
            .Contain(row =>
                row.RequiredAdapter == "AllListsAuthority" && row.TerminalOutcome == DiscoveryTerminalOutcome.Denied);
        provider.ReferenceCollector.ReadSurfaceEvidence()
            .Should()
            .Contain(row =>
                row.RequiredAdapter == "PhysicalListsAuthorityFallback" &&
                row.TerminalOutcome == DiscoveryTerminalOutcome.Complete);
        provider.ReferenceCollector.ReadReferenceEvidence()
            .Should()
            .Contain(row =>
                row.SourceKind == AspxReferenceSourceKinds.WebWelcomePage &&
                row.Disposition == AspxReferenceDispositions.ReferenceUnavailable);
        provider.ReferenceCollector.ReadSurfaceEvidence()
            .Should()
            .Contain(row =>
                row.RequiredAdapter == "AllListViewsAuthority" &&
                row.TerminalOutcome == DiscoveryTerminalOutcome.Denied);
    }

    /// <summary>The explicit Forms entry uses its observed physical folder GUID, not the owning list root GUID.</summary>
    [Fact]
    public async Task Forms_folder_identity_is_observed_independently_of_list_root_identity()
    {
        var formsId = Guid.Parse("99999999-9999-9999-9999-999999999999");
        using var factory = new FolderFactory();
        factory.Client.Folders[RootPath] = new[]
        {
            JsonSerializer.SerializeToElement(
                new { UniqueId = formsId, Name = "Forms", ServerRelativeUrl = RootPath + "/Forms", })
        };
        factory.Client.Files[RootPath + "/Forms"] = new[] { FileRow(1, RootPath + "/Forms/DispForm.aspx") };
        using var provider = Provider(factory);

        var result = await TraverseAsync(provider);

        result.Records.Should().ContainSingle(record => record.ListId == ListId && record.FolderUniqueId == formsId);
    }

    /// <summary>A failed expanded file projection may fall back to physical columns without requiring ListItemAllFields.</summary>
    [Fact]
    public async Task Per_file_optional_metadata_failure_has_a_physical_authority_fallback()
    {
        using var factory = new FolderFactory();
        factory.Client.DenyExpandedFiles = true;
        factory.Client.Files[RootPath] = new[] { FileRow(1, RootPath + "/physical.aspx") };
        using var provider = Provider(factory);

        var result = await TraverseAsync(provider);

        result.Records.Should().ContainSingle();
        provider.ReferenceCollector.ReadSurfaceEvidence()
            .Should()
            .Contain(row =>
                row.RequiredAdapter == "PhysicalFolderFilesAuthorityFallback" &&
                row.TerminalOutcome == DiscoveryTerminalOutcome.Complete);
    }

    /// <summary>Denied folder reads remain unknown contents and cannot be reused as successful coverage by another entrance.</summary>
    [Fact]
    public async Task Denied_folder_authority_is_not_cached_as_complete()
    {
        using var factory = new FolderFactory();
        factory.Client.DenyFolderFiles = true;
        using var provider = Provider(factory);

        var result = await TraverseAsync(provider);

        result.Records.Should().BeEmpty();
        factory.Client.Requests.Count(uri => FolderPath(uri) == RootPath && uri.AbsolutePath.EndsWith("/Files"))
            .Should()
            .BeGreaterThan(2);
        provider.ReferenceCollector.ReadSurfaceEvidence()
            .Where(row => row.ActualEndpoint.Contains("/Files", StringComparison.Ordinal) &&
                          row.TerminalOutcome == DiscoveryTerminalOutcome.Denied)
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(row =>
                row.ExpectedCount == null && row.ExpectedCountState == AspxExpectedCountState.Unknown);
    }

    /// <summary>A physical ASPX row without File.UniqueId produces a gap, never a path-derived or empty GUID-backed file fact.</summary>
    [Fact]
    public async Task Missing_file_GUID_is_a_gap_not_a_physical_fact()
    {
        using var factory = new FolderFactory();
        factory.Client.Files[RootPath] = new[]
        {
            JsonSerializer.SerializeToElement(
                new { Name = "missing.aspx", ServerRelativeUrl = RootPath + "/missing.aspx" })
        };
        using var provider = Provider(factory);
        var root = await ListRootAsync(provider);

        var batches = await ReadBatchesAsync(provider, root);

        batches.SelectMany(batch => batch.Records).Should().BeEmpty();
        batches.Last().TerminalOutcome.Should().Be(DiscoveryTerminalOutcome.Unknown);
        provider.ReferenceCollector.ReadGaps()
            .Should()
            .Contain(gap => gap.EndsWith(":file_unique_id_missing_or_invalid", StringComparison.Ordinal));
    }

    /// <summary>Cancellation after one page preserves that receipt and outstanding continuation without manufacturing a terminal success.</summary>
    [Fact]
    public async Task Cancellation_keeps_partial_pagination_evidence_and_does_not_cache_coverage()
    {
        using var cancellation = new CancellationTokenSource();
        using var factory = new FolderFactory();
        factory.Client.Files[RootPath] =
            new[] { FileRow(1, RootPath + "/one.aspx"), FileRow(2, RootPath + "/two.aspx") };
        factory.Client.PageRootCollections = true;
        factory.Client.CancelOnSecondFilePage = cancellation;
        using var provider = Provider(factory);
        var root = await ListRootAsync(provider);

        var delivered = new List<RawDiscoveryRecord>();
        var action = async () =>
        {
            await foreach (var batch in provider.CreateRawSource(root).ReadBatchesAsync(cancellation.Token))
            {
                delivered.AddRange(batch.Records);
            }
        };
        await action.Should().ThrowAsync<OperationCanceledException>();

        delivered.Should()
            .ContainSingle(
                record => record.FileName == "one.aspx",
                "the first page is consumed before a later request is cancelled");
        provider.ReferenceCollector.ReadPaginationEvidence()
            .Should()
            .Contain(receipt => receipt.CollectionScopeKey == "files:" + root.ScopeKey && !receipt.TerminalFlag);
        provider.ReferenceCollector.ReadSurfaceEvidence()
            .Should()
            .Contain(row =>
                row.SurfaceId == "files:" + root.ScopeKey &&
                row.TerminalOutcome == DiscoveryTerminalOutcome.Cancelled && row.ContinuationRemaining);
        factory.Client.CancelOnSecondFilePage = null;
        var retried = await ReadBatchesAsync(provider, root);
        retried.SelectMany(batch => batch.Records).Should().ContainSingle(record => record.FileName == "two.aspx");
        delivered.Concat(retried.SelectMany(batch => batch.Records))
            .Select(record => record.FileUniqueId)
            .Should()
            .HaveCount(2)
            .And.OnlyHaveUniqueItems();
    }

    /// <summary>
    /// A truncated folder response retains uncertainty and is reread rather than reused as a successful census. Each read
    /// sends the first listing and, as that one was cut short, the second listing.
    /// </summary>
    [Fact]
    public async Task Truncated_folder_collection_cannot_authorize_cache_reuse()
    {
        using var factory = new FolderFactory();
        factory.Client.TruncateFolderFiles = true;
        using var provider = Provider(factory);
        var root = await ListRootAsync(provider);

        var first = await ReadBatchesAsync(provider, root);
        await ReadBatchesAsync(provider, root);

        first.Last().TerminalOutcome.Should().Be(DiscoveryTerminalOutcome.Truncated);
        factory.Client.Requests.Count(uri => FolderPath(uri) == RootPath && uri.AbsolutePath.EndsWith("/Files"))
            .Should()
            .Be(4);
    }

    /// <summary>Retains files from both independently failed enriched/physical page chains and never caches that union as complete.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Partial_enriched_and_fallback_reads_union_files_with_separate_failure_receipts(
        bool repeatsFirstFile)
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.FolderResponse = uri =>
        {
            bool files = uri.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal);
            bool enriched = uri.Query.Contains("ListItemAllFields", StringComparison.Ordinal);
            bool last = uri.Query.Contains("$skiptoken=partial", StringComparison.Ordinal);
            JsonElement[] items = !files || last
                ? Array.Empty<JsonElement>()
                : enriched
                    ? new[] { FileRow(1, RootPath + "/A.aspx") }
                    : repeatsFirstFile
                        ? new[] { FileRow(1, RootPath + "/A.aspx"), FileRow(2, RootPath + "/B.aspx") }
                        : new[] { FileRow(2, RootPath + "/B.aspx") };
            return new SharePointRestPage(
                uri,
                last ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK,
                items,
                files && !last ? uri.AbsoluteUri + "&$skiptoken=partial" : null,
                DiscoveryHash.Of(uri.AbsoluteUri),
                "fixture",
                last ? DiscoveryTerminalOutcome.Failed : DiscoveryTerminalOutcome.Complete,
                last ? enriched ? "enriched_failure" : "fallback_failure" : null,
                SharePointSemanticDetectorResults.None,
                DateTimeOffset.UtcNow);
        };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);
        DiscoveryScopeRegistration root = await ListRootAsync(provider);

        List<RawDiscoveryBatch> batches = await ReadBatchesAsync(provider, root);

        batches.SelectMany(batch => batch.Records)
            .Select(record => record.FileUniqueId)
            .Should()
            .HaveCount(2)
            .And.OnlyHaveUniqueItems();
        provider.ReferenceCollector.ReadPaginationEvidence()
            .Where(receipt => receipt.CollectionScopeKey == "files:" + root.ScopeKey ||
                              receipt.CollectionScopeKey == "physical-files:" + root.ScopeKey)
            .Should()
            .HaveCount(4);
        provider.ReferenceCollector.ReadSurfaceEvidence()
            .Where(surface => surface.SurfaceId == "files:" + root.ScopeKey ||
                              surface.SurfaceId == "physical-files:" + root.ScopeKey)
            .Should()
            .HaveCount(2)
            .And.OnlyContain(surface =>
                surface.TerminalOutcome == DiscoveryTerminalOutcome.Failed && surface.ExpectedCount == null);
        int beforeRetry = factory.Client.Requests.Count;
        await ReadBatchesAsync(provider, root);
        factory.Client.Requests.Count.Should()
            .BeGreaterThan(beforeRetry, "neither partial attempt authorizes cache reuse");
    }

    /// <summary>Does not decode literal percent sequences in physical folder cache keys or ResourcePath request parameters.</summary>
    [Fact]
    public async Task Literal_percent_and_space_folders_remain_distinct_physical_authorities()
    {
        using var factory = new FolderFactory();
        var paths = new[] { RootPath + "/A%20B", RootPath + "/A B", RootPath + "/A%2fB" };
        factory.Client.Folders[RootPath] = paths.Select((path, index) => JsonSerializer.SerializeToElement(
                new
                {
                    UniqueId = new Guid(index + 10, 0, 0, new byte[8]).ToString("D"),
                    Name = path.Split('/')[^1],
                    ServerRelativeUrl = path
                }))
            .ToArray();
        for (int index = 0; index < paths.Length; index++)
        {
            factory.Client.Files[paths[index]] = new[] { FileRow(index + 1, paths[index] + "/page.aspx") };
        }

        using var provider = Provider(factory);

        var result = await TraverseAsync(provider);

        result.Records.Should().HaveCount(3);
        result.Records.Select(record => record.FileUniqueId).Should().OnlyHaveUniqueItems();
        foreach (var path in paths)
        {
            factory.Client.Requests.Count(uri =>
                    FolderPath(uri) == path && uri.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal))
                .Should()
                .Be(2);
        }
    }

    /// <summary>Runs the actual terminal-aware discovery consumer so retained enriched failures cannot hide fallback-only files.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_engine_persists_both_attempts_before_the_final_fallback_terminal(bool fallbackSucceeds)
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.FolderResponse = uri =>
        {
            bool files = uri.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal) && FolderPath(uri) == RootPath;
            bool enriched = uri.Query.Contains("ListItemAllFields", StringComparison.Ordinal);
            bool continuation = uri.Query.Contains("$skiptoken=partial", StringComparison.Ordinal);
            bool fails = files && continuation && (enriched || !fallbackSucceeds);
            JsonElement[] items = !files || continuation
                ? Array.Empty<JsonElement>()
                : new[] { FileRow(enriched ? 1 : 2, RootPath + (enriched ? "/A.aspx" : "/B.aspx")) };
            return new SharePointRestPage(
                uri,
                fails ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK,
                items,
                files && !continuation ? uri.AbsoluteUri + "&$skiptoken=partial" : null,
                DiscoveryHash.Of(uri.AbsoluteUri),
                "fixture",
                fails ? DiscoveryTerminalOutcome.Failed : DiscoveryTerminalOutcome.Complete,
                fails ? "attempt_failed" : null,
                SharePointSemanticDetectorResults.None,
                DateTimeOffset.UtcNow);
        };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);
        await using SqliteConnection connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        DbContextOptions<ScanContext>
            options = new DbContextOptionsBuilder<ScanContext>().UseSqlite(connection).Options;
        using ScanContext context = new ScanContext(options);
        await context.Database.MigrateAsync();
        Guid scanId = Guid.NewGuid();
        AssessmentDiscoveryWriter writer = new AssessmentDiscoveryWriter(() => new ScanContext(options));

        await new AssessmentWebDiscovery(scanId, WebUrl.AbsoluteUri, "/", writer).RunAsync(
            provider,
            CancellationToken.None);

        List<ClassicPageDiscovery> pages = await context.ClassicPageDiscoveries.AsNoTracking()
            .Where(row => row.ScanId == scanId && row.RowType == "Page")
            .ToListAsync();
        pages.Should().HaveCount(2);
        pages.Select(row => row.FileUniqueId).Should().OnlyHaveUniqueItems();
        pages.Select(row => row.FileName).Should().BeEquivalentTo("A.aspx", "B.aspx");
        // The failure of the first listing is kept: Failed, or Recovered with its reason once the second listing
        // completed, and its refused page keeps the code SharePoint returned.
        (await context.ClassicPageDiscoveries.AsNoTracking()
                .Where(row => row.ScanId == scanId && row.RowType == "Scope" && row.ScopeType == "Surface")
                .ToListAsync()).Should()
            .Contain(row => fallbackSucceeds
                ? row.DiscoveryStatus == AssessmentWebDiscovery.RecoveredStatus &&
                  row.ObservationMethod == "ListRootFilesAuthority" &&
                  row.ErrorCodes.Contains(AssessmentWebDiscovery.RecoveredCode)
                : row.DiscoveryStatus == "Failed");
        (await context.ClassicPageDiscoveries.AsNoTracking()
                .Where(row => row.ScanId == scanId && row.RowType == "Pagination" && row.ErrorCodes == "attempt_failed")
                .ToListAsync()).Should()
            .Contain(row => row.DiscoveryStatus == (fallbackSucceeds ? AssessmentWebDiscovery.RecoveredStatus : "Failed"));
        provider.ReferenceCollector.ReadPaginationEvidence()
            .Select(receipt => receipt.CollectionScopeKey)
            .Distinct()
            .Should()
            .Contain(key => key.StartsWith("physical-files:", StringComparison.Ordinal));
    }

    /// <summary>Recovered size failures remain durable attempts without contaminating the successful authority chain or blocking cache reuse.</summary>
    [Fact]
    public async Task Recovered_size_attempts_preserve_complete_authority_and_cache()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.FolderResponse = uri =>
        {
            int top = QueryNumber(uri, "$top", 0);
            int skip = QueryNumber(uri, "$skip", 0);
            bool rootFiles = uri.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal) &&
                             FolderPath(uri) == RootPath;
            bool sizeFailure = rootFiles && skip == 0 && top > 200;
            return FixturePage(
                uri,
                sizeFailure
                    ? Array.Empty<JsonElement>()
                    : rootFiles && skip == 0
                        ? new[] { FileRow(1, RootPath + "/A.aspx"), FileRow(2, RootPath + "/B.aspx") }
                        : Array.Empty<JsonElement>(),
                sizeFailure ? DiscoveryTerminalOutcome.Truncated : DiscoveryTerminalOutcome.Complete,
                sizeFailure ? "json_response_size_limit" : null);
        };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);
        DiscoveryScopeRegistration root = await ListRootAsync(provider);

        List<RawDiscoveryBatch> batches = await ReadBatchesAsync(provider, root);

        batches.SelectMany(batch => batch.Records).Should().HaveCount(2);
        batches.Last().TerminalOutcome.Should().Be(DiscoveryTerminalOutcome.Complete);
        AspxSurfaceDenominatorRow surface = provider.ReferenceCollector.ReadSurfaceEvidence()
            .Single(row => row.SurfaceId == "files:" + root.ScopeKey);
        surface.TerminalOutcome.Should().Be(DiscoveryTerminalOutcome.Complete);
        surface.ExpectedCount.Should().Be(2);
        surface.ExpectedCountState.Should().Be(AspxExpectedCountState.Known);
        surface.ContinuationRemaining.Should().BeFalse();
        string[] attempts = surface.EvidenceRefs
            .Where(value => value.StartsWith("file-page-attempt;", StringComparison.Ordinal))
            .ToArray();
        attempts.Should().HaveCount(4);
        attempts.Count(value => value.Contains("errorCode=json_response_size_limit;", StringComparison.Ordinal))
            .Should()
            .Be(2);
        attempts.Should()
            .OnlyContain(value =>
                value.Contains("status=200;", StringComparison.Ordinal) &&
                value.Contains("$top=", StringComparison.Ordinal) &&
                value.Contains("$skip=", StringComparison.Ordinal));
        AspxPaginationPageReceipt[] receipts = provider.ReferenceCollector.ReadPaginationEvidence()
            .Where(row => row.CollectionScopeKey == surface.SurfaceId)
            .OrderBy(row => row.PageOrdinal)
            .ToArray();
        receipts.Should().HaveCount(2).And.OnlyContain(receipt => receipt.ErrorCode == null);
        AspxPaginationContract.Validate(receipts, DiscoveryTerminalOutcome.Complete).GapCodes.Should().BeEmpty();
        factory.Client.Requests.Where(uri => uri.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal))
            .Select(uri => QueryNumber(uri, "$top", 0))
            .Should()
            .Equal(1000, 500, 200, 200);
        int beforeReuse = factory.Client.Requests.Count;
        await ReadBatchesAsync(provider, root);
        factory.Client.Requests.Should().HaveCount(beforeReuse);
    }

    /// <summary>
    /// A final minimum-size failure retains earlier file facts and every attempt but never authorizes a successful cache
    /// entry. Each read sends the first listing's four requests and, as that listing was cut short, the second listing's
    /// four.
    /// </summary>
    [Fact]
    public async Task Minimum_size_failure_retains_facts_and_is_reread()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.FolderResponse = uri =>
        {
            bool rootFiles = uri.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal) &&
                             FolderPath(uri) == RootPath;
            bool sizeFailure = rootFiles && QueryNumber(uri, "$skip", 0) > 0;
            return FixturePage(
                uri,
                rootFiles && !sizeFailure
                    ? new[] { FileRow(1, RootPath + "/retained.aspx") }
                    : Array.Empty<JsonElement>(),
                sizeFailure ? DiscoveryTerminalOutcome.Truncated : DiscoveryTerminalOutcome.Complete,
                sizeFailure ? "json_response_size_limit" : null);
        };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);
        DiscoveryScopeRegistration root = await ListRootAsync(provider);

        List<RawDiscoveryBatch> batches = await ReadBatchesAsync(provider, root);

        batches.SelectMany(batch => batch.Records).Should().ContainSingle();
        batches.Last().TerminalOutcome.Should().Be(DiscoveryTerminalOutcome.Truncated);
        AspxSurfaceDenominatorRow surface = provider.ReferenceCollector.ReadSurfaceEvidence()
            .Single(row => row.SurfaceId == "files:" + root.ScopeKey);
        surface.ExpectedCount.Should().BeNull();
        surface.ExpectedCountState.Should().Be(AspxExpectedCountState.Unknown);
        surface.EvidenceRefs.Count(value => value.StartsWith("file-page-attempt;", StringComparison.Ordinal))
            .Should()
            .Be(4);
        int firstRequests = factory.Client.Requests.Count;
        await ReadBatchesAsync(provider, root);
        factory.Client.Requests.Count.Should().Be(firstRequests + 8);
    }

    /// <summary>Completed size attempts survive cancellation even before any resolved page can enter the authority chain.</summary>
    [Fact]
    public async Task Cancellation_retains_unresolved_size_attempts_and_restarts_at_zero()
    {
        using CancellationTokenSource cancellation = new CancellationTokenSource();
        using FolderFactory factory = new FolderFactory();
        factory.Client.FolderResponse = uri =>
        {
            if (QueryNumber(uri, "$top", 0) == 500)
            {
                cancellation.Cancel();
            }

            return FixturePage(
                uri,
                Array.Empty<JsonElement>(),
                DiscoveryTerminalOutcome.Truncated,
                "json_response_size_limit");
        };
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);
        DiscoveryScopeRegistration root = await ListRootAsync(provider);

        Func<Task<List<RawDiscoveryBatch>>> action = () => ReadBatchesAsync(provider, root, cancellation.Token);
        await action.Should().ThrowAsync<OperationCanceledException>();

        AspxSurfaceDenominatorRow surface = provider.ReferenceCollector.ReadSurfaceEvidence()
            .Single(row => row.SurfaceId == "files:" + root.ScopeKey);
        surface.TerminalOutcome.Should().Be(DiscoveryTerminalOutcome.Cancelled);
        surface.ExpectedCount.Should().BeNull();
        surface.EvidenceRefs.Count(value => value.StartsWith("file-page-attempt;", StringComparison.Ordinal) &&
                                            value.Contains(
                                                "errorCode=json_response_size_limit;",
                                                StringComparison.Ordinal))
            .Should()
            .Be(2);
        factory.Client.FolderResponse = uri => FixturePage(
            uri,
            QueryNumber(uri, "$skip", 0) == 0
                ? new[] { FileRow(1, RootPath + "/replayed.aspx") }
                : Array.Empty<JsonElement>());
        List<RawDiscoveryBatch> retried = await ReadBatchesAsync(provider, root);
        retried.SelectMany(batch => batch.Records).Should().ContainSingle();
        factory.Client.Requests.Where(uri => uri.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal))
            .Select(uri => QueryNumber(uri, "$skip", -1))
            .Should()
            .Equal(0, 0, 0, 1);
    }

    /// <summary>Even a legacy complete SDK expansion cannot replace the bounded REST census of 1111 real web-root files.</summary>
    [Fact]
    public async Task Complete_modeled_files_cannot_bypass_bounded_REST()
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.CompleteModeledFolder = true;
        factory.Client.ModeledFiles = new[]
        {
            new SharePointModeledFile(
                "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee",
                "sdk-only.aspx",
                "/sites/a/sdk-only.aspx",
                "Uncustomized")
        };
        factory.Client.Files["/sites/a"] = Enumerable.Range(1, 1111)
            .Select(id => FileRow(id, "/sites/a/page-" + id + ".aspx"))
            .ToArray();
        using SharePointLiveAspxDiscoveryProvider provider = Provider(factory);
        DiscoveryScopeRegistration root = await WebRootAsync(provider);

        List<RawDiscoveryBatch> batches = await ReadBatchesAsync(provider, root);

        RawDiscoveryRecord[] records = batches.SelectMany(batch => batch.Records).ToArray();
        records.Should().HaveCount(1111).And.NotContain(record => record.PhysicalLocator == "/sites/a/sdk-only.aspx");
        records.Select(record => record.FileUniqueId)
            .Should()
            .BeEquivalentTo(factory.Client.Files["/sites/a"].Select(row => row.GetProperty("UniqueId").GetString()));
        records.Should()
            .OnlyContain(record => record.FolderUniqueId == Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"));
        batches.Last().TerminalOutcome.Should().Be(DiscoveryTerminalOutcome.Complete);
        Uri[] requests = factory.Client.Requests.Where(uri =>
                FolderPath(uri) == "/sites/a" && uri.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal))
            .ToArray();
        requests.Select(uri => QueryNumber(uri, "$skip", -1)).Should().Equal(0, 1000, 1111);
        requests.Select(uri => QueryNumber(uri, "$top", -1)).Should().Equal(1000, 1000, 1000);
        factory.Client.ModeledFolderReads.Should().Be(1);
        provider.ReferenceCollector.ReadSurfaceEvidence()
            .Should()
            .Contain(row => row.SurfaceId == "folder-identity:" + root.ScopeKey && row.ActualMethod == "MODEL" &&
                            row.ClassificationEffect == "metadata-only" &&
                            row.ActualSelect == "UniqueId,ServerRelativeUrl");
        provider.ReferenceCollector.ReadSurfaceEvidence()
            .Should()
            .Contain(row => row.SurfaceId == "files:" + root.ScopeKey && row.ActualMethod == "GET");
    }

    /// <summary>A metadata-only SDK folder result contributes its observed identity while REST independently proves its files and child folders.</summary>
    [Fact]
    public async Task Metadata_only_folder_identity_requires_both_REST_collections()
    {
        using var factory = new FolderFactory();
        factory.Client.Files["/sites/a"] = new[] { FileRow(1, "/sites/a/physical.aspx") };
        using var provider = Provider(factory);
        var root = await WebRootAsync(provider);

        var batches = await ReadBatchesAsync(provider, root);
        var children = await provider.EnumerateChildrenAsync(root);

        batches.SelectMany(batch => batch.Records)
            .Should()
            .ContainSingle(record => record.FolderUniqueId == Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"));
        children.ObservedChildren.Should().ContainSingle(scope => scope.Locator == RootPath);
        factory.Client.ModeledFolderReads.Should().Be(1);
        factory.Client.Requests.Count(uri =>
                FolderPath(uri) == "/sites/a" && uri.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal))
            .Should()
            .Be(2);
        factory.Client.Requests.Count(uri =>
                FolderPath(uri) == "/sites/a" && uri.AbsolutePath.EndsWith("/Folders", StringComparison.Ordinal))
            .Should()
            .Be(1);
    }

    /// <summary>Finds the physical web-root scope without traversing unrelated list or declaration surfaces.</summary>
    private static async Task<DiscoveryScopeRegistration> WebRootAsync(SharePointLiveAspxDiscoveryProvider provider)
    {
        DiscoveryScopeRegistration container =
            (await provider.EnumerateChildrenAsync(provider.RootScope)).ObservedChildren.Single(scope =>
                scope.Metadata["role"] == "web-root");
        return (await provider.EnumerateChildrenAsync(container)).ObservedChildren.Single();
    }

    /// <summary>Builds a raw physical collection observation with deterministic digest and independent terminal/error evidence.</summary>
    private static SharePointRestPage FixturePage(
        Uri uri,
        IReadOnlyList<JsonElement> items,
        DiscoveryTerminalOutcome outcome = DiscoveryTerminalOutcome.Complete,
        string errorCode = null)
    {
        return new SharePointRestPage(
            uri,
            HttpStatusCode.OK,
            items,
            null,
            DiscoveryHash.Of(uri.AbsoluteUri, outcome.ToString()),
            "fixture",
            outcome,
            errorCode,
            ReceivedAtUtc: DateTimeOffset.UtcNow);
    }

    /// <summary>Reads paging controls from the request wire independently of the production cursor implementation.</summary>
    private static int QueryNumber(Uri uri, string key, int fallback)
    {
        foreach (var segment in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = segment.Split('=', 2);
            if (Uri.UnescapeDataString(parts[0]) == key)
            {
                return parts.Length == 2
                    ? int.Parse(WebUtility.UrlDecode(parts[1]), System.Globalization.CultureInfo.InvariantCulture)
                    : fallback;
            }
        }

        return fallback;
    }

    /// <summary>Creates one provider-bound Web with real scope identities and no optional shared snapshot.</summary>
    private static SharePointLiveAspxDiscoveryProvider Provider(FolderFactory factory) =>
        new(
            new SharePointLiveAspxDiscoveryOptions("test", "authorized-web", "folder-test-v1", new string('a', 64)),
            factory,
            new AspxWebAcquisitionContext(
                Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
                WebUrl,
                Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
                WebUrl,
                "/sites/a",
                "STS#3"));

    /// <summary>Reads the list's physical root directly so failure and cancellation assertions have a stable scope owner.</summary>
    private static async Task<DiscoveryScopeRegistration> ListRootAsync(SharePointLiveAspxDiscoveryProvider provider)
    {
        DiscoveryScopeRegistration list =
            (await provider.EnumerateChildrenAsync(provider.RootScope)).ObservedChildren.Single(scope =>
                scope.Metadata["role"] == "list");
        return (await provider.EnumerateChildrenAsync(list)).ObservedChildren.Single(scope =>
            scope.Metadata["role"] == "folder");
    }

    /// <summary>Traverses the existing provider scope tree and fails immediately if any scope is scheduled twice.</summary>
    private static async Task<(List<DiscoveryScopeRegistration> Scopes, List<RawDiscoveryRecord> Records)>
        TraverseAsync(SharePointLiveAspxDiscoveryProvider provider)
    {
        var scopes = new List<DiscoveryScopeRegistration>();
        var records = new List<RawDiscoveryRecord>();
        var queue = new Queue<DiscoveryScopeRegistration>();
        var scheduled = new HashSet<string>(StringComparer.Ordinal);
        queue.Enqueue(provider.RootScope);
        while (queue.TryDequeue(out var scope))
        {
            scheduled.Add(scope.ScopeKey)
                .Should()
                .BeTrue("the existing engine requires a single parent for each scope key");
            scopes.Add(scope);
            if (scope.SourceKind != null)
            {
                records.AddRange((await ReadBatchesAsync(provider, scope)).SelectMany(batch => batch.Records));
            }

            foreach (var child in (await provider.EnumerateChildrenAsync(scope)).ObservedChildren)
            {
                child.ParentScopeKey.Should().Be(scope.ScopeKey);
                queue.Enqueue(child);
            }
        }

        return (scopes, records);
    }

    /// <summary>Drains one surface without hiding terminal batch evidence behind a file-only helper.</summary>
    private static async Task<List<RawDiscoveryBatch>> ReadBatchesAsync(
        SharePointLiveAspxDiscoveryProvider provider,
        DiscoveryScopeRegistration scope,
        CancellationToken cancellationToken = default)
    {
        var batches = new List<RawDiscoveryBatch>();
        await foreach (var batch in provider.CreateRawSource(scope).ReadBatchesAsync(cancellationToken))
        {
            batches.Add(batch);
        }

        return batches;
    }

    /// <summary>Builds a list authority row with declaration metadata unrelated to physical admission.</summary>
    private static JsonElement
        ListRow(string path, int? baseType = 0, int template = 100, bool hidden = false, bool catalog = false) =>
        JsonSerializer.SerializeToElement(
            new
            {
                Id = ListId,
                Title = "Root",
                BaseType = baseType,
                BaseTemplate = template,
                Hidden = hidden,
                IsCatalog = catalog,
                RootFolder = new { ServerRelativeUrl = path, UniqueId = FolderId },
                DefaultDisplayFormUrl = RootPath + "/metadata-only.aspx",
                ContentTypes = new[]
                {
                    new { Id = new { StringValue = "0x0101" }, DisplayFormUrl = "Docs/metadata-only.aspx" }
                },
            });

    /// <summary>Builds a real file identity independently of its path so no path-to-GUID behavior is tested accidentally.</summary>
    private static JsonElement FileRow(int id, string path) =>
        JsonSerializer.SerializeToElement(
            new
            {
                UniqueId = Guid.Parse("cccccccc-cccc-cccc-cccc-" + id.ToString("D12")),
                Name = path[(path.LastIndexOf('/') + 1)..],
                ServerRelativeUrl = path,
                CustomizedPageStatus = "Uncustomized",
            });

    /// <summary>Builds an observed folder row; scope identity remains parent-bound instead of being inferred from this GUID.</summary>
    private static JsonElement FolderRow(string path, Guid? uniqueId = null) =>
        JsonSerializer.SerializeToElement(
            new { UniqueId = uniqueId ?? FolderId, Name = path[(path.LastIndexOf('/') + 1)..], ServerRelativeUrl = path, });

    /// <summary>Recognizes only raw Files/Folders collection endpoints in request de-duplication assertions.</summary>
    private static bool IsFolderCollection(Uri uri) =>
        uri.AbsolutePath.EndsWith("/Files", StringComparison.Ordinal) ||
        uri.AbsolutePath.EndsWith("/Folders", StringComparison.Ordinal);

    /// <summary>Recognizes the authorized Web's RootFolder route or a decoded ResourcePath alias without changing the product URI builder.</summary>
    private static string FolderPath(Uri uri)
    {
        var rootEndpoint = WebUrl.AbsolutePath.TrimEnd('/') + "/_api/web/RootFolder/";
        if (string.Equals(
                uri.GetLeftPart(UriPartial.Authority),
                WebUrl.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(uri.AbsolutePath, rootEndpoint + "Files", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.AbsolutePath, rootEndpoint + "Folders", StringComparison.OrdinalIgnoreCase)))
        {
            return WebUrl.AbsolutePath;
        }

        var query = WebUtility.UrlDecode(uri.Query);
        var start = query.IndexOf("@u='", StringComparison.Ordinal);
        if (start < 0) return null;
        start += 4;
        var end = query.IndexOf("'&", start, StringComparison.Ordinal);
        return end < 0 ? null : query[start..end];
    }

    /// <summary>The error code of a request SharePoint refuses by the list view threshold.</summary>
    private const string ThresholdCode = "-2147024860, Microsoft.SharePoint.SPQueryThrottledException";

    /// <summary>Builds a list item as the read by item ID ranges selects it: a page with its file, or a folder.</summary>
    private static JsonElement ItemRow(int id, string path, bool folder = false, int status = 0, Guid? uniqueId = null) =>
        JsonSerializer.SerializeToElement(
            new
            {
                Id = id,
                FileRef = path,
                FileDirRef = path[..path.LastIndexOf('/')],
                FileLeafRef = path[(path.LastIndexOf('/') + 1)..],
                FSObjType = folder ? 1 : 0,
                UniqueId = uniqueId ?? Guid.Parse("dddddddd-0000-0000-0000-" + id.ToString("D12")),
                ContentTypeId = folder ? "0x0120" : "0x0101",
                File = folder ? null : new { CustomizedPageStatus = status, Length = "10" },
            });

    private sealed class FolderFactory : ISharePointAspxRestClientFactory
    {
        internal FolderClient Client { get; } = new();

        /// <summary>Returns the single owned fake transport for this Web.</summary>
        public Task<ISharePointAspxRestClient> GetAsync(Uri webUrl, CancellationToken cancellationToken = default) =>
            Task.FromResult<ISharePointAspxRestClient>(Client);

        /// <summary>Closes this no-resource fixture without sharing transport ownership with another provider.</summary>
        public void Dispose()
        {
        }
    }

    private sealed class FolderClient : ISharePointAspxRestClient
    {
        public Uri WebUrl => SharePointLiveAspxDiscoveryProviderTests.WebUrl;
        internal List<Uri> Requests { get; } = new();
        internal IReadOnlyList<JsonElement> Lists { get; set; } = new[] { ListRow(RootPath) };
        internal Dictionary<string, JsonElement[]> Files { get; } = new(StringComparer.Ordinal);

        internal Dictionary<string, JsonElement[]> Folders { get; } = new(StringComparer.Ordinal)
        {
            ["/sites/a"] = new[] { FolderRow(RootPath) },
        };

        internal string ReferencePath { get; set; }
        internal bool DenyViews { get; set; }
        internal bool FailSecondViewsPage { get; set; }
        internal string[] FormPaths { get; set; }
        internal string[] ViewPaths { get; set; }
        internal string WelcomePage { get; set; }
        internal bool DenyExpandedLists { get; set; }
        internal bool DenyLists { get; set; }
        internal bool DenyExpandedFiles { get; set; }
        internal bool DenyReferences { get; set; }
        internal bool ThrowWelcome { get; set; }
        internal bool DenyFolderFiles { get; set; }
        internal bool TruncateFolderFiles { get; set; }
        internal bool PageRootCollections { get; set; }
        internal CancellationTokenSource CancelOnSecondFilePage { get; set; }
        internal int Resolutions { get; private set; }
        internal Func<Uri, SharePointRestPage> FolderResponse { get; set; }
        internal IReadOnlyList<SharePointModeledFile> ModeledFiles { get; set; } = Array.Empty<SharePointModeledFile>();
        internal bool CompleteModeledFolder { get; set; }
        internal int ModeledFolderReads { get; private set; }

        /// <summary>
        /// Folders above the list view threshold: SharePoint refuses a listing of their files or subfolders with
        /// <see cref="ThresholdCode"/>, and answers a range of item IDs of their list.
        /// </summary>
        internal HashSet<string> LargeFolders { get; } = new(StringComparer.Ordinal);

        /// <summary>The items of the list, answered by the list's items endpoint as SharePoint answers it.</summary>
        internal List<JsonElement> Items { get; } = new();

        /// <summary>
        /// The most items the items endpoint answers in one page, whatever <c>$top</c> asks; it offers the next page
        /// as SharePoint does (<c>$skiptoken=Paged=TRUE&amp;p_ID=</c> the last ID) whenever more items match.
        /// </summary>
        internal int ItemsPageSize { get; set; } = int.MaxValue;

        /// <summary>The single file reads of the pages found by item ID ranges, by path.</summary>
        internal Dictionary<string, JsonElement> FileDetails { get; } = new(StringComparer.Ordinal);

        /// <summary>The path a folder read answers for the path it was sent; SharePoint answers the decoded path.</summary>
        internal Func<string, string> AnsweredFolderPath { get; set; } = path => path;

        internal bool FailItems { get; set; }

        internal List<string> FolderReadPaths { get; } = new();

        /// <summary>Applies Files top/offset controls independently of Folders continuations while retaining denial, truncation and cancellation fixtures.</summary>
        public Task<SharePointRestPage> GetPageAsync(Uri requestUri, CancellationToken cancellationToken = default)
        {
            Requests.Add(requestUri);
            if (IsFolderCollection(requestUri) && FolderResponse != null)
            {
                return Task.FromResult(FolderResponse(requestUri));
            }

            IReadOnlyList<JsonElement> items = (IReadOnlyList<JsonElement>)Array.Empty<JsonElement>();
            DiscoveryTerminalOutcome outcome = DiscoveryTerminalOutcome.Complete;
            string code = null;
            string next = null;
            string path = requestUri.AbsolutePath;
            string folder = FolderPath(requestUri);
            bool secondPage = requestUri.Query.Contains("$skiptoken=second", StringComparison.Ordinal);
            if (path.EndsWith("/items", StringComparison.Ordinal))
            {
                if (FailItems)
                    (outcome, code) = (DiscoveryTerminalOutcome.Failed, "fixture_items_failed");
                else
                    (items, next) = ItemsFor(requestUri);
            }
            else if (path.EndsWith("GetFileByServerRelativePath(decodedUrl=@u)", StringComparison.Ordinal))
            {
                if (folder != null && FileDetails.TryGetValue(folder, out JsonElement details))
                    items = new[] { details };
                else
                    (outcome, code) = (DiscoveryTerminalOutcome.Failed, "fixture_not_found");
            }
            else if (IsFolderCollection(requestUri) && folder != null && LargeFolders.Contains(folder))
            {
                (outcome, code) = (DiscoveryTerminalOutcome.Failed, ThresholdCode);
            }
            else if (path.EndsWith("/lists", StringComparison.Ordinal))
            {
                if (DenyLists ||
                    DenyExpandedLists && requestUri.Query.Contains("ContentTypes", StringComparison.Ordinal))
                    outcome = DiscoveryTerminalOutcome.Denied;
                else
                    items = Lists;
            }
            else if (IsFolderCollection(requestUri))
            {
                bool files = path.EndsWith("/Files", StringComparison.Ordinal);
                if (files && secondPage && CancelOnSecondFilePage != null)
                {
                    CancelOnSecondFilePage.Cancel();
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (files && (DenyFolderFiles || DenyExpandedFiles &&
                        requestUri.Query.Contains("ListItemAllFields", StringComparison.Ordinal)))
                    outcome = DiscoveryTerminalOutcome.Denied;
                else if (files && TruncateFolderFiles)
                    outcome = DiscoveryTerminalOutcome.Truncated;
                else
                {
                    Dictionary<string, JsonElement[]> collection = files ? Files : Folders;
                    items = folder != null && collection.TryGetValue(folder, out JsonElement[] rows)
                        ? rows
                        : Array.Empty<JsonElement>();
                    if (files)
                    {
                        int skip = secondPage ? 1 : QueryNumber(requestUri, "$skip", 0);
                        int top = QueryNumber(requestUri, "$top", 1000);
                        items = items.Skip(skip).Take(top).ToArray();
                        if (PageRootCollections && folder == RootPath && skip == 0 && items.Count > 1)
                        {
                            items = items.Take(1).ToArray();
                            next = requestUri.AbsoluteUri + "&$skiptoken=second";
                        }
                    }
                    else if (PageRootCollections && folder == RootPath && items.Count > 1)
                    {
                        if (secondPage)
                        {
                            items = items.Skip(1).ToArray();
                        }
                        else
                        {
                            items = items.Take(1).ToArray();
                            next = requestUri.AbsoluteUri + "&$skiptoken=second";
                        }
                    }
                }
            }
            else if (path.EndsWith("/Forms", StringComparison.Ordinal) ||
                     path.EndsWith("/Views", StringComparison.Ordinal))
            {
                bool isViews = path.EndsWith("/Views", StringComparison.Ordinal);
                string[] configured = isViews ? ViewPaths : FormPaths;
                if (DenyReferences || (isViews && DenyViews))
                    outcome = DiscoveryTerminalOutcome.Denied;
                else if (isViews && FailSecondViewsPage && secondPage)
                    (outcome, code) = (DiscoveryTerminalOutcome.Failed, "views_page2_failed");
                else if (configured != null)
                {
                    items = configured.Select((url, idx) => JsonSerializer.SerializeToElement(
                        new
                        {
                            Id = Guid.Parse("dddddddd-dddd-dddd-dddd-" + (idx + 1).ToString("D12")),
                            ServerRelativeUrl = url,
                        })).ToArray();
                    if (isViews && FailSecondViewsPage && !secondPage)
                        next = requestUri.AbsoluteUri + "&$skiptoken=second";
                }
                else if (ReferencePath != null)
                    items = new[]
                    {
                        JsonSerializer.SerializeToElement(
                            new
                            {
                                Id = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
                                ServerRelativeUrl = ReferencePath
                            })
                    };
            }

            return Task.FromResult(
                new SharePointRestPage(
                    requestUri,
                    outcome == DiscoveryTerminalOutcome.Denied ? HttpStatusCode.Forbidden
                    : code != null ? HttpStatusCode.InternalServerError
                    : HttpStatusCode.OK,
                    items,
                    next,
                    DiscoveryHash.Of(requestUri.AbsoluteUri, outcome.ToString()),
                    "fixture",
                    outcome,
                    code ?? (outcome == DiscoveryTerminalOutcome.Denied ? "fixture_denied" : null),
                    SharePointSemanticDetectorResults.None,
                    DateTimeOffset.UtcNow));
        }

        /// <summary>
        /// Answers the list's items endpoint as SharePoint does for the requests a read by item ID ranges sends: the
        /// highest item ID ordered by ID, or the items of an ID range, filtered on type when asked; one page of at most
        /// <c>$top</c> (100 without it) and <see cref="ItemsPageSize"/> items in ID order, and a link to the next page
        /// whenever more items match, the request with <c>$top=1</c> included.
        /// </summary>
        private (IReadOnlyList<JsonElement> Items, string Next) ItemsFor(Uri requestUri)
        {
            string query = Uri.UnescapeDataString(requestUri.Query);
            bool descending = query.Contains("$orderby=Id desc", StringComparison.Ordinal);
            static int ItemIdOf(JsonElement row) =>
                row.TryGetProperty("Id", out JsonElement id) && id.ValueKind == JsonValueKind.Number
                    ? id.GetInt32()
                    : 0;
            IEnumerable<JsonElement> rows = descending
                ? Items.OrderByDescending(ItemIdOf)
                : Items.OrderBy(ItemIdOf);
            System.Text.RegularExpressions.Match range =
                System.Text.RegularExpressions.Regex.Match(query, @"Id ge (\d+) and Id lt (\d+)");
            if (range.Success)
            {
                int low = int.Parse(range.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                int high = int.Parse(range.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                rows = rows.Where(row => ItemIdOf(row) >= low && ItemIdOf(row) < high);
            }

            if (query.Contains("File_x0020_Type eq 'aspx'", StringComparison.Ordinal))
                rows = rows.Where(row => row.GetProperty("FSObjType").GetInt32() == 0 &&
                                         row.GetProperty("FileLeafRef").GetString().EndsWith(".aspx", StringComparison.Ordinal));
            if (query.Contains("FSObjType eq 1", StringComparison.Ordinal))
                rows = rows.Where(row => row.GetProperty("FSObjType").GetInt32() == 1);
            System.Text.RegularExpressions.Match after =
                System.Text.RegularExpressions.Regex.Match(query, @"p_ID=(\d+)");
            if (after.Success)
            {
                int last = int.Parse(after.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                rows = rows.Where(row => descending
                    ? row.GetProperty("Id").GetInt32() < last
                    : row.GetProperty("Id").GetInt32() > last);
            }

            JsonElement[] matching = rows.ToArray();
            int size = Math.Min(QueryNumber(requestUri, "$top", 100), ItemsPageSize);
            JsonElement[] page = matching.Take(size).ToArray();
            if (matching.Length <= size) return (page, null);
            string request = string.Join(
                '&',
                requestUri.Query.TrimStart('?')
                    .Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Where(segment => !Uri.UnescapeDataString(segment).StartsWith("$skiptoken=", StringComparison.Ordinal)));
            return (page,
                requestUri.GetLeftPart(UriPartial.Path) + "?" + request + "&%24skiptoken=Paged%3DTRUE%26p_ID%3D" +
                page[^1].GetProperty("Id").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        /// <summary>Would resolve even metadata-only locators, making any forbidden inventory-time resolution observable.</summary>
        public Task<SharePointResolvedFile> ResolveFileAsync(
            string serverRelativeUrl,
            CancellationToken cancellationToken = default)
        {
            Resolutions++;
            return Task.FromResult(
                new SharePointResolvedFile(
                    DiscoveryTerminalOutcome.Complete,
                    "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee",
                    "metadata-only.aspx",
                    serverRelativeUrl,
                    "Uncustomized",
                    "fixture:resolve",
                    ListId: ListId));
        }

        /// <summary>Models a welcome-page property independently from any physical file collection.</summary>
        public Task<SharePointModeledValue> ReadWelcomePageAsync(CancellationToken cancellationToken = default)
        {
            if (ThrowWelcome) throw new InvalidOperationException("optional welcome metadata failed");
            return Task.FromResult(
                new SharePointModeledValue(
                    DiscoveryTerminalOutcome.Complete,
                    WelcomePage,
                    "fixture",
                    "welcome",
                    null,
                    "fixture:welcome",
                    DateTimeOffset.UtcNow));
        }

        /// <summary>Returns observed folder identity separately from child authority, with an opt-in legacy expansion to prove it cannot bypass REST.</summary>
        public Task<SharePointModeledFolderResult> ReadFolderAsync(
            string serverRelativeUrl,
            CancellationToken cancellationToken = default)
        {
            ModeledFolderReads++;
            FolderReadPaths.Add(serverRelativeUrl);
            return Task.FromResult(
                new SharePointModeledFolderResult(
                    CompleteModeledFolder ? DiscoveryTerminalOutcome.Complete : DiscoveryTerminalOutcome.Unknown,
                    "ffffffff-ffff-ffff-ffff-ffffffffffff",
                    AnsweredFolderPath(serverRelativeUrl),
                    Array.Empty<SharePointModeledFolder>(),
                    ModeledFiles,
                    "fixture",
                    "folder-metadata",
                    CompleteModeledFolder ? null : "folder_children_require_bounded_rest",
                    "fixture:folder",
                    DateTimeOffset.UtcNow));
        }

        /// <summary>Releases no external resources because all responses are in-memory observations.</summary>
        public void Dispose()
        {
        }
    }
}