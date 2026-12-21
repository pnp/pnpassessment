namespace PnP.Scanning.Core.Discovery;

internal sealed record AspxSurfaceDispositionRule(
    string RuleId,
    string RuleVersion,
    string RuleHash,
    string ReviewRef,
    string PlatformBinding,
    int TriggerStatusCode,
    string TriggerErrorCode,
    string ReasonCode,
    string ClassificationEffect,
    IReadOnlyList<string> EvidenceRefs)
{
    /// <summary>
    /// Checks whether a response is the one the rule expects. A rule with no trigger status applies before any request
    /// and never matches a response.
    /// </summary>
    internal bool Applies(SharePointRestPage page) => page != null && TriggerStatusCode > 0 &&
        (int)page.StatusCode == TriggerStatusCode &&
        (string.IsNullOrWhiteSpace(TriggerErrorCode) ||
            string.Equals(page.ErrorCode, TriggerErrorCode, StringComparison.Ordinal));
}
