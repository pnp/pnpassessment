using PnP.Scanning.Core.ClassicPages.Collection.Discovery;
using PnP.Core.Admin.Model.SharePoint;
using PnP.Core.Auth;
using PnP.Core.Model.SharePoint;
using PnP.Core.Services;
using PnP.Scanning.Core.Authentication;
using PnP.Scanning.Core.Scanners;
using PnP.Scanning.Core.Storage;
using Serilog;
using System.Linq.Expressions;
using PnP.Scanning.Core.Discovery.Aspx;
using System.Text.Json;

namespace PnP.Scanning.Core.Services
{
    /// <summary>
    /// Enumerates selected sites and Webs while retaining original scope and policy evidence.
    /// </summary>
    internal sealed class SiteEnumerationManager
    {
        private const string TemplatePolicyObservationVersion = "web-template-exclusions/v1";
        private readonly IPnPContextFactory contextFactory;

        public SiteEnumerationManager(StorageManager storageManager, IPnPContextFactory pnpContextFactory)
        {
            StorageManager = storageManager;
            contextFactory = pnpContextFactory;
        }

        internal StorageManager StorageManager { get; private set; }

        /// <summary>Builds the declared or tenant-authoritative site selection and retains enumeration failures and home-page scope evidence without claiming an empty tenant.</summary>
        internal async Task<List<string>> EnumerateSiteCollectionsToScanAsync(
            StartRequest start,
            AuthenticationManager authenticationManager,
            Action<string> feedback,
            ICollection<ClassicPageDiscovery> discoveryEvidence = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<string> list = new();
            ClassicOptions classicOptions = OptionsBase.FromScannerInput(start) as ClassicOptions;
            bool fullPageDiscovery = classicOptions is { Pages: true };
            bool homePageOnly = classicOptions is { Pages: true, HomePageOnly: true };
            Exception authorityError = null;

            Log.Information("Building list of site collections to assess");

            if (!string.IsNullOrEmpty(start.SitesList))
            {
                Log.Information("Building list of site collections: using sites list");
                HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
                foreach (string site in LoadSitesFromList(start.SitesList, new char[] { ',' }))
                {
                    string siteToAdd = site.ToLowerInvariant().TrimEnd('/');

                    if (seen.Add(siteToAdd))
                    {
                        list.Add(siteToAdd);
                    }
                    else
                    {
                        Log.Information("Site collection {SiteCollection} was already added", siteToAdd);
                    }
                }

                feedback.Invoke($"Loaded {list.Count} site collections from the passed siteslist parameter");
            }
            else if (!string.IsNullOrEmpty(start.SitesFile))
            {
                Log.Information("Building list of site collections: using sites file");
                HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
                foreach (string[] row in LoadSitesFromCsv(start.SitesFile, new char[] { ',' }))
                {
                    string siteToAdd = row[0].ToLowerInvariant().TrimEnd('/');
                    if (!string.IsNullOrEmpty(siteToAdd))
                    {
                        if (seen.Add(siteToAdd))
                        {
                            list.Add(siteToAdd);
                        }
                        else
                        {
                            Log.Information("Site collection {SiteCollection} was already added", siteToAdd);
                        }
                    }
                }

                feedback.Invoke($"Loaded {list.Count} site collections from the passed file {start.SitesFile}");
            }
            else if (!string.IsNullOrEmpty(start.Tenant))
            {
                Log.Information("Building list of site collections: using tenant scope");

                try
                {
                    using (PnPContext context = await contextFactory.CreateAsync(
                               new Uri(AuthenticationManager.GetSiteFromTenant(start.Tenant)),
                               new ExternalAuthenticationProvider((resourceUri, scopes) =>
                               {
                                   return authenticationManager.GetAccessTokenAsync(scopes)
                                       .GetAwaiter()
                                       .GetResult();
                               }),
                               cancellationToken))
                    {
                        // Page discovery must not widen the existing non-personal scan scope.
                        VanityUrlOptions vanityUrlOptions = null;

                        Log.Information(
                            "Vanity URLs passed in: my site host {MySiteHostUrl} and tenant admin {AdminCenterUrl}",
                            start.MySiteHostUrl,
                            start.AdminCenterUrl);

                        if (!string.IsNullOrEmpty(start.MySiteHostUrl) && !string.IsNullOrEmpty(start.AdminCenterUrl))
                        {
                            vanityUrlOptions = new VanityUrlOptions
                            {
                                AdminCenterUri = new Uri(start.AdminCenterUrl),
                                MySiteHostUri = new Uri(start.MySiteHostUrl)
                            };

                            Log.Information("VanityUrlOptions instance populated");
                        }

                        List<ISiteCollection> siteCollections = await context.GetSiteCollectionManager()
                            .GetSiteCollectionsAsync(
                                // ASPX admission is template-based, not a hard-wired personal-host filter.
                                filter: fullPageDiscovery
                                    ? SiteCollectionFilter.Default
                                    : SiteCollectionFilter.ExcludePersonalSites,
                                vanityUrlOptions: vanityUrlOptions);
                        foreach (ISiteCollection siteCollection in siteCollections)
                        {
                            list.Add(siteCollection.Url.ToString());
                        }
                    }
                }
                catch (Exception ex) when (fullPageDiscovery && ex is not OperationCanceledException)
                {
                    authorityError = ex;
                    // A failed authority is not an empty tenant. Schedule the known root while
                    // retaining the error in the native scan's discovery report.
                    list.Add(AuthenticationManager.GetSiteFromTenant(start.Tenant).TrimEnd('/'));
                    feedback.Invoke("Tenant enumeration failed; retaining its error and scheduling the known root.");
                }

                feedback.Invoke($"Enumerated {list.Count} site collections for tenant {start.Tenant}");
            }

#if DEBUG
            // Insert a set of dummy site collections for testing purposes
            if (!string.IsNullOrEmpty(start.Mode) && 
                start.Mode == Mode.Test.ToString() &&
                list.Count == 0)
            {
                int sitesToScan = 10;
                PropertyRequest numberOfSitesProperty =
 start.Properties.FirstOrDefault(p => p.Property == Constants.StartTestNumberOfSites);

                if (numberOfSitesProperty != null)
                {
                    sitesToScan = int.Parse(numberOfSitesProperty.Value);
                }

                for (int i = 0; i < sitesToScan; i++)
                {
                    list.Add($"https://bertonline.sharepoint.com/sites/prov-{i}");
                }
            }
#endif
            Log.Information("Assessment scope defined: {SitesToScan} site collections will be assessed", list.Count);
            cancellationToken.ThrowIfCancellationRequested();

            if (fullPageDiscovery && discoveryEvidence != null)
            {
                bool declared = !string.IsNullOrWhiteSpace(start.SitesList) ||
                                !string.IsNullOrWhiteSpace(start.SitesFile);
                ClassicPageDiscovery row = new ClassicPageDiscovery
                {
                    RecordKey = "assessment:site-selection",
                    RowType = "Scope",
                    ScopeType = declared ? "SiteSelection" : "Tenant",
                    Url =
                        !string.IsNullOrEmpty(start.Tenant)
                            ? AuthenticationManager.GetSiteFromTenant(start.Tenant)
                            : null,
                    DiscoveryStatus =
                        authorityError == null
                            ? "Complete"
                            : AssessmentWebDiscovery.Status(AssessmentWebDiscovery.Classify(authorityError)),
                    ExpectedChildCount = authorityError == null ? list.Count : null,
                    ObservedChildCount = list.Count,
                    ObservationMethod = declared ? "DeclaredSites" : "PnPCoreTenantAuthority",
                    ObservedAtUtc = DateTime.UtcNow,
                };
                if (authorityError != null)
                    AssessmentWebDiscovery.AddError(
                        row,
                        "EnumerateSites",
                        AssessmentWebDiscovery.ErrorCode(authorityError),
                        AssessmentWebDiscovery.ErrorDetail(authorityError));
                discoveryEvidence.Add(row);
                if (homePageOnly)
                {
                    discoveryEvidence.Add(
                        new ClassicPageDiscovery
                        {
                            RecordKey = "assessment:page-selection",
                            RowType = "Scope",
                            ScopeType = "PageSelection",
                            Url = "WelcomePage",
                            DiscoveryStatus = "Complete",
                            ObservationMethod = ClassicAspxProjectionContract.HomePageOnly,
                            ObservedAtUtc = DateTime.UtcNow,
                        });
                }
            }

            return list;
        }

