#nullable enable
using System.Text.Json;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;

namespace PnP.Scanning.Core.ClassicPages.Analysis.Page;

/// <summary>
/// Binds native file identity to an evidence-based ASPX classification and source digest.
/// </summary>
internal sealed record PhysicalFileAnalysis(
    Guid SiteCollectionId,
    Guid FileUniqueId,
    Guid? WebId,
    Guid? ListId,
    int? ListItemId,
    AspxPageClassification? Classification,
    string? HandlerResolution,
    string? SourceSha256);

/// <summary>
/// Classifies physical files independently of item-backed page admission.
/// </summary>
internal static class PhysicalFileAnalysisRules
{
    /// <summary>
    /// Classifies acquired ASPX bytes (or already-parsed handler facts) independently of file admission and preserves native identity.
    /// </summary>
    internal static PhysicalFileAnalysis Analyze(PhysicalFileFacts file)
    {
        AspxPageEvidence? evidence = file.AspxEvidenceJson == null
            ? null
            : JsonSerializer.Deserialize<AspxPageEvidence>(file.AspxEvidenceJson) ??
              throw new InvalidDataException("ASPX evidence must be an object.");
        AspxSourceFacts? source =
            evidence?.OriginalBytes == null ? null : AspxSourceParser.Parse(evidence.OriginalBytes);
        string? handler = source != null ? source.Handler : evidence?.PageHandler;
        string? resolution = source != null
            ? source.Resolution
            : evidence?.HandlerResolution is "NotRequested" or "PendingAnalysis"
                ? null
                : evidence?.HandlerResolution;
        string? sha256 = source?.Sha256 ?? evidence?.SourceSha256;
        AspxPageClassification? classification = ClassifyFile(
            file.SiteUrl,
            file.WebUrl,
            file.ServerRelativeUrl,
            handler,
            evidence?.ListTemplate,
            evidence?.IsListView,
            evidence?.IsListForm,
            evidence?.IsCatalog);
        return new(
            file.SiteCollectionId,
            file.FileUniqueId,
            file.WebId,
            file.ListId,
            file.ListItemId,
            classification,
            resolution,
            sha256);
    }

    /// <summary>Shared ASPX path predicate used identically by file analysis and report unclassified-page counting.</summary>
    internal static bool IsClassifiableAspxPath(string? serverRelativeUrl) =>
        serverRelativeUrl?.EndsWith(".aspx", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Classifies a stored file path using the exact membership and web-relative path rules of analysis.</summary>
    internal static AspxPageClassification? ClassifyFile(
        string? siteUrl,
        string? webUrl,
        string? serverRelativeUrl,
        string? handler,
        int? listTemplate,
        bool? isListView,
        bool? isListForm,
        bool? isCatalog) =>
        IsClassifiableAspxPath(serverRelativeUrl)
            ? AspxPageClassifier.Classify(
                handler,
                listTemplate,
                isListView,
                isListForm,
                isCatalog,
                WebRelativePath(siteUrl, webUrl, serverRelativeUrl))
            : null;

    /// <summary>
    /// Resolves ASPX source bytes into compact parsed metadata with OriginalBytes stripped so reports and SPFiles
    /// never carry raw multi-MB payloads.
    /// </summary>
    internal static string ParseAndStripOriginalBytes(string evidenceJson, string? aspxSourceObservationJson = null)
    {
        byte[]? sourceBytes = null;
        if (aspxSourceObservationJson != null)
        {
            AspxPageEvidence? sourceEvidence =
                JsonSerializer.Deserialize<AspxPageEvidence>(aspxSourceObservationJson);
            sourceBytes = sourceEvidence?.OriginalBytes;
        }

        return ParseAndStripOriginalBytes(evidenceJson, sourceBytes);
    }

    /// <summary>
    /// Parses ASPX evidence using pre-validated raw bytes (avoiding double JSON/base64 decoding of large ASPX payloads)
    /// and strips OriginalBytes from the returned JSON.
    /// </summary>
    internal static string ParseAndStripOriginalBytes(string evidenceJson, byte[]? resolvedOriginalBytes)
    {
        AspxPageEvidence evidence = JsonSerializer.Deserialize<AspxPageEvidence>(evidenceJson) ??
                                    throw new InvalidDataException("ASPX evidence must be an object.");
        byte[]? bytes = evidence.OriginalBytes ?? resolvedOriginalBytes;
        if (bytes == null) return evidenceJson;
        AspxSourceFacts parsed = AspxSourceParser.Parse(bytes);
        AspxPageEvidence compact = evidence with
        {
            SourceSha256 = parsed.Sha256,
            PageHandler = parsed.Handler,
            HandlerResolution = parsed.Resolution,
            PageDeclaration = parsed.Declaration,
            SourceError = parsed.Error ?? evidence.SourceError,
            OriginalBytes = null,
        };
        return JsonSerializer.Serialize(compact);
    }

    /// <summary>Returns a captured file path relative to its owning Web when that relationship is known.</summary>
    private static string? WebRelativePath(string? siteUrl, string? webUrl, string? serverRelativeUrl)
    {
        if (siteUrl == null || webUrl == null || serverRelativeUrl == null) return null;
        string? locator = siteUrl.TrimEnd('/') + (webUrl == "/" ? "" : webUrl);
        if (!Uri.TryCreate(locator, UriKind.Absolute, out Uri? web)) return null;
        string? prefix = Uri.UnescapeDataString(web.AbsolutePath).TrimEnd('/') + "/";
        return serverRelativeUrl.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? serverRelativeUrl[prefix.Length..]
            : null;
    }
}