#nullable enable
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;
using PnP.Scanning.Core.Storage;

namespace PnP.Scanning.Core.ClassicPages.Compatibility;

/// <summary>
/// Establishes measurement availability from sealed acquisition states and immutable analysis diagnostics, never default numeric values.
/// </summary>
internal sealed record ClassicPageMeasurements(
    bool PartCountKnown,
    bool MappingKnown,
    bool HomeFallbackKnown,
    string WebPartsReadState,
    string MappingReadState,
    string HomeFallbackReadState)
{
    /// <summary>
    /// Distinguishes a read empty part set from withheld file-only mapping and proves both halves of a completed home fallback.
    /// </summary>
    internal static ClassicPageMeasurements FromCaptured(
        FilePageEvidence input,
        ClassicPageRow page,
        ClassicPageDiscovery disposition,
        WebFacts web,
        int publishedParts)
    {
        string[] stages = disposition.ErrorStage?.Split(';', StringSplitOptions.RemoveEmptyEntries) ?? [];
        bool partFailure = stages.Contains("WebPartAssessment", StringComparer.Ordinal);
        bool partialExportXmlFailure = stages.Contains(ClassicWebPartReadStates.ExportXmlStage, StringComparer.Ordinal);
        bool assessed = input.FileLevelOnly || input.MetadataState.Succeeded;
        // Web parts read in part (a part whose properties SharePoint could not read, or whose export XML could not be
        // parsed while sibling parts succeeded) are counted; their mapping is withheld since an unread part has unknown type.
        bool partsKnown = assessed && ClassicWebPartReadStates.Read(input.WebPartsState) && !partFailure;
        bool readinessType =
            (page.AssessmentPageType ?? page.PageType) is "WikiPage" or "WebPartPage" or "PublishingPage";
        bool mappingKnown = partsKnown && input.WebPartsState.Succeeded && !partialExportXmlFailure &&
                            (input.FileLevelOnly ? publishedParts > 0 : readinessType);
        bool fallbackKnown = page.HomePage == true && !input.FileLevelOnly && readinessType && partsKnown &&
                             web.HomeFallbackState.Succeeded && input.HomeFallbackState.Succeeded;
        string webPartsReadState = partsKnown && partialExportXmlFailure && input.WebPartsState.Succeeded
            ? ClassicWebPartReadStates.Partial
            : input.WebPartsState.Status;
        return new(
            partsKnown,
            mappingKnown,
            fallbackKnown,
            webPartsReadState,
            mappingKnown
                ? "Computed"
                : partsKnown && input.FileLevelOnly && publishedParts == 0
                    ? "WithheldFileOnlyEmpty"
                    : "Unavailable",
            input.HomeFallbackState.Status);
    }
}