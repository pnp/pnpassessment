namespace PnP.Scanning.Core.Discovery;

/// <summary>
/// The rule that keeps the forms request of the User Information List from being sent. SharePoint refuses that request
/// on every site collection, so sending it only records a failure where nothing is missing. Version 2 decides from the
/// list alone, before any request, and the forms of the list are recorded as excluded by this rule.
/// </summary>
internal static class AspxSystemListFormsPolicy
{
    internal const int UserInformationListTemplate = 112;
    internal const string RuleId = "sharepoint-user-information-list-forms";
    internal const string RuleVersion = "v2";
    internal const string ReasonCode = "user_information_list_forms_not_requested";

    /// <summary>Names the rule version and the date it was reviewed.</summary>
    internal const string ReviewRef = RuleId + "/" + RuleVersion + "@2026-12-17";

    /// <summary>
    /// Returns the rule for the User Information List (list template 112 whose root folder ends in
    /// <c>/_catalogs/users</c>) and null for every other list.
    /// </summary>
    internal static AspxSurfaceDispositionRule Create(IReadOnlyDictionary<string, string> metadata,
        string rootFolder, string platformBuildRef)
    {
        if (metadata == null || !metadata.TryGetValue("baseTemplate", out var templateValue) ||
            !int.TryParse(templateValue, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var template) ||
            template != UserInformationListTemplate || string.IsNullOrWhiteSpace(rootFolder) ||
            !rootFolder.TrimEnd('/').EndsWith("/_catalogs/users", StringComparison.OrdinalIgnoreCase))
            return null;
        var platform = string.IsNullOrWhiteSpace(platformBuildRef) ? "unbound-build" : platformBuildRef;
        var material = string.Join('|', RuleId, RuleVersion, UserInformationListTemplate,
            "/_catalogs/users", platform, "PolicyExcluded", "request-not-sent");
        // The review reference and the evidence list are written to discovery.csv, so they name the rule and the
        // platform build only. No response triggers this rule: it applies before the request.
        return new(RuleId, RuleVersion, DiscoveryHash.Of(material), ReviewRef,
            platform, 0, null, ReasonCode,
            "policy-excluded;request-not-sent",
            new[]
            {
                $"platform-build:{platform}",
            });
    }
}