        /// <summary>Replays pending checkpoints or enumerates all webs before applying each observed template policy, retaining excluded-parent child independence.</summary>
        internal async Task<WebEnumerationResult> EnumerateWebsToScanAsync(
            Guid scanId,
            string siteCollectionUrl,
            OptionsBase options,
            AuthenticationManager authenticationManager,
            bool isRestart,
            CancellationToken cancellationToken = default,
            string contextPropertyKey = Constants.PnPContextPropertyScanId)
        {
            List<EnumeratedWeb> webUrlsToScan = new();
            List<ClassicPageDiscovery> templateEvidence = new List<ClassicPageDiscovery>();

            if (isRestart)
            {
                // When we're enumerating webs for a scan restart we might already have done this 
                // previously and so only the webs not processed should be handled again
                List<EnumeratedWeb> websToRestart =
                    await StorageManager.WebsToRestartScanningAsync(scanId, siteCollectionUrl);
                if (websToRestart != null && websToRestart.Count > 0)
                {
                    Log.Information(
                        "Loaded {Count} webs for restarting assessment {ScanId} with site collection {SiteCollectionUrl}",
                        websToRestart.Count,
                        scanId,
                        siteCollectionUrl);
                    return new(websToRestart, IsCheckpointReplay: true);
                }
            }

            // Ensure these props are already loaded when the site is loaded into the PnPContext
            PnPContextOptions contextOptions = new PnPContextOptions()
            {
                AdditionalWebPropertiesOnCreate =
                    new Expression<Func<IWeb, object>>[] { w => w.WebTemplateConfiguration },
                Properties = new Dictionary<string, object>() { { contextPropertyKey, scanId } }
            };

            using (PnPContext context = await contextFactory.CreateAsync(
                       new Uri(siteCollectionUrl),
                       new ExternalAuthenticationProvider((resourceUri, scopes) =>
                       {
                           return authenticationManager.GetAccessTokenAsync(scopes).GetAwaiter().GetResult();
                       }),
                       cancellationToken,
                       contextOptions))
            {
                if (options is ClassicOptions { Pages: true } classic)
                {
                    // Enumerate first: excluding a parent Web must not exclude a differently templated child.
                    List<EnumeratedWeb> allWebs = await LoadAllWebsInSiteCollectionAsync(
                        context,
                        skipAppWebs: false,
                        normalizeSiteRelativeWebUrls: true);
                    SiteTemplateExclusionPolicy
                        policy = SiteTemplateExclusionPolicy.Parse(classic.ExcludeSiteTemplates);
                    List<ClassicPageDiscovery> decisions = templateEvidence;
                    foreach (EnumeratedWeb web in allWebs)
                    {
                        bool known = policy.TryEvaluate(web.WebTemplate, out bool excluded);
                        string absolute = context.Uri.AbsoluteUri.TrimEnd('/') +
                                          (web.WebUrl == "/" ? "" : "/" + web.WebUrl.TrimStart('/'));
                        decisions.Add(
                            new ClassicPageDiscovery
                            {
                                ScanId = scanId,
                                SiteUrl = siteCollectionUrl,
                                WebUrl = web.WebUrl,
                                Url = absolute,
                                RecordKey = "aspx:template-policy:" + Convert.ToHexString(
                                        System.Security.Cryptography.SHA256.HashData(
                                            System.Text.Encoding.UTF8.GetBytes(absolute.ToLowerInvariant())))
                                    .ToLowerInvariant(),
                                RowType = "Scope",
                                ScopeType = "WebTemplatePolicy",
                                ObservationMethod = TemplatePolicyObservationVersion,
                                DiscoveryStatus = !known
                                    ? "Unknown"
                                    : excluded
                                        ? "PolicyExcluded"
                                        : "Complete",
                                EvidenceJson = JsonSerializer.Serialize(
                                    new
                                    {
                                        policyVersion = TemplatePolicyObservationVersion,
                                        policy = policy.CanonicalValue,
                                        template = web.WebTemplate,
                                        templateObserved = known,
                                        excluded
                                    }),
                                ObservedAtUtc = DateTime.UtcNow,
                            });
                        if (!excluded) webUrlsToScan.Add(web);
                    }
                    // The caller persists these raw decisions with the enumeration result; enumeration itself is read-only.
                }
                else if (!context.Web.WebTemplateConfiguration.StartsWith("SPSPERS#"))
                {
                    webUrlsToScan.AddRange(await LoadAllWebsInSiteCollectionAsync(
                        context,
                        normalizeSiteRelativeWebUrls: options is ClassicOptions));
                }
                else
                {
                    Log.Information(
                        "Skipped site {SiteCollectionUrl} for assessment {ScanId} as it's a personal site",
                        siteCollectionUrl,
                        scanId);
                }
            }

            Log.Information(
                "Enumerated {Count} webs for assessment {ScanId} with site collection {SiteCollectionUrl}",
                webUrlsToScan.Count,
                scanId,
                siteCollectionUrl);
#if DEBUG
            // Insert dummy webs
            if (options is TestOptions testOptions && webUrlsToScan.Count == 0)
            {
                // Add root web
                webUrlsToScan.Add(new EnumeratedWeb { WebUrl = "/", WebTemplate = "STS#0"});

                int numberOfWebs = new Random().Next(10);
                Log.Information("Number of webs to assess: {WebsToScan}", numberOfWebs + 1);

                for (int i = 0; i < numberOfWebs; i++)
                {
                    webUrlsToScan.Add(new EnumeratedWeb { WebUrl = $"/subsite{i}", WebTemplate = "STS#0" });
                }
            }
#endif

            return new(webUrlsToScan, ScopeEvidence: templateEvidence);
        }

