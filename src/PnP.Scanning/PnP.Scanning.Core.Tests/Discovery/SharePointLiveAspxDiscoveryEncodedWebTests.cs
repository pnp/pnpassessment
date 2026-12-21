using FluentAssertions;
using PnP.Scanning.Core.Discovery;
using PnP.Scanning.Core.Services;
using Xunit;

namespace PnP.Scanning.Core.Tests.Discovery;

/// <summary>
/// The root folder of a web whose address holds a space or a letter outside ASCII is looked up by the decoded path of
/// the address, the path SharePoint takes and answers, so its identity is known.
/// </summary>
public sealed partial class SharePointLiveAspxDiscoveryProviderTests
{
    /// <summary>
    /// The address escapes the space (%20) and the é (%C3%A9). The stand-in answers the decoded path, as SharePoint
    /// does: the lookup sends that path, and the identity of the web's root folder is known, with no gap.
    /// </summary>
    [Theory]
    [InlineData("/sites/a/sub%20web", "/sites/a/sub web")]
    [InlineData("/sites/a/caf%C3%A9", "/sites/a/café")]
    [InlineData("/sites/a/plain", "/sites/a/plain")]
    public async Task The_root_folder_of_a_web_with_an_escaped_address_is_known(string address, string decoded)
    {
        using FolderFactory factory = new FolderFactory();
        factory.Client.AnsweredFolderPath = path => Uri.UnescapeDataString(path);
        using SharePointLiveAspxDiscoveryProvider provider = new(
            new SharePointLiveAspxDiscoveryOptions("test", "authorized-web", "folder-test-v1", new string('a', 64)),
            factory,
            new AspxWebAcquisitionContext(
                Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
                WebUrl,
                Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
                new Uri("https://contoso.sharepoint.com" + address),
                address,
                "STS#0"));

        DiscoveryScopeRegistration root = await WebRootAsync(provider);
        await ReadBatchesAsync(provider, root);

        factory.Client.FolderReadPaths.Should().ContainSingle().Which.Should().Be(decoded);
        AspxSurfaceDenominatorRow identity = provider.ReferenceCollector.ReadSurfaceEvidence()
            .Single(row => row.SurfaceId.StartsWith("folder-identity:", StringComparison.Ordinal));
        identity.TerminalOutcome.Should().Be(DiscoveryTerminalOutcome.Complete);
        provider.ReferenceCollector.ReadGaps()
            .Should()
            .NotContain(gap => gap.EndsWith(IncompleteListingRules.FolderIdentityUnavailableCode, StringComparison.Ordinal));
    }
}
