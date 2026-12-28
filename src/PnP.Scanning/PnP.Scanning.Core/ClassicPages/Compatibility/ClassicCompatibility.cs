using PnP.Scanning.Core.ClassicPages.Contracts.Module;
using PnP.Scanning.Core.ClassicPages.Analysis.Page;
#nullable enable
using PnP.Scanning.Core.Storage;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using PnP.Scanning.Core.ClassicPages.Analysis.Audit;
using PnP.Scanning.Core.Pipeline.Contracts.Module;
using PnP.Scanning.Core.Pipeline.Contracts.Shared;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;
using PnP.Scanning.Core.ClassicPages.Contracts.Site;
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
    Guid[]? AuditChunkObservationIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int SiteChunkCount = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long UnrecognizedAuditRecordCount = 0);

/// <summary>
/// Byte-bounded site-metadata chunk belonging to an oversized <see cref="ClassicCompatibilityScopePayload"/> so
/// multi-thousand-site tenants publish every Scope row strictly under <see cref="ClassicCompatibility.MaxReportRowBytes"/>.
/// </summary>
internal sealed record ClassicCompatibilityScopeSiteChunkPayload(
    string[] SiteCollectionUrls,
    SiteCollectionScope[] SiteCollections,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FragmentedFieldChunk? Fragment = null);

/// <summary>
/// Single-Web compatibility publication row so analysis finalization, materialization, and export stay O(1 Web) in RAM.
/// <see cref="ContinuationChunkCount"/> is omitted when zero so ordinary Web publications remain byte-identical.
/// </summary>
internal sealed record ClassicCompatibilityWebPayload(
    WebFacts Web,
    ClassicPageRow[] Pages,
    ClassicPageWebPart[] Parts,
    ClassicPageDiscovery[] Discovery,
    SPFile[] Files,
    ClassicComponentSource? Components,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int ContinuationChunkCount = 0);

/// <summary>
/// Deterministic UTF-16-surrogate-safe slice of a single oversized string field (or serialized component row)
/// emitted immediately ahead of its owning item so no individual multi-MiB item ever breaches the 2 MiB row cap.
/// </summary>
internal sealed record FragmentedFieldChunk(
    string TargetKind,
    string ItemKey,
    string FieldName,
    int FragmentIndex,
    int FragmentCount,
    string TextSlice);

/// <summary>
/// Byte-bounded continuation chunk belonging to one oversized <see cref="ClassicCompatibilityWebPayload"/> so even a
/// single Web with multi-MiB Web Part properties or tens of thousands of files publishes in bounded &lt;= 2 MiB rows.
/// </summary>
internal sealed record ClassicCompatibilityWebContinuationPayload(
    string SiteUrl,
    string WebUrl,
    ClassicPageRow[] Pages,
    ClassicPageWebPart[] Parts,
    ClassicPageDiscovery[] Discovery,
    SPFile[] Files,
    ClassicComponentSource? Components,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FragmentedFieldChunk? Fragment = null);

/// <summary>
/// Builds the narrow existing-report projection from fixed source and committed results.
/// </summary>
internal static class ClassicCompatibility
{
    internal const string ScopeKind = "ClassicCompatibilityScope";
    internal const string ChunkedScopeKind = "ClassicCompatibilityScopeV2";
    internal const string ScopeSiteChunkKind = "ClassicCompatibilityScopeSiteChunk";
    internal const string WebKind = "ClassicCompatibilityWeb";
    internal const string WebContinuationKind = "ClassicCompatibilityWebContinuation";
    internal const string DiscoveryKind = "ClassicCompatibilityDiscovery";
    internal const string DiscoveryFragmentKind = "ClassicCompatibilityDiscoveryFragment";
    internal const string AuditKind = "ClassicCompatibilityAudit";
    internal const long MaxReportRowBytes = 2L * 1024 * 1024;
    private const long PreSerializeBypassThresholdBytes = (MaxReportRowBytes * 3) / 4;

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