        /// <summary>
        /// Load csv file and return data
        /// </summary>
        /// <param name="path">Path to CSV file</param>
        /// <param name="separator">Separator used in the CSV file</param>
        /// <returns>List of site collections</returns>
        private static IEnumerable<string[]> LoadSitesFromCsv(string path, params char[] separator)
        {
            return from line in File.ReadLines(path)
                let parts = from p in line.Split(separator, StringSplitOptions.RemoveEmptyEntries) select p
                select parts.ToArray();
        }

        private static string[] LoadSitesFromList(string list, params char[] separator)
        {
            return list.Split(separator, StringSplitOptions.RemoveEmptyEntries);
        }


        /// <summary>Returns the root web and enumerated descendants as site-relative locators, preserving the caller-selected app-web enumeration policy.</summary>
        private async Task<List<EnumeratedWeb>> LoadAllWebsInSiteCollectionAsync(
            PnPContext context,
            bool skipAppWebs = true,
            bool normalizeSiteRelativeWebUrls = false)
        {
            List<EnumeratedWeb> webs = new();

            // Add the root web
            webs.Add(new EnumeratedWeb { WebUrl = "/", WebTemplate = $"{context.Web.WebTemplateConfiguration}" });

            // Get the sub webs from the root web of the site collection
            var enumeratedWebs = await context.GetSiteCollectionManager()
                .GetSiteCollectionWebsWithDetailsAsync(skipAppWebs: skipAppWebs);

            foreach (var enumeratedWeb in enumeratedWebs)
            {
                string webUrl = DeriveSiteRelativeWebUrlForOptions(
                    context.Uri.PathAndQuery,
                    enumeratedWeb.ServerRelativeUrl,
                    normalizeSiteRelativeWebUrls);

                webs.Add(
                    new EnumeratedWeb { WebUrl = webUrl, WebTemplate = $"{enumeratedWeb.WebTemplateConfiguration}" });
            }

            return webs;
        }

