#nullable enable
using System.Text.Json.Serialization;
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Site;

namespace PnP.Scanning.Core.ClassicPages.Contracts.Module;

/// <summary>
/// Freezes selected sites, Web enumeration, options, audit window, and scope evidence.
/// When <see cref="SiteDetailsDeferredToReceipts"/> or <see cref="SiteWebsDeferredToReceipts"/> is true, sites omitted
/// from the inline 256 KiB budget have their full <c>Webs</c>, <c>State.Error</c>, and <c>Evidence</c> stored solely in
/// per-site <c>SiteCollectionScope:{siteUrl}</c> receipts without bloating <c>CollectionScope:assessment</c>.
/// </summary>
internal sealed record ClassicCollectionScope(
    string[] SiteCollectionUrls,
    SiteCollectionScope[] SiteCollections,
    bool ExplicitSites,
    ClassicCollectionOptions Options,
    DateTime AuditWindowStart,
    DateTime AuditWindowEnd,
    DiscoveryEvidence[] Evidence,
    bool ClassicComponentsRequested = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SiteDetailsDeferredToReceipts = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SiteWebsDeferredToReceipts = false)
{
    internal const string InlineScopeKind = "CollectionScope";
    internal const string DeferredScopeKind = "CollectionScopeV2";

    internal bool NeedsReceiptResolution(SiteCollectionScope site) =>
        site.DetailsInReceipt ||
        (SiteWebsDeferredToReceipts && site.Webs.Length == 0) ||
        (SiteDetailsDeferredToReceipts &&
         string.IsNullOrEmpty(site.State.Error) &&
         (site.Evidence == null || site.Evidence.Length == 0));
}