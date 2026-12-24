using System.Text.Json.Serialization;
using PnP.Scanning.Core.ClassicPages.Contracts.Shared;
#nullable enable
using PnP.Scanning.Core.ClassicPages.Contracts.Page;
using PnP.Scanning.Core.ClassicPages.Contracts.Web;

namespace PnP.Scanning.Core.ClassicPages.Contracts.Site;

/// <summary>
/// Retains one site's fixed Web identities, templates, and enumeration evidence.
/// When <see cref="DetailsInReceipt"/> is true, oversized <c>State.Error</c> or <c>Evidence</c> payloads are stored in
/// the site's dedicated <c>SiteCollectionScope:{siteUrl}</c> receipt instead of duplicated inside assessment-wide
/// <c>CollectionScope:assessment</c>, keeping collection and analysis O(1 site) in RAM.
/// </summary>
internal sealed record SiteCollectionScope(
    string SiteUrl,
    WebScope[] Webs,
    SourceReadState State,
    DiscoveryEvidence[]? Evidence = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DetailsInReceipt = false);