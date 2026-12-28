using FluentAssertions;
using PnP.Scanning.Core.Discovery;
using System.Net;
using Xunit;

namespace PnP.Scanning.Core.Tests.Discovery;

/// <summary>Checks the rule that keeps the forms request of the User Information List from being sent.</summary>
public sealed class AspxSystemListFormsPolicyTests
{
    /// <summary>Checks that the rule names version 2, its review and the platform build only.</summary>
    [Fact]
    public void RuleNamesVersionTwoAndThePlatformBuildOnly()
    {
        AspxSurfaceDispositionRule rule = AspxSystemListFormsPolicy.Create(
            new Dictionary<string, string> { ["baseTemplate"] = "112" },
            "/sites/a/_catalogs/users",
            "16.0.27000.12000");

        rule.Should().NotBeNull();
        rule.RuleId.Should().Be("sharepoint-user-information-list-forms");
        rule.RuleVersion.Should().Be("v2");
        rule.ReasonCode.Should().Be("user_information_list_forms_not_requested");
        rule.ReviewRef.Should().Be("sharepoint-user-information-list-forms/v2@2026-12-17");
        rule.EvidenceRefs.Should().Equal("platform-build:16.0.27000.12000");
    }

    /// <summary>Checks that the rule decides from the list alone: no response can trigger it.</summary>
    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData((HttpStatusCode)0)]
    public void RuleMatchesNoResponse(HttpStatusCode status)
    {
        AspxSurfaceDispositionRule rule = AspxSystemListFormsPolicy.Create(
            new Dictionary<string, string> { ["baseTemplate"] = "112" },
            "/sites/a/_catalogs/users/",
            null);

        rule.Applies(
                new SharePointRestPage(
                    new Uri("https://contoso.sharepoint.com/sites/a/_api/web/lists"),
                    status,
                    Array.Empty<System.Text.Json.JsonElement>(),
                    null,
                    "digest",
                    "fixture",
                    DiscoveryTerminalOutcome.Failed,
                    "http_400"))
            .Should()
            .BeFalse();
    }

    /// <summary>Checks that a list other than the User Information List gets no rule.</summary>
    [Fact]
    public void OtherListsGetNoRule()
    {
        AspxSystemListFormsPolicy.Create(
                new Dictionary<string, string> { ["baseTemplate"] = "100" },
                "/sites/a/_catalogs/users",
                "16.0.27000.12000")
            .Should()
            .BeNull();
        AspxSystemListFormsPolicy.Create(
                new Dictionary<string, string> { ["baseTemplate"] = "112" },
                "/sites/a/Lists/Tasks",
                "16.0.27000.12000")
            .Should()
            .BeNull();
        AspxSystemListFormsPolicy.Create(
                new Dictionary<string, string> { ["baseTemplate"] = "missing" },
                "/sites/a/_catalogs/users",
                "16.0.27000.12000")
            .Should()
            .BeNull();
    }
}