    /// <summary>
    /// Creates one detached per-Web report row when the serialized payload fits within <see cref="MaxReportRowBytes"/>
    /// (byte-identical with existing publications), or splits oversized Webs directly into a primary row recording
    /// <see cref="ClassicCompatibilityWebPayload.ContinuationChunkCount"/> plus deterministic &lt;= 2 MiB
    /// <see cref="WebContinuationKind"/> chunks (fragmenting any individual multi-MiB text fields or component rows so
    /// no emitted row ever exceeds <see cref="MaxReportRowBytes"/>).
    /// </summary>
    internal static IReadOnlyList<AnalysisReportRow> CreateWebReportRows(
        string webKey,
        int ordinal,
        WebFacts web,
        ClassicPageRow[] pages,
        ClassicPageWebPartRow[] parts,
        DiscoveryEvidence[] discovery,
        PhysicalFileFacts[] files,
        ClassicComponentSource? components)
    {
        ClassicPageWebPart[] legacyParts = parts.Select(ToLegacyWebPart).ToArray();
        ClassicPageDiscovery[] legacyDiscovery = discovery.Select(DiscoveryEvidenceMapper.ToLegacy).ToArray();
        SPFile[] spFiles = files.Select(ToSPFile).ToArray();
        string primaryRowKey = $"{ordinal:D8}|{webKey}";

        // Skip eager full-Web JSON serialization when a fast raw-size scan already indicates the Web is oversized,
        // avoiding a transient multi-MiB JSON string allocation before splitting.
        if (EstimateWebRawBytes(web, pages, legacyParts, legacyDiscovery, spFiles, components) <= PreSerializeBypassThresholdBytes)
        {
            ClassicCompatibilityWebPayload fullPayload = new(
                web,
                pages,
                legacyParts,
                legacyDiscovery,
                spFiles,
                components);
            VersionedJson fullJson = VersionedJson.From(fullPayload);
            if (Encoding.UTF8.GetByteCount(fullJson.Json) <= MaxReportRowBytes)
                return [new AnalysisReportRow(WebKind, primaryRowKey, ordinal, fullJson)];
        }

        List<AnalysisReportRow> continuations = [];
        int chunkOrdinal = 0;

        void AddContinuationRow(VersionedJson json)
        {
            int actualBytes = Encoding.UTF8.GetByteCount(json.Json);
            if (actualBytes > MaxReportRowBytes)
                throw new InvalidOperationException(
                    $"Continuation report row for Web '{primaryRowKey}' exceeded MaxReportRowBytes ({actualBytes} > {MaxReportRowBytes}).");
            continuations.Add(new AnalysisReportRow(
                WebContinuationKind,
                $"{primaryRowKey}|{chunkOrdinal:D6}",
                chunkOrdinal,
                json));
            chunkOrdinal++;
        }

        void EmitFragmentedField(string targetKind, string itemKey, string fieldName, string text)
        {
            // Determine slice boundaries by exact serialized UTF-8 JSON size so JSON escaping (e.g. quotes, control
            // chars, HTML angle brackets) and UTF-16 surrogate pairs never breach MaxReportRowBytes or corrupt text.
            List<string> slices = SliceTextForReportRow(
                text,
                slice => VersionedJson.From(new ClassicCompatibilityWebContinuationPayload(
                    web.SiteUrl,
                    web.WebUrl,
                    [],
                    [],
                    [],
                    [],
                    null,
                    new FragmentedFieldChunk(targetKind, itemKey, fieldName, 999999, 999999, slice))));
            int count = slices.Count;
            for (int i = 0; i < count; i++)
            {
                VersionedJson json = VersionedJson.From(new ClassicCompatibilityWebContinuationPayload(
                    web.SiteUrl,
                    web.WebUrl,
                    [],
                    [],
                    [],
                    [],
                    null,
                    new FragmentedFieldChunk(targetKind, itemKey, fieldName, i, count, slices[i])));
                AddContinuationRow(json);
            }
        }

        void EmitChunks<T>(
            T[] items,
            Func<T[], ClassicCompatibilityWebContinuationPayload> buildPayload,
            Func<T, long, T>? splitOversizedItem = null)
        {
            if (items.Length == 0) return;
            long emptyEnvelopeBytes = Encoding.UTF8.GetByteCount(VersionedJson.From(buildPayload([])).Json);
            long singleItemBudget = MaxReportRowBytes - emptyEnvelopeBytes - 128;
            List<T> buffer = [];
            long bytes = emptyEnvelopeBytes;

            void FlushBuffer()
            {
                if (buffer.Count == 0) return;
                while (buffer.Count > 0)
                {
                    VersionedJson candidate = VersionedJson.From(buildPayload(buffer.ToArray()));
                    if (Encoding.UTF8.GetByteCount(candidate.Json) <= MaxReportRowBytes)
                    {
                        AddContinuationRow(candidate);
                        buffer.Clear();
                        bytes = emptyEnvelopeBytes;
                        return;
                    }

                    if (buffer.Count == 1)
                        throw new InvalidOperationException(
                            $"Single continuation item of type {typeof(T).Name} exceeded MaxReportRowBytes ({Encoding.UTF8.GetByteCount(candidate.Json)} > {MaxReportRowBytes}).");

                    // Trim from the tail using binary shrink if JSON escaping pushed a multi-item batch slightly over.
                    int splitAt = Math.Max(1, buffer.Count / 2);
                    T[] head = buffer.GetRange(0, splitAt).ToArray();
                    VersionedJson headJson = VersionedJson.From(buildPayload(head));
                    while (splitAt > 1 && Encoding.UTF8.GetByteCount(headJson.Json) > MaxReportRowBytes)
                    {
                        splitAt = Math.Max(1, splitAt / 2);
                        head = buffer.GetRange(0, splitAt).ToArray();
                        headJson = VersionedJson.From(buildPayload(head));
                    }

                    AddContinuationRow(headJson);
                    buffer.RemoveRange(0, splitAt);
                }

                bytes = emptyEnvelopeBytes;
            }

            foreach (T rawItem in items)
            {
                T item = rawItem;
                long itemBytes = JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
                if (itemBytes > singleItemBudget && splitOversizedItem != null)
                {
                    // Flush prior items before emitting this item's fragments + stub so fragment reassembly is
                    // immediately scoped to one item at O(item) memory with zero cross-item key collision risk.
                    FlushBuffer();
                    item = splitOversizedItem(item, singleItemBudget);
                    itemBytes = JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
                    buffer.Add(item);
                    FlushBuffer();
                    continue;
                }

                if (buffer.Count > 0 && bytes + itemBytes > MaxReportRowBytes)
                    FlushBuffer();

                buffer.Add(item);
                bytes += itemBytes;
            }

            FlushBuffer();
        }

        EmitChunks(
            pages,
            slice => new(web.SiteUrl, web.WebUrl, slice, [], [], [], null),
            splitOversizedItem: (page, budget) =>
            {
                string key = page.Identity?.Key ?? $"{page.SiteUrl}|{page.WebUrl}|{page.PageUrl}";
                ClassicPageRow stub = JsonSerializer.Deserialize<ClassicPageRow>(JsonSerializer.SerializeToUtf8Bytes(page))!;
                FragmentFieldsUntilFits(
                    stub,
                    budget,
                    [
                        (nameof(ClassicPageRow.UnmappedWebParts), () => stub.UnmappedWebParts, () => stub.UnmappedWebParts = ""),
                    ],
                    (field, text) => EmitFragmentedField("Page", key, field, text));
                return stub;
            });

        EmitChunks(
            legacyParts,
            slice => new(web.SiteUrl, web.WebUrl, [], slice, [], [], null),
            splitOversizedItem: (part, budget) =>
            {
                string key = $"{part.PageUrl}|{part.WebPartIndex}";
                ClassicPageWebPart stub = CloneWebPart(part);
                FragmentFieldsUntilFits(
                    stub,
                    budget,
                    [
                        (nameof(ClassicPageWebPart.WebPartProperties), () => stub.WebPartProperties, () => stub.WebPartProperties = ""),
                        (nameof(ClassicPageWebPart.WebPartTitle), () => stub.WebPartTitle, () => stub.WebPartTitle = ""),
                        (nameof(ClassicPageWebPart.WebPartType), () => stub.WebPartType, () => stub.WebPartType = ""),
                    ],
                    (field, text) => EmitFragmentedField("Part", key, field, text));
                return stub;
            });

        EmitChunks(
            legacyDiscovery,
            slice => new(web.SiteUrl, web.WebUrl, [], [], slice, [], null),
            splitOversizedItem: (disc, budget) =>
            {
                string key = $"{disc.SiteUrl}|{disc.WebUrl}|{disc.RecordKey}";
                ClassicPageDiscovery stub = CloneDiscovery(disc);
                FragmentFieldsUntilFits(
                    stub,
                    budget,
                    [
                        (nameof(ClassicPageDiscovery.ErrorDetail), () => stub.ErrorDetail, () => stub.ErrorDetail = ""),
                        (nameof(ClassicPageDiscovery.EvidenceJson), () => stub.EvidenceJson, () => stub.EvidenceJson = ""),
                    ],
                    (field, text) => EmitFragmentedField("Discovery", key, field, text));
                return stub;
            });

        EmitChunks(
            spFiles,
            slice => new(web.SiteUrl, web.WebUrl, [], [], [], slice, null),
            splitOversizedItem: (file, budget) =>
            {
                string key = $"{file.SiteCollectionId:N}|{file.FileUniqueId:N}";
                SPFile stub = CloneSPFile(file);
                FragmentFieldsUntilFits(
                    stub,
                    budget,
                    [
                        (nameof(SPFile.AspxEvidenceJson), () => stub.AspxEvidenceJson, () => stub.AspxEvidenceJson = ""),
                        (nameof(SPFile.FileErrorDetail), () => stub.FileErrorDetail, () => stub.FileErrorDetail = ""),
                        (nameof(SPFile.ProvenanceJson), () => stub.ProvenanceJson, () => stub.ProvenanceJson = ""),
                        (nameof(SPFile.ItemMetadataFieldStatesJson), () => stub.ItemMetadataFieldStatesJson, () => stub.ItemMetadataFieldStatesJson = ""),
                    ],
                    (field, text) => EmitFragmentedField("File", key, field, text));
                return stub;
            });

        if (components != null)
        {
            ClassicComponentSource stubComp = components;
            if (!string.IsNullOrEmpty(stubComp.State.Error))
            {
                ClassicComponentSource probeComp = stubComp with { Rows = new Dictionary<string, JsonElement[]>(StringComparer.Ordinal) };
                if (Encoding.UTF8.GetByteCount(VersionedJson.From(new ClassicCompatibilityWebContinuationPayload(
                        web.SiteUrl, web.WebUrl, [], [], [], [], probeComp)).Json) > MaxReportRowBytes / 2)
                {
                    EmitFragmentedField("ComponentState", CollectionJson.WebKey(web.SiteUrl, web.WebUrl), "State.Error", stubComp.State.Error);
                    stubComp = stubComp with { State = stubComp.State with { Error = "" } };
                }
            }

            ClassicComponentSource emptyComp = stubComp with { Rows = new Dictionary<string, JsonElement[]>(StringComparer.Ordinal) };
            long compEnvelopeBytes = Encoding.UTF8.GetByteCount(
                VersionedJson.From(new ClassicCompatibilityWebContinuationPayload(
                    web.SiteUrl, web.WebUrl, [], [], [], [], emptyComp)).Json);
            long singleCompRowBudget = MaxReportRowBytes - compEnvelopeBytes - 128;

            Dictionary<string, List<JsonElement>> compBuffer = [];
            long compBytes = compEnvelopeBytes;
            bool emittedComponentMetadata = false;

            void FlushComponentChunk()
            {
                if (compBuffer.Count == 0) return;
                ClassicComponentSource chunkSource = stubComp with
                {
                    Rows = compBuffer.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal),
                };
                VersionedJson json = VersionedJson.From(new ClassicCompatibilityWebContinuationPayload(
                    web.SiteUrl, web.WebUrl, [], [], [], [], chunkSource));
                AddContinuationRow(json);
                emittedComponentMetadata = true;
                compBuffer.Clear();
                compBytes = compEnvelopeBytes;
            }

            if (stubComp.Rows.Count == 0)
            {
                AddContinuationRow(VersionedJson.From(new ClassicCompatibilityWebContinuationPayload(
                    web.SiteUrl, web.WebUrl, [], [], [], [], stubComp)));
                emittedComponentMetadata = true;
            }
            else
            {
                foreach (KeyValuePair<string, JsonElement[]> pair in stubComp.Rows.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    int rowIndex = 0;
                    foreach (JsonElement elem in pair.Value)
                    {
                        string rawJson = elem.GetRawText();
                        long elemBytes = Encoding.UTF8.GetByteCount(rawJson) + Encoding.UTF8.GetByteCount(pair.Key) + 16;
                        if (elemBytes > singleCompRowBudget)
                        {
                            FlushComponentChunk();
                            if (!emittedComponentMetadata)
                            {
                                AddContinuationRow(VersionedJson.From(new ClassicCompatibilityWebContinuationPayload(
                                    web.SiteUrl, web.WebUrl, [], [], [], [], emptyComp)));
                                emittedComponentMetadata = true;
                            }

                            EmitFragmentedField("ComponentRow", $"{pair.Key}|{rowIndex}", "$json", rawJson);
                            rowIndex++;
                            continue;
                        }

                        if (compBuffer.Count > 0 && compBytes + elemBytes > MaxReportRowBytes)
                            FlushComponentChunk();
                        if (!compBuffer.TryGetValue(pair.Key, out List<JsonElement>? list))
                        {
                            list = [];
                            compBuffer[pair.Key] = list;
                        }

                        list.Add(elem);
                        compBytes += elemBytes;
                        rowIndex++;
                    }
                }

                FlushComponentChunk();
            }
        }

        // Fragment any oversized WebFacts acquisition-state error messages so the primary Web row always fits <= 2 MiB.
        WebFacts stubWeb = web;
        if (Encoding.UTF8.GetByteCount(VersionedJson.From(new ClassicCompatibilityWebPayload(
                stubWeb, [], [], [], [], null, ContinuationChunkCount: 999999)).Json) > MaxReportRowBytes)
        {
            (string Name, Func<string?> Get, Action Clear)[] webStateFields =
            [
                ("State.Error", () => stubWeb.State.Error, () => stubWeb = stubWeb with { State = stubWeb.State with { Error = "" } }),
                ("WelcomePageState.Error", () => stubWeb.WelcomePageState.Error, () => stubWeb = stubWeb with { WelcomePageState = stubWeb.WelcomePageState with { Error = "" } }),
                ("CanModernizeState.Error", () => stubWeb.CanModernizeState.Error, () => stubWeb = stubWeb with { CanModernizeState = stubWeb.CanModernizeState with { Error = "" } }),
                ("HomeFallbackState.Error", () => stubWeb.HomeFallbackState.Error, () => stubWeb = stubWeb with { HomeFallbackState = stubWeb.HomeFallbackState with { Error = "" } }),
            ];
            foreach (var f in webStateFields
                         .Select(c => (c.Name, c.Get, c.Clear, Bytes: SerializedJsonBytes(c.Get())))
                         .Where(c => c.Bytes > 0)
                         .OrderByDescending(c => c.Bytes))
            {
                if (Encoding.UTF8.GetByteCount(VersionedJson.From(new ClassicCompatibilityWebPayload(
                        stubWeb, [], [], [], [], null, ContinuationChunkCount: 999999)).Json) <= MaxReportRowBytes)
                    break;
                EmitFragmentedField("WebFacts", CollectionJson.WebKey(web.SiteUrl, web.WebUrl), f.Name, f.Get()!);
                f.Clear();
            }
        }