        internal static string DeriveSiteRelativeWebUrlForOptions(
            string sitePathAndQuery,
            string serverRelativeUrl,
            bool isClassic)
        {
            if (isClassic)
                return DeriveSiteRelativeWebUrl(sitePathAndQuery, serverRelativeUrl);

            // Preserve historical non-Classic WebUrl persistence keys unchanged so existing non-Classic
            // assessments cannot split Web primary keys across restarts.
            if (sitePathAndQuery != "/")
                return serverRelativeUrl.Replace(" ", "%20").Replace(sitePathAndQuery, "");

            return serverRelativeUrl;
        }

        internal static string DeriveSiteRelativeWebUrl(string sitePathAndQuery, string serverRelativeUrl)
        {
            if (string.IsNullOrEmpty(serverRelativeUrl))
                return "/";

            string decodedWeb = Uri.UnescapeDataString(serverRelativeUrl).TrimEnd('/');
            if (string.IsNullOrEmpty(decodedWeb))
                return "/";

            string siteRawPath = (sitePathAndQuery ?? "/").Split('?')[0].TrimEnd('/');
            if (string.IsNullOrEmpty(siteRawPath))
                return EncodeRelativeWebPath(decodedWeb);

            string decodedSite = Uri.UnescapeDataString(siteRawPath).TrimEnd('/');
            if (string.Equals(decodedWeb, decodedSite, StringComparison.OrdinalIgnoreCase))
                return "/";

            string decodedPrefix = decodedSite + "/";
            if (decodedWeb.StartsWith(decodedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string remainder = decodedWeb[decodedSite.Length..];
                return EncodeRelativeWebPath(remainder);
            }

            return EncodeRelativeWebPath(decodedWeb);
        }

        private static string EncodeRelativeWebPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path == "/")
                return "/";
            string[] segments = path.Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                if (segments[i].Length > 0)
                    segments[i] = Uri.EscapeDataString(segments[i]);
            }

            string joined = string.Join('/', segments);
            return joined.StartsWith('/') ? joined : "/" + joined;
        }
    }
}