        VersionedJson primaryJson = VersionedJson.From(new ClassicCompatibilityWebPayload(
            stubWeb, [], [], [], [], null, ContinuationChunkCount: continuations.Count));
        int primaryBytes = Encoding.UTF8.GetByteCount(primaryJson.Json);
        if (primaryBytes > MaxReportRowBytes)
            throw new InvalidOperationException(
                $"Primary Web report row for '{primaryRowKey}' exceeded MaxReportRowBytes ({primaryBytes} > {MaxReportRowBytes}).");

        List<AnalysisReportRow> emitted = new(continuations.Count + 1)
        {
            new AnalysisReportRow(WebKind, primaryRowKey, ordinal, primaryJson),
        };
        emitted.AddRange(continuations);
        return emitted;
    }

    private static int SerializedJsonBytes(string? value) =>
        string.IsNullOrEmpty(value) ? 0 : JsonSerializer.SerializeToUtf8Bytes(value).Length;

    /// <summary>
    /// Selects fragment candidates by their actual JSON-escaped byte contribution (descending) and keeps fragmenting
    /// until the remaining stub item fits within <paramref name="singleItemBudget"/> — independent of raw UTF-8 length,
    /// so multiple small fields with heavy JSON escaping (e.g. HTML angle brackets) never breach the 2 MiB ceiling.
    /// </summary>
    private static void FragmentFieldsUntilFits<T>(
        T stub,
        long singleItemBudget,
        (string FieldName, Func<string?> Get, Action Clear)[] candidates,
        Action<string, string> emitFragment)
    {
        var ordered = candidates
            .Select(c => (c.FieldName, c.Get, c.Clear, EscapedBytes: SerializedJsonBytes(c.Get())))
            .Where(c => c.EscapedBytes > 0)
            .OrderByDescending(c => c.EscapedBytes)
            .ToArray();

        foreach (var candidate in ordered)
        {
            if (JsonSerializer.SerializeToUtf8Bytes(stub).Length + 1 <= singleItemBudget)
                break;
            string text = candidate.Get()!;
            emitFragment(candidate.FieldName, text);
            candidate.Clear();
        }
    }

    private static long EstimateWebRawBytes(
        WebFacts web,
        ClassicPageRow[] pages,
        ClassicPageWebPart[] parts,
        ClassicPageDiscovery[] discovery,
        SPFile[] files,
        ClassicComponentSource? components)
    {
        long total = 512 + RawStrLen(web.SiteUrl) + RawStrLen(web.WebUrl) +
                     RawStrLen(web.State.Error) + RawStrLen(web.WelcomePageState.Error) +
                     RawStrLen(web.CanModernizeState.Error) + RawStrLen(web.HomeFallbackState.Error);
        foreach (ClassicPageRow p in pages)
        {
            total += 320 + RawStrLen(p.PageUrl) + RawStrLen(p.PageName) + RawStrLen(p.UnmappedWebParts);
            if (total > PreSerializeBypassThresholdBytes) return total;
        }

        foreach (ClassicPageWebPart wp in parts)
        {
            total += 256 + RawStrLen(wp.PageUrl) + RawStrLen(wp.WebPartType) + RawStrLen(wp.WebPartTitle) + RawStrLen(wp.WebPartProperties);
            if (total > PreSerializeBypassThresholdBytes) return total;
        }

        foreach (ClassicPageDiscovery d in discovery)
        {
            total += 256 + RawStrLen(d.Url) + RawStrLen(d.ErrorDetail) + RawStrLen(d.EvidenceJson);
            if (total > PreSerializeBypassThresholdBytes) return total;
        }

        foreach (SPFile f in files)
        {
            total += 320 + RawStrLen(f.ServerRelativeUrl) + RawStrLen(f.FileErrorDetail) + RawStrLen(f.ProvenanceJson) +
                     RawStrLen(f.ItemMetadataFieldStatesJson) + RawStrLen(f.AspxEvidenceJson);
            if (total > PreSerializeBypassThresholdBytes) return total;
        }

        if (components != null)
        {
            total += 256 + RawStrLen(components.State.Error);
            foreach (KeyValuePair<string, JsonElement[]> kv in components.Rows)
            {
                foreach (JsonElement el in kv.Value)
                {
                    total += el.GetRawText().Length + 16;
                    if (total > PreSerializeBypassThresholdBytes) return total;
                }
            }
        }

        return total;
    }

    /// <summary>
    /// Streams deferred <c>SiteCollectionScope:</c> payloads ONCE into an OS-auto-deleted anonymous SQLite temp table
    /// (<c>Data Source=;</c>) so analysis can visit sites in exact case-sensitive SQLite <c>BINARY</c> order (keeping
    /// coverage deduplication contiguous per site AND Web ordinals aligned with publishing summaries) with O(1) RAM and
    /// zero per-site point lookups against the assessment database.
    /// </summary>
    internal static async Task<(Func<string, SiteCollectionScope?> Lookup, IDisposable Handle)>
        BuildDeferredSiteReceiptLookupAsync(
            IAsyncEnumerable<byte[]?> receiptPayloads,
            CancellationToken token)
    {
        Microsoft.Data.Sqlite.SqliteConnection conn = new("Data Source=;Pooling=False;");
        await conn.OpenAsync(token);
        Microsoft.Data.Sqlite.SqliteCommand? lookupCmd = null;
        try
        {
            using (Microsoft.Data.Sqlite.SqliteCommand setup = conn.CreateCommand())
            {
                setup.CommandText =
                    """
                    PRAGMA journal_mode = OFF;
                    PRAGMA synchronous = OFF;
                    PRAGMA temp_store = FILE;
                    PRAGMA cache_size = -2000;
                    CREATE TABLE _receipts (SiteUrlLower TEXT PRIMARY KEY, Payload BLOB NOT NULL) WITHOUT ROWID;
                    """;
                await setup.ExecuteNonQueryAsync(token);
            }

            using (Microsoft.Data.Sqlite.SqliteTransaction tx = conn.BeginTransaction())
            {
                using Microsoft.Data.Sqlite.SqliteCommand ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO _receipts (SiteUrlLower, Payload) VALUES ($u, $p);";
                Microsoft.Data.Sqlite.SqliteParameter pUrl = ins.Parameters.Add("$u", Microsoft.Data.Sqlite.SqliteType.Text);
                Microsoft.Data.Sqlite.SqliteParameter pPayload = ins.Parameters.Add("$p", Microsoft.Data.Sqlite.SqliteType.Blob);

                await foreach (byte[]? payload in receiptPayloads.WithCancellation(token))
                {
                    if (payload == null) continue;
                    SiteCollectionScope receipt = CollectionJson.Read<SiteCollectionScope>(payload);
                    pUrl.Value = receipt.SiteUrl.ToLowerInvariant();
                    pPayload.Value = payload;
                    try
                    {
                        ins.ExecuteNonQuery();
                    }
                    catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19)
                    {
                        throw new SnapshotIntegrityException(
                            $"Duplicate deferred SiteCollectionScope receipt for '{receipt.SiteUrl}'.");
                    }
                }

                tx.Commit();
            }

            lookupCmd = conn.CreateCommand();
            lookupCmd.CommandText = "SELECT Payload FROM _receipts WHERE SiteUrlLower = $u LIMIT 1;";
            Microsoft.Data.Sqlite.SqliteParameter pKey = lookupCmd.Parameters.Add("$u", Microsoft.Data.Sqlite.SqliteType.Text);
            lookupCmd.Prepare();

            SiteCollectionScope? Lookup(string siteUrl)
            {
                pKey.Value = siteUrl.ToLowerInvariant();
                object? raw = lookupCmd.ExecuteScalar();
                return raw is byte[] bytes ? CollectionJson.Read<SiteCollectionScope>(bytes) : null;
            }

            return (Lookup, new ActionDisposable(() =>
            {
                lookupCmd.Dispose();
                conn.Dispose();
            }));
        }
        catch
        {
            lookupCmd?.Dispose();
            conn.Dispose();
            throw;
        }
    }

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        private Action? disposeAction = onDispose;
        public void Dispose() => Interlocked.Exchange(ref disposeAction, null)?.Invoke();
    }

    private static Microsoft.Data.Sqlite.SqliteConnection OpenUrlDedupScratch()
    {
        Microsoft.Data.Sqlite.SqliteConnection conn = new("Data Source=;Pooling=False;");
        conn.Open();
        try
        {
            using Microsoft.Data.Sqlite.SqliteCommand setup = conn.CreateCommand();
            setup.CommandText =
                """
                PRAGMA journal_mode = OFF;
                PRAGMA synchronous = OFF;
                PRAGMA temp_store = FILE;
                PRAGMA cache_size = -2000;
                CREATE TABLE _urls (UrlLower TEXT PRIMARY KEY) WITHOUT ROWID;
                """;
            setup.ExecuteNonQuery();
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static long RawStrLen(string? s) => s == null ? 0L : s.Length;

    private static List<string> SliceTextForReportRow(string text, Func<string, VersionedJson> buildEnvelope)
    {
        List<string> slices = [];
        int emptyBytes = Encoding.UTF8.GetByteCount(buildEnvelope("").Json);
        int maxPayloadBudget = (int)(MaxReportRowBytes - emptyBytes - 256);
        if (maxPayloadBudget <= 1024)
            throw new InvalidOperationException("Continuation envelope leaves insufficient room for fragmented field.");

        int pos = 0;
        while (pos < text.Length)
        {
            int remaining = text.Length - pos;
            int take = Math.Min(remaining, maxPayloadBudget);
            take = AvoidSplittingSurrogate(text, pos, take);

            while (take > 1)
            {
                string candidate = text.Substring(pos, take);
                int actualBytes = Encoding.UTF8.GetByteCount(buildEnvelope(candidate).Json);
                if (actualBytes <= MaxReportRowBytes) break;

                // Shrink proportionally based on actual overage (JSON escaping can expand up to 6x per char).
                double ratio = (double)(MaxReportRowBytes - emptyBytes - 512) / Math.Max(1, actualBytes - emptyBytes);
                int nextTake = Math.Max(1, Math.Min(take - 1, (int)(take * Math.Min(0.9, ratio))));
                take = AvoidSplittingSurrogate(text, pos, nextTake);
            }

            string finalSlice = text.Substring(pos, take);
            if (Encoding.UTF8.GetByteCount(buildEnvelope(finalSlice).Json) > MaxReportRowBytes)
                throw new InvalidOperationException("Fragmented field slice still exceeded MaxReportRowBytes.");
            slices.Add(finalSlice);
            pos += take;
        }

        return slices;
    }

    private static int AvoidSplittingSurrogate(string text, int pos, int take)
    {
        if (take > 1 && pos + take < text.Length && char.IsHighSurrogate(text[pos + take - 1]))
            return take - 1;
        return take;
    }

    private static ClassicPageWebPart CloneWebPart(ClassicPageWebPart src) =>
        new()
        {
            ScanId = src.ScanId,
            SiteUrl = src.SiteUrl,
            WebUrl = src.WebUrl,
            PageUrl = src.PageUrl,
            WebPartIndex = src.WebPartIndex,
            WebPartType = src.WebPartType,
            WebPartTypeShort = src.WebPartTypeShort,
            WebPartTitle = src.WebPartTitle,
            WebPartProperties = src.WebPartProperties,
            ZoneId = src.ZoneId,
            Row = src.Row,
            Column = src.Column,
            Order = src.Order,
            Hidden = src.Hidden,
            IsClosed = src.IsClosed,
            IsMappable = src.IsMappable,
        };

    private static ClassicPageDiscovery CloneDiscovery(ClassicPageDiscovery src) =>
        new()
        {
            ScanId = src.ScanId,
            SiteUrl = src.SiteUrl,
            WebUrl = src.WebUrl,
            RecordKey = src.RecordKey,
            RowType = src.RowType,
            ScopeType = src.ScopeType,
            ParentScopeKey = src.ParentScopeKey,
            Url = src.Url,
            FileName = src.FileName,
            ListId = src.ListId,
            SiteCollectionId = src.SiteCollectionId,
            WebId = src.WebId,
            FolderUniqueId = src.FolderUniqueId,
            FileUniqueId = src.FileUniqueId,
            ListItemId = src.ListItemId,
            CustomizedPageStatus = src.CustomizedPageStatus,
            PageType = src.PageType,
            ContentTypeId = src.ContentTypeId,
            SetupPath = src.SetupPath,
            HomePage = src.HomePage,
            LibraryHidden = src.LibraryHidden,
            ObservationMethod = src.ObservationMethod,
            DiscoveryStatus = src.DiscoveryStatus,
            AssessmentStatus = src.AssessmentStatus,
            ErrorStage = src.ErrorStage,
            ErrorCodes = src.ErrorCodes,
            ErrorDetail = src.ErrorDetail,
            ExpectedChildCount = src.ExpectedChildCount,
            ObservedChildCount = src.ObservedChildCount,
            ObservedAtUtc = src.ObservedAtUtc,
            EvidenceJson = src.EvidenceJson,
        };

    private static SPFile CloneSPFile(SPFile src) =>
        new()
        {
            SiteCollectionId = src.SiteCollectionId,
            FileUniqueId = src.FileUniqueId,
            ScanId = src.ScanId,
            WebId = src.WebId,
            ListId = src.ListId,
            FolderUniqueId = src.FolderUniqueId,
            ListItemId = src.ListItemId,
            Length = src.Length,
            SiteUrl = src.SiteUrl,
            WebUrl = src.WebUrl,
            ServerRelativeUrl = src.ServerRelativeUrl,
            FileName = src.FileName,
            ContentTypeId = src.ContentTypeId,
            CustomizedPageStatus = src.CustomizedPageStatus,
            SetupPath = src.SetupPath,
            FileReadState = src.FileReadState,
            FileErrorCodes = src.FileErrorCodes,
            FileErrorDetail = src.FileErrorDetail,
            ProvenanceJson = src.ProvenanceJson,
            CoverageState = src.CoverageState,
            FirstObservedAtUtc = src.FirstObservedAtUtc,
            ObservedAtUtc = src.ObservedAtUtc,
            ClientSideApplicationId = src.ClientSideApplicationId,
            HtmlFileType = src.HtmlFileType,
            FileType = src.FileType,
            BSN = src.BSN,
            WikiFieldHasValue = src.WikiFieldHasValue,
            ItemMetadataReadState = src.ItemMetadataReadState,
            ItemMetadataFieldStatesJson = src.ItemMetadataFieldStatesJson,
            NoExecuteRaw = src.NoExecuteRaw,
            NoExecuteSource = src.NoExecuteSource,
            NoExecuteReadState = src.NoExecuteReadState,
            AspxEvidenceJson = src.AspxEvidenceJson,
        };

    /// <summary>
    /// Stateful streaming reassembler for <see cref="FragmentedFieldChunk"/> slices within one Web's continuation
    /// sequence, shared by both SQLite compatibility materialization and CSV report export.
    /// </summary>
    internal sealed class WebFragmentAssembler
    {
        private sealed class PendingField(int expectedCount)
        {
            internal int ExpectedCount { get; } = expectedCount;
            internal int NextIndex { get; set; }
            internal StringBuilder Builder { get; } = new();
        }

        private readonly Dictionary<(string TargetKind, string ItemKey, string FieldName), PendingField> pending = [];

        internal bool HasPending => pending.Count > 0;

        /// <summary>
        /// Ingests one fragment chunk. For standalone <c>ComponentRow</c> fragments, returns the completed
        /// <c>(TableName, Element)</c> when the final fragment arrives; for item-attached fields, buffers until the
        /// immediately following stub item consumes it.
        /// </summary>
        internal (string TableName, JsonElement Element)? Ingest(FragmentedFieldChunk fragment)
        {
            if (fragment.FragmentCount <= 0 || fragment.FragmentIndex < 0 || fragment.FragmentIndex >= fragment.FragmentCount)
                throw new SnapshotIntegrityException(
                    $"Invalid fragmented field metadata ({fragment.FragmentIndex}/{fragment.FragmentCount}).");

            var key = (fragment.TargetKind, fragment.ItemKey, fragment.FieldName);
            if (!pending.TryGetValue(key, out PendingField? state))
            {
                if (fragment.FragmentIndex != 0)
                    throw new SnapshotIntegrityException(
                        $"Out-of-order fragmented field '{fragment.TargetKind}:{fragment.FieldName}' starting at index {fragment.FragmentIndex}.");
                state = new PendingField(fragment.FragmentCount);
                pending[key] = state;
            }
            else if (state.ExpectedCount != fragment.FragmentCount || state.NextIndex != fragment.FragmentIndex)
            {
                throw new SnapshotIntegrityException(
                    $"Corrupted fragment sequence for '{fragment.TargetKind}:{fragment.FieldName}' (expected {state.NextIndex}/{state.ExpectedCount}, saw {fragment.FragmentIndex}/{fragment.FragmentCount}).");
            }

            state.Builder.Append(fragment.TextSlice);
            state.NextIndex++;

            if (fragment.TargetKind == "ComponentRow" && state.NextIndex == state.ExpectedCount)
            {
                pending.Remove(key);
                int sep = fragment.ItemKey.IndexOf('|');
                if (sep <= 0)
                    throw new SnapshotIntegrityException("Invalid fragmented component row key.");
                string tableName = fragment.ItemKey[..sep];
                using JsonDocument doc = JsonDocument.Parse(state.Builder.ToString());
                return (tableName, doc.RootElement.Clone());
            }

            return null;
        }

        private string? Consume(string targetKind, string itemKey, string fieldName)
        {
            var key = (targetKind, itemKey, fieldName);
            if (!pending.TryGetValue(key, out PendingField? state))
                return null;
            if (state.NextIndex != state.ExpectedCount)
                throw new SnapshotIntegrityException(
                    $"Incomplete fragment sequence for '{targetKind}:{fieldName}' ({state.NextIndex}/{state.ExpectedCount}).");
            pending.Remove(key);
            return state.Builder.ToString();
        }

        internal ClassicPageRow ApplyToPage(ClassicPageRow page)
        {
            if (pending.Count == 0) return page;
            string key = page.Identity?.Key ?? $"{page.SiteUrl}|{page.WebUrl}|{page.PageUrl}";
            if (Consume("Page", key, nameof(ClassicPageRow.UnmappedWebParts)) is string unmapped)
                page.UnmappedWebParts = unmapped;
            return page;
        }

        internal ClassicPageWebPart ApplyToPart(ClassicPageWebPart part)
        {
            if (pending.Count == 0) return part;
            string key = $"{part.PageUrl}|{part.WebPartIndex}";
            if (Consume("Part", key, nameof(ClassicPageWebPart.WebPartProperties)) is string props)
                part.WebPartProperties = props;
            if (Consume("Part", key, nameof(ClassicPageWebPart.WebPartTitle)) is string title)
                part.WebPartTitle = title;
            if (Consume("Part", key, nameof(ClassicPageWebPart.WebPartType)) is string type)
                part.WebPartType = type;
            return part;
        }

        internal ClassicPageDiscovery ApplyToDiscovery(ClassicPageDiscovery disc)
        {
            if (pending.Count == 0) return disc;
            string key = $"{disc.SiteUrl}|{disc.WebUrl}|{disc.RecordKey}";
            if (Consume("Discovery", key, nameof(ClassicPageDiscovery.ErrorDetail)) is string detail)
                disc.ErrorDetail = detail;
            if (Consume("Discovery", key, nameof(ClassicPageDiscovery.EvidenceJson)) is string evidence)
                disc.EvidenceJson = evidence;
            return disc;
        }

        internal SPFile ApplyToFile(SPFile file)
        {
            if (pending.Count == 0) return file;
            string key = $"{file.SiteCollectionId:N}|{file.FileUniqueId:N}";
            if (Consume("File", key, nameof(SPFile.AspxEvidenceJson)) is string aspx)
                file.AspxEvidenceJson = aspx;
            if (Consume("File", key, nameof(SPFile.FileErrorDetail)) is string detail)
                file.FileErrorDetail = detail;
            if (Consume("File", key, nameof(SPFile.ProvenanceJson)) is string prov)
                file.ProvenanceJson = prov;
            if (Consume("File", key, nameof(SPFile.ItemMetadataFieldStatesJson)) is string meta)
                file.ItemMetadataFieldStatesJson = meta;
            return file;
        }

        internal WebFacts ApplyToWebFacts(WebFacts web)
        {
            if (pending.Count == 0) return web;
            string key = CollectionJson.WebKey(web.SiteUrl, web.WebUrl);
            if (Consume("WebFacts", key, "State.Error") is string stateErr)
                web = web with { State = web.State with { Error = stateErr } };
            if (Consume("WebFacts", key, "WelcomePageState.Error") is string wpErr)
                web = web with { WelcomePageState = web.WelcomePageState with { Error = wpErr } };
            if (Consume("WebFacts", key, "CanModernizeState.Error") is string cmErr)
                web = web with { CanModernizeState = web.CanModernizeState with { Error = cmErr } };
            if (Consume("WebFacts", key, "HomeFallbackState.Error") is string hfErr)
                web = web with { HomeFallbackState = web.HomeFallbackState with { Error = hfErr } };
            return web;
        }

        internal ClassicComponentSource ApplyToComponentState(ClassicComponentSource component)
        {
            if (pending.Count == 0) return component;
            string key = CollectionJson.WebKey(component.SiteUrl, component.WebUrl);
            if (Consume("ComponentState", key, "State.Error") is string err)
                component = component with { State = component.State with { Error = err } };
            return component;
        }

        internal SiteCollectionScope ApplyToSiteScope(SiteCollectionScope site)
        {
            if (pending.Count == 0) return site;
            if (Consume("SiteScope", site.SiteUrl, "State.Error") is string err)
                site = site with { State = site.State with { Error = err } };
            return site;
        }

        internal void EnsureComplete()
        {
            if (pending.Count > 0)
                throw new SnapshotIntegrityException(
                    $"Unconsumed fragmented field sequence(s) remaining after Web continuations ({pending.Count}).");
        }
    }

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
        return new(WebKind, $"{ordinal:D8}|{webKey}", ordinal, VersionedJson.From(payload));
    }

    /// <summary>
    /// Materializes <see cref="StreamScopeReportRows"/> for bounded unit tests; production publication iterates
    /// <see cref="StreamScopeReportRows"/> incrementally so multi-hundred-site error payloads stay O(1 site) in RAM.
    /// </summary>
    internal static IReadOnlyList<AnalysisReportRow> CreateScopeReportRows(
        ClassicCollectionScope scope,
        DiscoveryEvidence[] scopeDiscovery,
        IReadOnlyList<Guid>? auditChunkObservationIds = null) =>
        StreamScopeReportRows(scope, scopeDiscovery, auditChunkObservationIds).ToArray();

    /// <summary>
    /// Streams one Scope report row when the serialized payload fits within <see cref="MaxReportRowBytes"/> (byte-identical
    /// with existing publications), or incrementally yields bounded &lt;= 2 MiB <see cref="ScopeSiteChunkKind"/> rows
    /// (plus any spilled inline discovery rows) followed by the compact primary Scope row recording <c>SiteChunkCount</c>,
    /// keeping publication memory O(1 site) instead of buffering tenant-wide site error payloads.
    /// </summary>
    internal static IEnumerable<AnalysisReportRow> StreamScopeReportRows(
        ClassicCollectionScope scope,
        DiscoveryEvidence[] scopeDiscovery,
        IReadOnlyList<Guid>? auditChunkObservationIds = null)
    {
        // Synchronous wrapper for direct unit tests when no deferred per-site receipt resolution is required.
        var enumerator = StreamScopeReportRowsAsync(
            scope,
            scopeDiscovery,
            auditChunkObservationIds,
            resolveSiteAsync: null,
            streamReceiptsAsync: null,
            token: CancellationToken.None).GetAsyncEnumerator();
        try
        {
            while (enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                yield return enumerator.Current;
        }
        finally
        {
            enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Streams one Scope report row when the serialized payload fits within <see cref="MaxReportRowBytes"/> (byte-identical
    /// with existing publications), or incrementally yields bounded &lt;= 2 MiB <see cref="ScopeSiteChunkKind"/> rows
    /// (resolving any <see cref="SiteCollectionScope.DetailsInReceipt"/> sites one at a time via
    /// <paramref name="resolveSiteAsync"/>) followed by the compact primary Scope row recording <c>SiteChunkCount</c>,
    /// keeping end-to-end collection, analysis, and publication memory O(1 site).
    /// </summary>
    internal static async IAsyncEnumerable<AnalysisReportRow> StreamScopeReportRowsAsync(
        ClassicCollectionScope scope,
        DiscoveryEvidence[] scopeDiscovery,
        IReadOnlyList<Guid>? auditChunkObservationIds = null,
        Func<SiteCollectionScope, CancellationToken, Task<SiteCollectionScope>>? resolveSiteAsync = null,
        Func<CancellationToken, IAsyncEnumerable<SiteCollectionScope>>? streamReceiptsAsync = null,
        bool requiresChunkedFormat = false,
        long unrecognizedAuditRecordCount = 0,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token = default)
    {
        ClassicPageDiscovery[] legacyDiscovery = scopeDiscovery.Select(DiscoveryEvidenceMapper.ToLegacy).ToArray();
        Guid[]? auditIds = auditChunkObservationIds?.ToArray();
        bool anyDeferredReceipts =
            scope.SiteDetailsDeferredToReceipts ||
            scope.SiteWebsDeferredToReceipts ||
            scope.SiteCollections.Any(s => s.DetailsInReceipt);

        long rawEstimate = 512 + (auditIds?.Length ?? 0) * 40L;
        if (!anyDeferredReceipts)
        {
            foreach (string url in scope.SiteCollectionUrls) rawEstimate += url.Length + 8;
            foreach (SiteCollectionScope s in scope.SiteCollections)
            {
                rawEstimate += 128 + s.SiteUrl.Length + (s.State.Error?.Length ?? 0) + s.Webs.Length * 128L + (s.Evidence?.Length ?? 0) * 192L;
                if (rawEstimate > PreSerializeBypassThresholdBytes) break;
            }

            if (rawEstimate <= PreSerializeBypassThresholdBytes)
            {
                foreach (DiscoveryEvidence ev in scope.Evidence)
                {
                    rawEstimate += 256 + RawStrLen(ev.Url) + RawStrLen(ev.ErrorDetail) + RawStrLen(ev.EvidenceJson);
                    if (rawEstimate > PreSerializeBypassThresholdBytes) break;
                }
            }

            if (rawEstimate <= PreSerializeBypassThresholdBytes)
            {
                foreach (ClassicPageDiscovery d in legacyDiscovery)
                {
                    rawEstimate += 256 + RawStrLen(d.Url) + RawStrLen(d.ErrorDetail) + RawStrLen(d.EvidenceJson);
                    if (rawEstimate > PreSerializeBypassThresholdBytes) break;
                }
            }

            if (rawEstimate <= PreSerializeBypassThresholdBytes)
            {
                ClassicCompatibilityScopePayload fullPayload = new(
                    scope,
                    legacyDiscovery,
                    auditIds,
                    UnrecognizedAuditRecordCount: unrecognizedAuditRecordCount);
                VersionedJson fullJson = VersionedJson.From(fullPayload);
                if (Encoding.UTF8.GetByteCount(fullJson.Json) <= MaxReportRowBytes)
                {
                    yield return new AnalysisReportRow(
                        requiresChunkedFormat ? ChunkedScopeKind : ScopeKind,
                        "assessment",
                        0,
                        fullJson);
                    yield break;
                }
            }
        }

        int emittedSiteChunks = 0;
        long emptySiteChunkBytes = Encoding.UTF8.GetByteCount(
            VersionedJson.From(new ClassicCompatibilityScopeSiteChunkPayload([], [])).Json);
        long singleSiteBudget = MaxReportRowBytes - emptySiteChunkBytes - 128;

        // Avoid allocating a tenant-wide HashSet<string> when SiteCollectionUrls matches SiteCollections 1:1 (the
        // standard validated case); only fall back to an OS-auto-deleted disk-backed SQLite set when extra unaligned
        // URLs exist.
        bool urlsAligned = scope.SiteCollectionUrls.Length == scope.SiteCollections.Length;
        if (urlsAligned)
        {
            for (int i = 0; i < scope.SiteCollectionUrls.Length; i++)
            {
                if (!string.Equals(scope.SiteCollectionUrls[i], scope.SiteCollections[i].SiteUrl, StringComparison.OrdinalIgnoreCase))
                {
                    urlsAligned = false;
                    break;
                }
            }
        }

        using Microsoft.Data.Sqlite.SqliteConnection? urlDedupConn = urlsAligned ? null : OpenUrlDedupScratch();
        using Microsoft.Data.Sqlite.SqliteCommand? urlDedupInsert = urlDedupConn?.CreateCommand();
        Microsoft.Data.Sqlite.SqliteParameter? pDedupUrl = null;
        if (urlDedupInsert != null)
        {
            urlDedupInsert.CommandText = "INSERT OR IGNORE INTO _urls (UrlLower) VALUES ($u);";
            pDedupUrl = urlDedupInsert.Parameters.Add("$u", Microsoft.Data.Sqlite.SqliteType.Text);
        }

        bool TryMarkUrlIncluded(string url)
        {
            if (urlsAligned) return true;
            pDedupUrl!.Value = url.ToLowerInvariant();
            return urlDedupInsert!.ExecuteNonQuery() > 0;
        }

        List<string> urlBuf = [];
        List<SiteCollectionScope> siteBuf = [];
        long chunkBytes = emptySiteChunkBytes;

        AnalysisReportRow BuildSiteChunk()
        {
            VersionedJson json = VersionedJson.From(
                new ClassicCompatibilityScopeSiteChunkPayload(urlBuf.ToArray(), siteBuf.ToArray()));
            int actualBytes = Encoding.UTF8.GetByteCount(json.Json);
            if (actualBytes > MaxReportRowBytes)
                throw new InvalidOperationException(
                    $"Scope site chunk exceeded MaxReportRowBytes ({actualBytes} > {MaxReportRowBytes}).");
            AnalysisReportRow row = new(ScopeSiteChunkKind, $"scope:sites:{emittedSiteChunks:D6}", emittedSiteChunks, json);
            emittedSiteChunks++;
            urlBuf.Clear();
            siteBuf.Clear();
            chunkBytes = emptySiteChunkBytes;
            return row;
        }

        // Stream ScopeSiteChunkKind rows immediately (resolving deferred per-site receipts ONLY for non-Complete sites
        // whose State.Error was deferred — avoiding redundant receipt reads for healthy succeeded sites AND using a
        // single batched UTF-8 ordinal prefix merge stream when streamReceiptsAsync is supplied instead of O(N) point reads!).
        bool anyFailedDeferredSites = scope.SiteCollections.Any(s =>
            !s.State.Succeeded &&
            string.IsNullOrEmpty(s.State.Error) &&
            scope.NeedsReceiptResolution(s));
        bool useBatchedReceiptStream = anyFailedDeferredSites && streamReceiptsAsync != null;
        int[] emitOrder = Enumerable.Range(0, scope.SiteCollections.Length).ToArray();
        if (useBatchedReceiptStream)
        {
            Array.Sort(
                emitOrder,
                (left, right) => AnalysisReportDigest.Utf8Ordinal.Compare(
                    scope.SiteCollections[left].SiteUrl.ToLowerInvariant(),
                    scope.SiteCollections[right].SiteUrl.ToLowerInvariant()));
        }

        await using IAsyncEnumerator<SiteCollectionScope>? receiptEnum = useBatchedReceiptStream
            ? streamReceiptsAsync!(token).GetAsyncEnumerator(token)
            : null;
        SiteCollectionScope? currentReceipt = null;
        string? lastMatchedLower = null;
        SiteCollectionScope? lastMatchedReceipt = null;
        bool receiptExhausted = receiptEnum == null;

        async Task<SiteCollectionScope> NextFailedReceiptAsync(string expectedSiteUrl)
        {
            string expectedLower = expectedSiteUrl.ToLowerInvariant();
            if (lastMatchedReceipt != null &&
                string.Equals(lastMatchedLower, expectedLower, StringComparison.Ordinal))
            {
                return lastMatchedReceipt;
            }

            while (!receiptExhausted)
            {
                if (currentReceipt == null)
                {
                    if (!await receiptEnum!.MoveNextAsync())
                    {
                        receiptExhausted = true;
                        break;
                    }

                    currentReceipt = receiptEnum.Current;
                }

                string receiptLower = currentReceipt.SiteUrl.ToLowerInvariant();
                int cmp = AnalysisReportDigest.Utf8Ordinal.Compare(receiptLower, expectedLower);
                if (cmp < 0)
                {
                    currentReceipt = null;
                    continue;
                }

                if (cmp == 0)
                {
                    lastMatchedLower = expectedLower;
                    lastMatchedReceipt = currentReceipt;
                    currentReceipt = null;
                    return lastMatchedReceipt;
                }

                break;
            }

            throw new SnapshotIntegrityException($"Deferred SiteCollectionScope receipt is missing for '{expectedSiteUrl}'.");
        }

        foreach (int siteIdx in emitOrder)
        {
            SiteCollectionScope rawSite = scope.SiteCollections[siteIdx];
            bool needsResolution =
                !rawSite.State.Succeeded &&
                string.IsNullOrEmpty(rawSite.State.Error) &&
                scope.NeedsReceiptResolution(rawSite);
            SiteCollectionScope resolved = needsResolution
                ? (useBatchedReceiptStream
                    ? await NextFailedReceiptAsync(rawSite.SiteUrl)
                    : resolveSiteAsync != null
                        ? await resolveSiteAsync(rawSite, token)
                        : rawSite)
                : rawSite;
            SiteCollectionScope site = resolved with { Webs = [], Evidence = [], DetailsInReceipt = false };
            long siteBytes = JsonSerializer.SerializeToUtf8Bytes(site).Length +
                             JsonSerializer.SerializeToUtf8Bytes(site.SiteUrl).Length + 4;
            if (siteBytes > singleSiteBudget && !string.IsNullOrEmpty(site.State.Error))
            {
                if (urlBuf.Count > 0 || siteBuf.Count > 0)
                    yield return BuildSiteChunk();

                List<string> errSlices = SliceTextForReportRow(
                    site.State.Error,
                    slice => VersionedJson.From(new ClassicCompatibilityScopeSiteChunkPayload(
                        [],
                        [],
                        new FragmentedFieldChunk("SiteScope", site.SiteUrl, "State.Error", 999999, 999999, slice))));
                int count = errSlices.Count;
                for (int i = 0; i < count; i++)
                {
                    VersionedJson fragJson = VersionedJson.From(new ClassicCompatibilityScopeSiteChunkPayload(
                        [],
                        [],
                        new FragmentedFieldChunk("SiteScope", site.SiteUrl, "State.Error", i, count, errSlices[i])));
                    int fragBytes = Encoding.UTF8.GetByteCount(fragJson.Json);
                    if (fragBytes > MaxReportRowBytes)
                        throw new InvalidOperationException(
                            $"Scope site error fragment exceeded MaxReportRowBytes ({fragBytes} > {MaxReportRowBytes}).");
                    yield return new AnalysisReportRow(
                        ScopeSiteChunkKind, $"scope:sites:{emittedSiteChunks:D6}", emittedSiteChunks, fragJson);
                    emittedSiteChunks++;
                }

                site = site with { State = site.State with { Error = "" } };
                siteBuf.Add(site);
                if (TryMarkUrlIncluded(site.SiteUrl))
                    urlBuf.Add(site.SiteUrl);
                yield return BuildSiteChunk();
                continue;
            }

            if ((siteBuf.Count > 0 || urlBuf.Count > 0) && chunkBytes + siteBytes > MaxReportRowBytes)
                yield return BuildSiteChunk();
            siteBuf.Add(site);
            if (TryMarkUrlIncluded(site.SiteUrl))
                urlBuf.Add(site.SiteUrl);
            chunkBytes += siteBytes;
        }

        if (!urlsAligned)
        {
            foreach (string url in scope.SiteCollectionUrls)
            {
                if (!TryMarkUrlIncluded(url)) continue;
                long urlBytes = JsonSerializer.SerializeToUtf8Bytes(url).Length + 2;
                if ((siteBuf.Count > 0 || urlBuf.Count > 0) && chunkBytes + urlBytes > MaxReportRowBytes)
                    yield return BuildSiteChunk();
                urlBuf.Add(url);
                chunkBytes += urlBytes;
            }
        }

        if (urlBuf.Count > 0 || siteBuf.Count > 0)
            yield return BuildSiteChunk();

        ClassicCollectionScope compactScope = scope with
        {
            SiteCollectionUrls = [],
            SiteCollections = [],
            Evidence = [],
        };

        long inlineDiscoveryEstimate = 0;
        foreach (ClassicPageDiscovery d in legacyDiscovery)
        {
            inlineDiscoveryEstimate += 256 + RawStrLen(d.Url) + RawStrLen(d.ErrorDetail) + RawStrLen(d.EvidenceJson);
            if (inlineDiscoveryEstimate > PreSerializeBypassThresholdBytes) break;
        }

        VersionedJson? primaryJson = null;
        if (inlineDiscoveryEstimate <= PreSerializeBypassThresholdBytes)
        {
            VersionedJson candidate = VersionedJson.From(new ClassicCompatibilityScopePayload(
                compactScope,
                legacyDiscovery,
                auditIds,
                SiteChunkCount: emittedSiteChunks,
                UnrecognizedAuditRecordCount: unrecognizedAuditRecordCount));
            if (Encoding.UTF8.GetByteCount(candidate.Json) <= MaxReportRowBytes)
                primaryJson = candidate;
        }

        if (primaryJson == null)
        {
            int inlineChunkOrd = 0;
            int inlineGlobalOrd = 0;
            foreach (AnalysisReportRow spilledRow in CreateLegacyDiscoveryChunkReportRows(
                         "scope:inline", ref inlineChunkOrd, ref inlineGlobalOrd, legacyDiscovery))
                yield return spilledRow;
            primaryJson = VersionedJson.From(new ClassicCompatibilityScopePayload(
                compactScope,
                [],
                auditIds,
                SiteChunkCount: emittedSiteChunks,
                UnrecognizedAuditRecordCount: unrecognizedAuditRecordCount));
        }

        int primaryBytes = Encoding.UTF8.GetByteCount(primaryJson.Json);
        if (primaryBytes > MaxReportRowBytes)
            throw new InvalidOperationException(
                $"Primary Scope report row exceeded MaxReportRowBytes ({primaryBytes} > {MaxReportRowBytes}).");

        // Chunked scope publications emit ChunkedScopeKind ("ClassicCompatibilityScopeV2") so older readers that
        // look only for "ClassicCompatibilityScope" fail closed instead of silently exporting incomplete reports.
        yield return new AnalysisReportRow(ChunkedScopeKind, "assessment", 0, primaryJson);
    }

    /// <summary>Creates the scope-and-coverage report row without exposing Storage types to analysis modules.</summary>
    internal static AnalysisReportRow CreateScopeReportRow(
        ClassicCollectionScope scope,
        DiscoveryEvidence[] scopeDiscovery,
        IReadOnlyList<Guid>? auditChunkObservationIds = null,
        long unrecognizedAuditRecordCount = 0)
    {
        ClassicCompatibilityScopePayload payload = new(
            scope,
            scopeDiscovery.Select(DiscoveryEvidenceMapper.ToLegacy).ToArray(),
            auditChunkObservationIds?.ToArray(),
            UnrecognizedAuditRecordCount: unrecognizedAuditRecordCount);
        return new(ScopeKind, "assessment", 0, VersionedJson.From(payload));
    }

    /// <summary>
    /// Emits bounded &lt;= 2 MiB <see cref="DiscoveryKind"/> rows (plus deterministic UTF-16-surrogate-safe
    /// <see cref="DiscoveryFragmentKind"/> rows for any individual discovery item whose <c>ErrorDetail</c> or
    /// <c>EvidenceJson</c> exceeds the single-row budget) so no discovery publication row ever exceeds 2 MiB.
    /// </summary>
    internal static IReadOnlyList<AnalysisReportRow> CreateDiscoveryChunkReportRows(
        string scopeOrWebKey,
        ref int chunkOrdinal,
        ref int globalOrdinal,
        IReadOnlyList<DiscoveryEvidence> discovery,
        int maxRowsPerChunk = int.MaxValue)
    {
        ClassicPageDiscovery[] legacy = discovery.Select(DiscoveryEvidenceMapper.ToLegacy).ToArray();
        return CreateLegacyDiscoveryChunkReportRows(scopeOrWebKey, ref chunkOrdinal, ref globalOrdinal, legacy, maxRowsPerChunk);
    }

    private static IReadOnlyList<AnalysisReportRow> CreateLegacyDiscoveryChunkReportRows(
        string scopeOrWebKey,
        ref int chunkOrdinal,
        ref int globalOrdinal,
        ClassicPageDiscovery[] items,
        int maxRowsPerChunk = int.MaxValue)
    {
        if (items.Length == 0) return [];
        List<AnalysisReportRow> emitted = [];
        long emptyEnvelopeBytes = Encoding.UTF8.GetByteCount(VersionedJson.From(Array.Empty<ClassicPageDiscovery>()).Json);
        long singleItemBudget = MaxReportRowBytes - emptyEnvelopeBytes - 128;

        int localChunkOrd = chunkOrdinal;
        int localGlobalOrd = globalOrdinal;
        List<ClassicPageDiscovery> buffer = [];
        long bytes = emptyEnvelopeBytes;

        void AddDiscoveryRow(ClassicPageDiscovery[] slice)
        {
            VersionedJson json = VersionedJson.From(slice);
            int actualBytes = Encoding.UTF8.GetByteCount(json.Json);
            if (actualBytes > MaxReportRowBytes)
                throw new InvalidOperationException(
                    $"Discovery report row '{scopeOrWebKey}|{localChunkOrd:D6}' exceeded MaxReportRowBytes ({actualBytes} > {MaxReportRowBytes}).");
            emitted.Add(new AnalysisReportRow(
                DiscoveryKind,
                $"{scopeOrWebKey}|{localChunkOrd:D6}",
                localGlobalOrd++,
                json));
            localChunkOrd++;
        }

        void FlushBuffer()
        {
            if (buffer.Count == 0) return;
            while (buffer.Count > 0)
            {
                VersionedJson candidate = VersionedJson.From(buffer.ToArray());
                if (Encoding.UTF8.GetByteCount(candidate.Json) <= MaxReportRowBytes)
                {
                    AddDiscoveryRow(buffer.ToArray());
                    buffer.Clear();
                    bytes = emptyEnvelopeBytes;
                    return;
                }

                if (buffer.Count == 1)
                    throw new InvalidOperationException(
                        $"Single discovery item exceeded MaxReportRowBytes ({Encoding.UTF8.GetByteCount(candidate.Json)} > {MaxReportRowBytes}).");

                int splitAt = Math.Max(1, buffer.Count / 2);
                ClassicPageDiscovery[] head = buffer.GetRange(0, splitAt).ToArray();
                while (splitAt > 1 && Encoding.UTF8.GetByteCount(VersionedJson.From(head).Json) > MaxReportRowBytes)
                {
                    splitAt = Math.Max(1, splitAt / 2);
                    head = buffer.GetRange(0, splitAt).ToArray();
                }

                AddDiscoveryRow(head);
                buffer.RemoveRange(0, splitAt);
            }

            bytes = emptyEnvelopeBytes;
        }

        void EmitDiscoveryFragments(string itemKey, string fieldName, string text)
        {
            List<string> slices = SliceTextForReportRow(
                text,
                slice => VersionedJson.From(new FragmentedFieldChunk("Discovery", itemKey, fieldName, 999999, 999999, slice)));
            int count = slices.Count;
            int fragBatchId = localChunkOrd;
            for (int i = 0; i < count; i++)
            {
                VersionedJson fragJson = VersionedJson.From(
                    new FragmentedFieldChunk("Discovery", itemKey, fieldName, i, count, slices[i]));
                int actualBytes = Encoding.UTF8.GetByteCount(fragJson.Json);
                if (actualBytes > MaxReportRowBytes)
                    throw new InvalidOperationException(
                        $"Discovery fragment row exceeded MaxReportRowBytes ({actualBytes} > {MaxReportRowBytes}).");
                emitted.Add(new AnalysisReportRow(
                    DiscoveryFragmentKind,
                    $"{scopeOrWebKey}|{fragBatchId:D6}|{fieldName}|{i:D6}",
                    i,
                    fragJson));
            }
        }

        foreach (ClassicPageDiscovery rawItem in items)
        {
            ClassicPageDiscovery item = rawItem;
            long itemBytes = JsonSerializer.SerializeToUtf8Bytes(item).Length + 1;
            if (itemBytes > singleItemBudget)
            {
                FlushBuffer();
                string itemKey = $"{item.SiteUrl}|{item.WebUrl}|{item.RecordKey}";
                ClassicPageDiscovery stub = CloneDiscovery(item);
                FragmentFieldsUntilFits(
                    stub,
                    singleItemBudget,
                    [
                        (nameof(ClassicPageDiscovery.ErrorDetail), () => stub.ErrorDetail, () => stub.ErrorDetail = ""),
                        (nameof(ClassicPageDiscovery.EvidenceJson), () => stub.EvidenceJson, () => stub.EvidenceJson = ""),
                    ],
                    (field, text) => EmitDiscoveryFragments(itemKey, field, text));

                buffer.Add(stub);
                FlushBuffer();
                continue;
            }

            if (buffer.Count > 0 && (buffer.Count >= maxRowsPerChunk || bytes + itemBytes > MaxReportRowBytes))
                FlushBuffer();

            buffer.Add(item);
            bytes += itemBytes;
        }

        FlushBuffer();
        chunkOrdinal = localChunkOrd;
        globalOrdinal = localGlobalOrd;
        return emitted;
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

            PageIdentity owner = owners[AddressKey(page.SiteUrl, page.WebUrl, page.PageUrl, identity.ObjectKind)];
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

    /// <summary>
    /// Builds the report address-ownership key: URI-normalized for URI-addressed <see cref="PageObjectKind.ListItem"/>
    /// rows (matching audit join semantics so encoding-equivalent Posts display forms never double-count usage) and
    /// literal path-case for decoded physical <see cref="PageObjectKind.File"/> rows (so <c>A%20B</c> and <c>A B</c>
    /// stay distinct).
    /// </summary>
    internal static (string Site, string Web, string Url) AddressKey(
        string siteUrl,
        string webUrl,
        string pageUrl,
        PageObjectKind objectKind = PageObjectKind.File) =>
        (
            siteUrl.ToUpperInvariant(),
            webUrl.ToUpperInvariant(),
            objectKind == PageObjectKind.ListItem
                ? ClassicPageAuditAnalysis.AuditUriKey(pageUrl)
                : ClassicPageAuditAnalysis.LocatorKey(pageUrl));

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
            (string Site, string Web, string Url) key = AddressKey(siteUrl, webUrl, pageUrl, identity.ObjectKind);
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
        ApplyWebPageReadinessRollup(row, source, selected, discovery);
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
    /// Computes per-Web page readiness rollups while respecting measurement availability recorded on each page's
    /// discovery disposition: partially measured Web Part pages count in <c>PagesWithWebParts</c>, whereas
    /// <c>MappableWebPartPages</c>, <c>UnmappedWebPartPages</c>, and <c>AvgMappingPercentage</c> include only fully
    /// measurable pages (exact parity with <see cref="ClassicReportCsvProjection"/>).
    /// </summary>
    private static void ApplyWebPageReadinessRollup(
        ClassicWebSummary summary,
        WebFacts web,
        ClassicPage[] pages,
        ClassicPageDiscovery[] discovery)
    {
        HashSet<(Guid SiteId, Guid FileId)>? partFailedById = null;
        HashSet<(Guid SiteId, Guid FileId)>? mappingWithheldById = null;
        HashSet<string>? partFailedByUrl = null;
        HashSet<string>? mappingWithheldByUrl = null;

        foreach (ClassicPageDiscovery disp in discovery)
        {
            if (disp.RowType != "Page" || string.IsNullOrEmpty(disp.ErrorStage)) continue;
            if (disp.SiteUrl != summary.SiteUrl || disp.WebUrl != summary.WebUrl) continue;

            bool partFailed = false;
            bool mappingWithheld = false;
            foreach (string stage in disp.ErrorStage.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (stage == "WebPartAssessment")
                {
                    partFailed = true;
                    mappingWithheld = true;
                }
                else if (stage is ClassicWebPartReadStates.PropertiesStage or ClassicWebPartReadStates.ExportXmlStage)
                {
                    mappingWithheld = true;
                }
            }

            if (!partFailed && !mappingWithheld) continue;

            if (disp.SiteCollectionId is Guid sid && disp.FileUniqueId is Guid fid)
            {
                if (partFailed) (partFailedById ??= []).Add((sid, fid));
                if (mappingWithheld) (mappingWithheldById ??= []).Add((sid, fid));
            }
            else if (!string.IsNullOrEmpty(disp.Url))
            {
                if (partFailed) (partFailedByUrl ??= new(StringComparer.OrdinalIgnoreCase)).Add(disp.Url);
                if (mappingWithheld) (mappingWithheldByUrl ??= new(StringComparer.OrdinalIgnoreCase)).Add(disp.Url);
            }
        }

        int pagesWithWebParts = 0;
        int mappable = 0;
        int unmapped = 0;
        int uncustomizedHome = 0;
        double mappingSum = 0;

        foreach (ClassicPage page in pages)
        {
            bool uncustomizedHomePage = page.UncustomizedHomePage;
            if (page.HomePage == true &&
                page.SiteCollectionId == web.SiteCollectionId &&
                page.WebId == web.WebId &&
                web.CanModernizeState.Succeeded)
            {
                uncustomizedHomePage = web.CanModernizeHomepage == true;
                page.UncustomizedHomePage = uncustomizedHomePage;
            }

            if (uncustomizedHomePage) uncustomizedHome++;
            if (page.WebPartCount <= 0) continue;

            bool partFailed =
                (page.SiteCollectionId is Guid sid && page.FileUniqueId is Guid fid &&
                 partFailedById?.Contains((sid, fid)) == true) ||
                (!string.IsNullOrEmpty(page.PageUrl) && partFailedByUrl?.Contains(page.PageUrl) == true);
            if (partFailed) continue;

            pagesWithWebParts++;

            bool mappingWithheld =
                (page.SiteCollectionId is Guid msid && page.FileUniqueId is Guid mfid &&
                 mappingWithheldById?.Contains((msid, mfid)) == true) ||
                (!string.IsNullOrEmpty(page.PageUrl) && mappingWithheldByUrl?.Contains(page.PageUrl) == true);
            if (mappingWithheld) continue;

            mappingSum += page.MappingPercentage;
            if (page.MappingPercentage >= 100) mappable++;
            else unmapped++;
        }

        int measured = mappable + unmapped;
        summary.PagesWithWebParts = pagesWithWebParts;
        summary.MappableWebPartPages = mappable;
        summary.UnmappedWebPartPages = unmapped;
        summary.UncustomizedHomePages = uncustomizedHome;
        summary.AvgMappingPercentage = measured == 0 ? 0 : mappingSum / measured;
    }

    /// <summary>
    /// Running accumulator (O(1) scalar totals + O(distinct templates + remediation codes) per site) producing the
    /// exact same <see cref="ClassicSiteSummary"/> totals as <see cref="BuildSite"/> without retaining all Web summaries.
    /// </summary>
    internal sealed class SiteSummaryAccumulator
    {
        private readonly List<string> subWebTemplatesOrder = [];
        private readonly HashSet<string> subWebTemplatesSeen = new(StringComparer.Ordinal);
        private readonly SortedSet<string> remediationCodes = new(StringComparer.Ordinal);
        private string? rootWebTemplate;
        private int webCount;
        private int subWebCount;
        private int subWebDepth;
        private DateTime? lastItemUserModifiedDate;
        private int classicLists;
        private int modernLists;
        private int classicPages;
        private int modernPages;
        private int classicWikiPages;
        private int classicAspxPages;
        private int classicBlogPages;
        private int classicWebPartPages;
        private int classicPublishingPages;
        private int pagesWithWebParts;
        private int mappableWebPartPages;
        private int unmappedWebPartPages;
        private int uncustomizedHomePages;
        private double weightedMappingSum;
        private int classicWorkflows;
        private int classicInfoPathForms;
        private int classicExtensibilities;
        private int sharePointAddIns;
        private int azureAcsPrincipals;
        private int publishingWebCount;

        internal int WebCount => webCount;
        internal int PublishingWebCount => publishingWebCount;

        internal void Add(ClassicWebSummary web)
        {
            webCount++;
            if (web.IsClassicPublishingSite || web.ClassicPublishingPages > 0)
                publishingWebCount++;

            if (web.WebUrl == "/")
            {
                rootWebTemplate ??= web.Template;
            }
            else
            {
                subWebCount++;
                int depth = web.WebUrl.Count(c => c == '/');
                if (depth > subWebDepth) subWebDepth = depth;
                string tpl = web.Template ?? "";
                if (subWebTemplatesSeen.Add(tpl))
                    subWebTemplatesOrder.Add(tpl);
            }

            if (lastItemUserModifiedDate == null || web.LastItemUserModifiedDate > lastItemUserModifiedDate.Value)
                lastItemUserModifiedDate = web.LastItemUserModifiedDate;

            classicLists += web.ClassicLists;
            modernLists += web.ModernLists;
            classicPages += web.ClassicPages;
            modernPages += web.ModernPages;
            classicWikiPages += web.ClassicWikiPages;
            classicAspxPages += web.ClassicASPXPages;
            classicBlogPages += web.ClassicBlogPages;
            classicWebPartPages += web.ClassicWebPartPages;
            classicPublishingPages += web.ClassicPublishingPages;
            pagesWithWebParts += web.PagesWithWebParts;
            mappableWebPartPages += web.MappableWebPartPages;
            unmappedWebPartPages += web.UnmappedWebPartPages;
            uncustomizedHomePages += web.UncustomizedHomePages;
            int measuredWebPages = web.MappableWebPartPages + web.UnmappedWebPartPages;
            weightedMappingSum += web.AvgMappingPercentage * measuredWebPages;
            classicWorkflows += web.ClassicWorkflows;
            classicInfoPathForms += web.ClassicInfoPathForms;
            classicExtensibilities += web.ClassicExtensibilities;
            sharePointAddIns += web.SharePointAddIns;
            azureAcsPrincipals += web.AzureACSPrincipals;

            if (!string.IsNullOrEmpty(web.AggregatedRemediationCodes))
            {
                foreach (string code in web.AggregatedRemediationCodes.Split(','))
                    if (!string.IsNullOrEmpty(code))
                        remediationCodes.Add(code);
            }
        }

        internal ClassicSiteSummary Build(Guid assessment, string siteUrl) =>
            new()
            {
                ScanId = assessment,
                SiteUrl = siteUrl,
                RootWebTemplate = rootWebTemplate,
                SubWebTemplates = string.Join(',', subWebTemplatesOrder),
                SubWebCount = subWebCount,
                SubWebDepth = subWebDepth,
                LastItemUserModifiedDate = lastItemUserModifiedDate ?? default,
                ClassicLists = classicLists,
                ModernLists = modernLists,
                ClassicPages = classicPages,
                ModernPages = modernPages,
                ClassicWikiPages = classicWikiPages,
                ClassicASPXPages = classicAspxPages,
                ClassicBlogPages = classicBlogPages,
                ClassicWebPartPages = classicWebPartPages,
                ClassicPublishingPages = classicPublishingPages,
                PagesWithWebParts = pagesWithWebParts,
                MappableWebPartPages = mappableWebPartPages,
                UnmappedWebPartPages = unmappedWebPartPages,
                UncustomizedHomePages = uncustomizedHomePages,
                AvgMappingPercentage = (mappableWebPartPages + unmappedWebPartPages) == 0
                    ? 0
                    : weightedMappingSum / (mappableWebPartPages + unmappedWebPartPages),
                ClassicWorkflows = classicWorkflows,
                ClassicInfoPathForms = classicInfoPathForms,
                ClassicExtensibilities = classicExtensibilities,
                SharePointAddIns = sharePointAddIns,
                AzureACSPrincipals = azureAcsPrincipals,
                AggregatedRemediationCodes = string.Join(',', remediationCodes),
            };

        internal void Reset()
        {
            subWebTemplatesOrder.Clear();
            subWebTemplatesSeen.Clear();
            remediationCodes.Clear();
            rootWebTemplate = null;
            webCount = 0;
            subWebCount = 0;
            subWebDepth = 0;
            lastItemUserModifiedDate = null;
            classicLists = 0;
            modernLists = 0;
            classicPages = 0;
            modernPages = 0;
            classicWikiPages = 0;
            classicAspxPages = 0;
            classicBlogPages = 0;
            classicWebPartPages = 0;
            classicPublishingPages = 0;
            pagesWithWebParts = 0;
            mappableWebPartPages = 0;
            unmappedWebPartPages = 0;
            uncustomizedHomePages = 0;
            weightedMappingSum = 0;
            classicWorkflows = 0;
            classicInfoPathForms = 0;
            classicExtensibilities = 0;
            sharePointAddIns = 0;
            azureAcsPrincipals = 0;
            publishingWebCount = 0;
        }
    }

    /// <summary>
    /// Aggregates existing Web summaries into the established per-site counts and weighted readiness totals.
    /// </summary>
    internal static ClassicSiteSummary BuildSite(
        Guid assessment,
        string siteUrl,
        IReadOnlyCollection<ClassicWebSummary> webs)
    {
        SiteSummaryAccumulator acc = new();
        foreach (ClassicWebSummary web in webs) acc.Add(web);
        return acc.Build(assessment, siteUrl);
    }
}