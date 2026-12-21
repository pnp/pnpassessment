using Grpc.Core;
using Microsoft.AspNetCore.DataProtection;
using PnP.Core.Services;
using PnP.Scanning.Core;
using PnP.Scanning.Core.Authentication;
using PnP.Scanning.Core.Discovery.Aspx;
using PnP.Scanning.Core.PageDependencies.Collection;
using PnP.Scanning.Core.Scanners;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Process.Services;
using Spectre.Console;
using System.CommandLine;
using System.CommandLine.Help;

namespace PnP.Scanning.Process.Commands
{
    /// <summary>
    /// Binds existing assessment options, verifies authentication, and invokes native Start.
    /// </summary>
    internal class StartCommandHandler
    {
        private static class ClassicAcquisitionOptionText
        {
            internal const string TemplateExclusionsHelp =
                "Web-template patterns to exclude (comma-separated). Replaces defaults SPSPERS#*,APP#*; sole none clears them.";

            internal const string PagesComponentRequired = "ASPX scope options require the Pages component.";
        }

        private static class PageAnalysisOptionText
        {
            private const string PagesFile = "--" + PageAnalysisModule.PagesFileProperty;
            private const string PageAnalysis = "--" + Constants.StartClassicInclude + " " + PageAnalysisModule.Component;

            internal const string PagesFileHelp =
                "Preview. File with the classic pages to analyze for the Page dependencies (preview) tab: one page URL " +
                "per line, at most 100. Requires " + PageAnalysis + ".";

            internal const string ClassicIncludeHelp =
                "Included classic scan components. " + PageAnalysisModule.Component + " (preview) analyzes the pages in " +
                PagesFile + " and runs alone.";

            internal const string PageAnalysisNeedsPagesFile = PageAnalysis + " requires " + PagesFile + ".";
            internal const string PagesFileNeedsPageAnalysis = PagesFile + " can only be used with " + PageAnalysis + ".";

            internal const string PageAnalysisAlone =
                PageAnalysisModule.Component + " cannot be combined with other classic components.";

            internal const string NoSites =
                PageAnalysisModule.Component + " analyzes the pages in " + PagesFile + "; --" + Constants.StartSitesList +
                " and --" + Constants.StartSitesFile + " cannot be used with it.";

            internal const string NoPageScanOption = "--{0} cannot be used with " + PageAnalysis + ".";

            internal const string ClassicModeOnly =
                PageAnalysisModule.Component + " can only be used with --" + Constants.StartMode + " classic.";
        }

        private readonly ScannerManager processManager;
        private readonly IDataProtectionProvider dataProtectionProvider;
        private readonly ConfigurationOptions configurationOptions;

        private readonly Func<StartOptions, Task> authenticate;
        private Command cmd;
        private Option<Mode> modeOption;
        private Option<string> tenantOption;
        private Option<List<string>> sitesListOption;
        private Option<FileInfo> sitesFileOption;
        private Option<AuthenticationMode> authenticationModeOption;
        private Option<Guid> applicationIdOption;
        private Option<string> tenantIdOption;
        private Option<string> certPathOption;
        private Option<FileInfo> certPfxFileInfoOption;
        private Option<string> certPfxFilePasswordOption;
        private Option<int> threadsOption;

        // PER SCAN COMPONENT: add scan component specific options here
        private Option<bool> syntexFullOption;
        private Option<bool> workflowAnalyzeOption;
        private Option<List<ClassicComponent>> classicIncludeOption;
        private Option<bool> classicExportWebPartPropertiesOption;
        private Option<bool> classicSkipUsageInformationOption;
        private Option<bool> classicSkipUserInformationOption;
        private Option<bool> classicHomePageOnlyOption;
        private Option<int> classicAuditLogWindowDaysOption;
        private Option<string> excludeSiteTemplatesOption;
        private Option<FileInfo> pagesFileOption;

#if DEBUG
        // Specific options for the test handler
        private Option<int> testNumberOfSitesOption;
#endif

        /// <summary>Builds start options and their validators, including explicit Classic template-exclusion inputs without starting workers or authentication.</summary>
        public StartCommandHandler(
            ScannerManager processManagerInstance,
            IDataProtectionProvider dataProtectionProviderInstance,
            ConfigurationOptions configurationOptionsInstance,
            Func<StartOptions, Task> authenticate = null)
        {
            this.authenticate = authenticate;
            processManager = processManagerInstance;
            dataProtectionProvider = dataProtectionProviderInstance;
            configurationOptions = configurationOptionsInstance;

            cmd = new Command("start", "Starts a new Microsoft 365 Assessment");

            // Configure the options for the start command

            #region Scan scope

            // Scanner mode
            modeOption = new(
                name: $"--{Constants.StartMode}",
                // Workflow was retired (see AssessmentAvailability) and can no longer be the default;
                // Classic is the current flagship assessment.
                getDefaultValue: () => Mode.Classic,
                description: "Assessment mode") { IsRequired = true, };
            cmd.AddOption(modeOption);

            tenantOption = new(
                name: $"--{Constants.StartTenant}",
                description: "Name of the tenant that will be assessed (e.g. contoso.sharepoint.com)")
            {
                IsRequired = true
            };
            cmd.AddOption(tenantOption);

            sitesListOption = new(
                name: $"--{Constants.StartSitesList}",
                parseArgument: (result) =>
                {
                    // https://github.com/dotnet/command-line-api/issues/1287
                    System.CommandLine.Parsing.OptionResult siteFile = result.FindResultFor(sitesFileOption);
                    if (siteFile != null)
                    {
                        result.ErrorMessage =
                            $"the --{Constants.StartSitesList} option is mutually exclusive with the --{Constants.StartSitesFile} option";
                        return null;
                    }

                    return result.Tokens.Select(t => t.Value).ToList();
                },
                description: "List with site collections to assess") { IsRequired = false };
            cmd.AddOption(sitesListOption);

            sitesFileOption = new(
                name: $"--{Constants.StartSitesFile}",
                parseArgument: (result) =>
                {
                    System.CommandLine.Parsing.OptionResult siteList = result.FindResultFor(sitesListOption);
                    if (siteList != null)
                    {
                        result.ErrorMessage =
                            $"the --{Constants.StartSitesFile} option is mutually exclusive with the --{Constants.StartSitesList} option";
                        return null;
                    }

                    return new FileInfo(result.Tokens[0].Value);
                },
                description: "File containing a list of site collections to assess") { IsRequired = false };

            sitesFileOption.ExistingOnly();

            cmd.AddOption(sitesFileOption);

            #endregion

            #region Scan authentication

            // Authentication mode
            authenticationModeOption = new(
                name: $"--{Constants.StartAuthMode}",
                getDefaultValue: () => AuthenticationMode.Interactive,
                description: "Authentication mode used for the Microsoft 365 Assessment") { IsRequired = true };

            cmd.AddOption(authenticationModeOption);

            // Application id
            applicationIdOption = new(
                name: $"--{Constants.StartApplicationId}",
                // Default application to use is the PnP Management shell application
                // We stopped using the PnP Management shell application as default as it's not available anymore
                //getDefaultValue: () => Guid.Parse("31359c7f-bd7e-475c-86db-fdb8c937548e"),
                description: "Entra application id to use for authenticating the Microsoft 365 Assessment")
            {
                IsRequired = true
            };
            cmd.AddOption(applicationIdOption);

            // Tenant id
            tenantIdOption = new(
                name: $"--{Constants.StartTenantId}",
                description:
                $"Azure tenant id to use for authenticating the Microsoft 365 Assessment. Will be automatically populated based upon the {Constants.StartTenant} value")
            {
                IsRequired = false
            };
            cmd.AddOption(tenantIdOption);

            // Certificate path
            certPathOption = new(
                name: $"--{Constants.StartCertPath}",
                parseArgument: (result) =>
                {
                    // https://github.com/dotnet/command-line-api/issues/1287
                    System.CommandLine.Parsing.OptionResult authenticationMode =
                        result.FindResultFor(authenticationModeOption);
                    if (authenticationMode != null && authenticationMode.GetValueOrDefault<AuthenticationMode>() !=
                        AuthenticationMode.Application)
                    {
                        result.ErrorMessage =
                            $"--{Constants.StartCertPath} can only be used with --{Constants.StartAuthMode} application";
                        return "";
                    }

                    return result.Tokens[0].Value;
                },
                description:
                "Path to stored certificate in the form of StoreName|StoreLocation|Thumbprint. E.g. My|LocalMachine|3FG496B468BE3828E2359A8A6F092FB701C8CDB1")
            {
                IsRequired = false,
            };

            certPathOption.AddValidator(val =>
            {
                // Custom validation of the provided option input
                string input = val.GetValueOrDefault<string>();
                if (input == null && input.Split("|", StringSplitOptions.RemoveEmptyEntries).Length != 3)
                {
                    val.ErrorMessage = $"Invalid --{Constants.StartCertPath} value";
                }
            });
            cmd.AddOption(certPathOption);

            // Certificate PFX file
            certPfxFileInfoOption = new(
                name: $"--{Constants.StartCertFile}",
                parseArgument: (result) =>
                {
                    System.CommandLine.Parsing.OptionResult authenticationMode =
                        result.FindResultFor(authenticationModeOption);
                    if (authenticationMode != null && authenticationMode.GetValueOrDefault<AuthenticationMode>() !=
                        AuthenticationMode.Application)
                    {
                        result.ErrorMessage =
                            $"--{Constants.StartCertPath} can only be used with --{Constants.StartAuthMode} application";
                        return null;
                    }

                    return new FileInfo(result.Tokens[0].Value);
                },
                description: "Path to certificate PFX file") { IsRequired = false, };

            certPfxFileInfoOption.ExistingOnly();
            cmd.AddOption(certPfxFileInfoOption);

            // Certificate PFX file password
            certPfxFilePasswordOption = new(
                name: $"--{Constants.StartCertPassword}",
                parseArgument: (result) =>
                {
                    System.CommandLine.Parsing.OptionResult authenticationMode =
                        result.FindResultFor(authenticationModeOption);
                    if (authenticationMode != null && authenticationMode.GetValueOrDefault<AuthenticationMode>() !=
                        AuthenticationMode.Application)
                    {
                        result.ErrorMessage =
                            $"--{Constants.StartCertPassword} can only be used with --{Constants.StartAuthMode} application";
                        return "";
                    }

                    return result.Tokens[0].Value;
                },
                description: "Password for the certificate PFX file") { IsRequired = false };
            cmd.AddOption(certPfxFilePasswordOption);

            // Application id
            threadsOption = new(
                name: $"--{Constants.StartThreads}",
                // Default application to use the logical processor threads, with a maximum of 10
                getDefaultValue: () => Math.Min(Environment.ProcessorCount, 10),
                description: "Number of parallel assessment threads to use") { IsRequired = true };
            cmd.AddOption(threadsOption);

            #endregion

            #region Scan component specific handlers

            // PER SCAN COMPONENT: implement scan component specific options
            syntexFullOption = new(
                name: $"--{Constants.StartSyntexFull}",
                getDefaultValue: () => false,
                description:
                "Perform a full Syntex assessment, requires Sites.FullControl.All when using application permissions")
            {
                IsRequired = false
            };
            //cmd.AddOption(syntexFullOption);

            workflowAnalyzeOption = new(
                name: $"--{Constants.StartWorkflowAnalyze}",
                getDefaultValue: () => true,
                description: "Perform workflow analysis") { IsRequired = false };
            cmd.AddOption(workflowAnalyzeOption);

            classicIncludeOption = new(
                name: $"--{Constants.StartClassicInclude}",
                //getDefaultValue: () => null,
                description: PageAnalysisOptionText.ClassicIncludeHelp)
            {
                IsRequired = false, AllowMultipleArgumentsPerToken = true, Arity = ArgumentArity.ZeroOrMore
            };
            cmd.AddOption(classicIncludeOption);

            // These page-scan flags only make sense for a Classic assessment, so they are rejected
            // for any other --mode (mirrors the --testnumberofsites mode guard). They are also only
            // consumed when --mode classic (see HandleStartAsync).
            classicExportWebPartPropertiesOption = CreateClassicFlagOption(
                Constants.StartClassicExportWebPartProperties,
                "Export classic web part properties (JSON) during classic page assessment");
            cmd.AddOption(classicExportWebPartPropertiesOption);

            classicSkipUsageInformationOption = CreateClassicFlagOption(
                Constants.StartClassicSkipUsageInformation,
                "Skip collecting classic page usage statistics. When set, classicpageauditusage.csv is not generated.");
            cmd.AddOption(classicSkipUsageInformationOption);

            classicSkipUserInformationOption = CreateClassicFlagOption(
                Constants.StartClassicSkipUserInformation,
                "Skip collecting classic page user information (e.g. ModifiedBy)");
            cmd.AddOption(classicSkipUserInformationOption);

            classicHomePageOnlyOption = CreateClassicFlagOption(
                Constants.StartClassicHomePageOnly,
                "Only assess the home page of each web during classic page assessment");
            cmd.AddOption(classicHomePageOnlyOption);

            classicAuditLogWindowDaysOption = CreateClassicIntOption(
                Constants.StartClassicAuditLogWindowDays,
                "Number of days back to query the audit log via Microsoft Graph (1-180, default 14). Requires AuditLogsQuery-SharePoint.Read.All app permission. Retention: 180 days (Audit Standard) / 1 year (Audit Premium/E5).",
                defaultValue: 14,
                min: 1,
                max: 180);
            cmd.AddOption(classicAuditLogWindowDaysOption);

            excludeSiteTemplatesOption = new Option<string>(
                $"--{Constants.StartExcludeSiteTemplates}",
                ClassicAcquisitionOptionText.TemplateExclusionsHelp);
            excludeSiteTemplatesOption.AddValidator(result =>
            {
                try
                {
                    SiteTemplateExclusionPolicy.Parse(result.GetValueOrDefault<string>());
                }
                catch (ArgumentException ex)
                {
                    result.ErrorMessage = ex.Message;
                }
            });
            cmd.AddOption(excludeSiteTemplatesOption);

            pagesFileOption = new(
                name: $"--{PageAnalysisModule.PagesFileProperty}",
                description: PageAnalysisOptionText.PagesFileHelp) { IsRequired = false };
            pagesFileOption.ExistingOnly();
            cmd.AddOption(pagesFileOption);
#if DEBUG
            testNumberOfSitesOption = new(
                name: $"--{Constants.StartTestNumberOfSites}",
                parseArgument: (result) =>
                {
                    System.CommandLine.Parsing.OptionResult mode = result.FindResultFor(modeOption);
                    if (mode != null && mode.GetValueOrDefault<Mode>() != Mode.Test)
                    {
                        result.ErrorMessage =
 $"--{Constants.StartTestNumberOfSites} can only be used with --{Constants.StartMode} test";
                        return 10;
                    }

                    int numberOfSites = int.Parse(result.Tokens[0].Value);

                    // Set default value if needed
                    if (numberOfSites <= 0)
                    {
                        numberOfSites = 10;
                    }

                    return numberOfSites;
                },
                description: "Number of site collections to emulate for dummy assessment")
            {
                IsRequired = false
            };
            testNumberOfSitesOption.SetDefaultValue(10);
            cmd.AddOption(testNumberOfSitesOption);
#endif

            #endregion
        }

        /// <summary>
        /// Creates a boolean page-scan option that is only valid for a Classic assessment. When the
        /// flag is supplied together with any other --mode the parse fails with a clear error,
        /// mirroring the --testnumberofsites mode guard. Supports both switch usage (--flag) and an
        /// explicit --flag true/false value.
        /// </summary>
        private Option<bool> CreateClassicFlagOption(string name, string description)
        {
            var option = new Option<bool>(
                name: $"--{name}",
                parseArgument: (result) =>
                {
                    // NOTE: the "--flag only valid with --mode classic" check is done in a command-level
                    // validator (see Create()), NOT here. Reading another option's value from inside a
                    // parseArgument callback is unreliable — the target option may not be parsed yet, so
                    // GetValueOrDefault<Mode>() can return the enum default instead of the supplied value
                    // (System.CommandLine dotnet/command-line-api#1287), which mislabeled a valid
                    // "--mode Classic ... --skipusageinformation" invocation as an error.
                    if (result.Tokens.Count == 0)
                    {
                        // Switch style: "--flag" with no value means true.
                        return true;
                    }

                    if (!bool.TryParse(result.Tokens[0].Value, out var value))
                    {
                        result.ErrorMessage = $"--{name} requires a true or false value";
                        return false;
                    }

                    return value;
                },
                description: description) { IsRequired = false };
            option.SetDefaultValue(false);
            return option;
        }

        /// <summary>Creates a bounded integer Classic option with the established default fallback; cross-option mode validation remains at command level.</summary>
        private Option<int> CreateClassicIntOption(string name, string description, int defaultValue, int min, int max)
        {
            var option = new Option<int>(
                name: $"--{name}",
                parseArgument: (result) =>
                {
                    // The "--flag only valid with --mode classic" check is done in a command-level
                    // validator (see Create()), not here — see the note in CreateClassicFlagOption.
                    if (result.Tokens.Count == 0)
                    {
                        return defaultValue;
                    }

                    if (!int.TryParse(result.Tokens[0].Value, out var value))
                    {
                        result.ErrorMessage = $"--{name} requires an integer value";
                        return defaultValue;
                    }

                    if (value < min || value > max)
                    {
                        result.ErrorMessage = $"--{name} must be between {min} and {max}";
                        return defaultValue;
                    }

                    return value;
                },
                description: description) { IsRequired = false };
            option.SetDefaultValue(defaultValue);
            return option;
        }

        /// <summary>
        /// Attaches cross-option Classic mode/component validation and the unlimited-option binder before returning the start command.
        /// </summary>
        /// <returns></returns>
        public Command Create()
        {
            // Cross-option validation runs here (after ALL options are parsed) rather than inside an
            // individual option's parseArgument, where the referenced option may not be parsed yet
            // (System.CommandLine dotnet/command-line-api#1287). This makes the --mode value reliable,
            // so "--mode Classic ... --skipusageinformation" is no longer mis-rejected regardless of
            // argument order.
            cmd.AddValidator(result =>
            {
                Option[] pageScanOptions = new Option[]
                {
                    classicExportWebPartPropertiesOption, classicSkipUsageInformationOption,
                    classicSkipUserInformationOption, classicHomePageOnlyOption, classicAuditLogWindowDaysOption,
                    excludeSiteTemplatesOption,
                };
                Option[] classicOnlyOptions = pageScanOptions.Append(pagesFileOption).ToArray();
                System.CommandLine.Parsing.OptionResult modeResult = result.FindResultFor(modeOption);
                if (modeResult?.Tokens.FirstOrDefault()?.Value is string modeText &&
                    !Enum.TryParse<Mode>(modeText, true, out _))
                    return;
                Mode mode = modeResult?.GetValueOrDefault<Mode>() ?? Mode.Classic;
                if (mode == Mode.Classic)
                {
                    List<ClassicComponent> selected = result.FindResultFor(classicIncludeOption)
                        ?.GetValueOrDefault<List<ClassicComponent>>();
                    if (PageAnalysisError(result, selected, pageScanOptions) is string pageAnalysisError)
                    {
                        result.ErrorMessage = pageAnalysisError;
                        return;
                    }

                    bool aspxScopeOptionSupplied =
                        result.FindResultFor(excludeSiteTemplatesOption) is { IsImplicit: false };
                    if (aspxScopeOptionSupplied && selected is { Count: > 0 } &&
                        !selected.Contains(ClassicComponent.Pages))
                        result.ErrorMessage = ClassicAcquisitionOptionText.PagesComponentRequired;
                    return;
                }

                // Page analysis is a classic component: outside Classic mode it would be left out without a word, and
                // the assessment would read the whole tenant in the other mode.
                if (result.FindResultFor(classicIncludeOption) is { IsImplicit: false } include &&
                    include.GetValueOrDefault<List<ClassicComponent>>()?.Contains(ClassicComponent.PageAnalysis) == true)
                {
                    result.ErrorMessage = PageAnalysisOptionText.ClassicModeOnly;
                    return;
                }

                foreach (Option opt in classicOnlyOptions)
                {
                    // Only complain about options the user actually supplied on the command line.
                    if (result.FindResultFor(opt) is { IsImplicit: false })
                    {
                        result.ErrorMessage = $"--{opt.Name} can only be used with --{Constants.StartMode} classic";
                        return;
                    }
                }
            });

            // Binder approach as that one can handle an unlimited number of command line arguments
            StartBinder startBinder = new StartBinder(
                modeOption,
                tenantOption,
                sitesListOption,
                sitesFileOption,
                authenticationModeOption,
                applicationIdOption,
                tenantIdOption,
                certPathOption,
                certPfxFileInfoOption,
                certPfxFilePasswordOption,
                threadsOption
                // PER SCAN COMPONENT: implement scan component specific options
                ,
                syntexFullOption,
                workflowAnalyzeOption,
                classicIncludeOption,
                classicExportWebPartPropertiesOption,
                classicSkipUsageInformationOption,
                classicSkipUserInformationOption,
                classicHomePageOnlyOption,
                classicAuditLogWindowDaysOption,
                excludeSiteTemplatesOption,
                pagesFileOption
#if DEBUG
                                              , testNumberOfSitesOption
#endif
            );
            cmd.SetHandler(async context =>
            {
                context.ExitCode = await HandleStartAsync(startBinder.Bind(context.BindingContext));
            });

            return cmd;
        }

        /// <summary>
        /// Checks page analysis on the command line: PageAnalysis and --pagesfile go together, PageAnalysis runs alone,
        /// without a sites list or sites file and without the page-scan options. Returns the error, or null.
        /// </summary>
        private string PageAnalysisError(
            System.CommandLine.Parsing.CommandResult result,
            List<ClassicComponent> selected,
            Option[] pageScanOptions)
        {
            bool pageAnalysis = selected?.Contains(ClassicComponent.PageAnalysis) == true;
            bool pagesFile = result.FindResultFor(pagesFileOption) is { IsImplicit: false };
            if (!pageAnalysis)
                return pagesFile ? PageAnalysisOptionText.PagesFileNeedsPageAnalysis : null;
            if (!pagesFile)
                return PageAnalysisOptionText.PageAnalysisNeedsPagesFile;
            if (selected.Any(component => component != ClassicComponent.PageAnalysis))
                return PageAnalysisOptionText.PageAnalysisAlone;
            if (result.FindResultFor(sitesListOption) != null || result.FindResultFor(sitesFileOption) != null)
                return PageAnalysisOptionText.NoSites;

            Option supplied = pageScanOptions.FirstOrDefault(option => result.FindResultFor(option) is { IsImplicit: false });
            return supplied == null ? null : string.Format(PageAnalysisOptionText.NoPageScanOption, supplied.Name);
        }

        /// <summary>Validates the supported Classic options, then sends the existing supported-component start request.</summary>
        private async Task<int> HandleStartAsync(StartOptions arguments)
        {
            // Reject retired assessment modes before doing any work. The Workflow 2013 engine code is
            // retained (so pre-existing Workflow scan databases can still be reported on) but the
            // assessment itself can no longer be started. Mirrors the classic-component filtering below.
            if (AssessmentAvailability.IsRetired(arguments.Mode))
            {
                AnsiConsole.MarkupLine($"[red]{AssessmentAvailability.WorkflowRetiredMessage}[/]");
                return 1;
            }

            // Auto populate the tenant id when not provided
            if (string.IsNullOrEmpty(arguments.TenantId) && !string.IsNullOrEmpty(arguments.Tenant))
            {
                Guid tenantId = await AuthenticationManager.GetAzureADTenantIdAsync(arguments.Tenant);
                if (tenantId != Guid.Empty)
                {
                    arguments.TenantId = tenantId.ToString();
                }
            }

            // Additional argument validation
            if (arguments.AuthMode == AuthenticationMode.Application && string.IsNullOrEmpty(arguments.CertPath) &&
                arguments.CertFile == null)
            {
                // we need certfile or certpath
                AnsiConsole.MarkupLine(
                    $"[red]When using --authMode Application you need to either use --CertPath or --CertFile to specify the certificate to use[/]");
                AnsiConsole.MarkupLine("");

                // Show cmd help
                HelpBuilder helpBld = new HelpBuilder(LocalizationResources.Instance, Console.WindowWidth);
                HelpContext hc = new HelpContext(helpBld, cmd, Console.Out);
                helpBld.Write(hc);

                return 1;
            }

            int exitCode = 0;
            await AnsiConsole.Status()
                .Spinner(Spinner.Known.BouncingBar)
                .StartAsync(
                    "Starting Microsoft 365 Assessment...",
                    async ctx =>
                    {
                        // Setup client to talk to scanner
                        PnPScanner.PnPScannerClient client = await processManager.GetScannerClientAsync();

                        // Handle authentication
                        Microsoft365Environment environment = Microsoft365Environment.Production;
                        try
                        {
                            AnsiConsole.MarkupLine("");
                            AnsiConsole.MarkupLine($"[gray]Initializing authentication[/]");

                            if (configurationOptions != null && !string.IsNullOrEmpty(configurationOptions.Environment))
                            {
                                if (Enum.TryParse(
                                        typeof(Microsoft365Environment),
                                        configurationOptions.Environment,
                                        out object parsedEnvironment))
                                {
                                    environment = (Microsoft365Environment)parsedEnvironment;
                                }
                            }

                            // Initialize authentication, this will result in a local auth cache when succesfull
                            if (authenticate != null)
                                await authenticate(arguments);
                            else
                            {
                                await new AuthenticationManager(dataProtectionProvider).VerifyAuthenticationAsync(
                                    arguments.Tenant,
                                    arguments.AuthMode.ToString(),
                                    environment,
                                    arguments.ApplicationId,
                                    arguments.TenantId,
                                    arguments.CertPath,
                                    arguments.CertFile,
                                    arguments.CertPassword,
                                    (deviceCodeResult) =>
                                    {
                                        AnsiConsole.MarkupLine(deviceCodeResult.Message);

                                        return Task.FromResult(0);
                                    });
                            }
                        }
                        catch (Exception ex)
                        {
                            AnsiConsole.WriteException(ex);
                            exitCode = 1;
                            return;
                        }

                        await Task.Delay(TimeSpan.FromMilliseconds(500));

                        // Kick off a scan
                        StartRequest start = new StartRequest
                        {
                            Mode = arguments.Mode.ToString(),
                            Tenant = arguments.Tenant != null ? arguments.Tenant.ToString() : "",
                            Environment = environment.ToString(),
                            SitesList = arguments.SitesList != null ? string.Join(",", arguments.SitesList) : "",
                            SitesFile = arguments.SitesFile != null ? arguments.SitesFile.FullName : "",
                            AuthMode = arguments.AuthMode.ToString(),
                            ApplicationId = arguments.ApplicationId.ToString(),
                            TenantId = arguments.TenantId != null ? arguments.TenantId : "",
                            CertPath = arguments.CertPath != null ? arguments.CertPath : "",
                            CertFile = arguments.CertFile != null ? arguments.CertFile.FullName : "",
                            CertPassword = arguments.CertPassword != null ? arguments.CertPassword : "",
                            Threads = arguments.Threads,
                            AdminCenterUrl =
                                (configurationOptions != null &&
                                 !string.IsNullOrEmpty(configurationOptions.AdminCenterUrl))
                                    ? configurationOptions.AdminCenterUrl
                                    : "",
                            MySiteHostUrl =
                                (configurationOptions != null &&
                                 !string.IsNullOrEmpty(configurationOptions.MySiteHostUrl))
                                    ? configurationOptions.MySiteHostUrl
                                    : "",
                        };

                        // PER SCAN COMPONENT: implement scan component specific options
                        //if (arguments.Mode == Mode.Syntex)
                        //{
                        //    start.Properties.Add(new PropertyRequest
                        //    {
                        //        Property = syntexFullOption.Name.TrimStart('-'),
                        //        Type = "bool",
                        //        Value = arguments.SyntexDeepScan.ToString(),
                        //    });
                        //}

                        if (arguments.Mode == Mode.Workflow)
                        {
                            start.Properties.Add(
                                new PropertyRequest
                                {
                                    Property = workflowAnalyzeOption.Name.TrimStart('-'),
                                    Type = "bool",
                                    Value = arguments.WorkflowAnalyze.ToString(),
                                });
                        }

                        if (arguments.Mode == Mode.Classic)
                        {
                            List<ClassicComponent> classicComponents;
                            if (arguments.ClassicInclude.Count > 0)
                            {
                                // Only add the requested classic scan components
                                classicComponents = new List<ClassicComponent>(arguments.ClassicInclude);
                            }
                            else
                            {
                                // Add all possible classic scan components, excluding any that have been retired
                                // (e.g. Workflow) so a default Classic run no longer pays for them.
                                classicComponents = Enum.GetValues(typeof(ClassicComponent))
                                    .Cast<ClassicComponent>()
                                    .Where(c => AssessmentAvailability.IsInDefaultSet(c))
                                    .ToList();
                            }

                            // The Workflow 2013 component has been retired. Drop it from the effective set,
                            // warning only when a user explicitly requested it via --classicinclude (the default
                            // "all components" set above already excluded it). Engine code is retained so existing
                            // Workflow scan databases can still be reported on.
                            if (classicComponents.Remove(ClassicComponent.Workflow) &&
                                arguments.ClassicInclude.Count > 0)
                            {
                                AnsiConsole.MarkupLine(
                                    $"[yellow]{AssessmentAvailability.WorkflowRetiredMessage} Skipping it.[/]");
                            }

                            // The Azure ACS and SharePoint Add-Ins components are not (yet) implemented as part of a
                            // Classic assessment; they are covered by the dedicated --mode AddInsACS assessment. Drop
                            // them so a Classic assessment never silently produces empty data for them, warning when a
                            // user explicitly requested them via --classicinclude.
                            foreach (ClassicComponent component in new[]
                                     {
                                         ClassicComponent.AzureACS, ClassicComponent.SharePointAddIns
                                     })
                            {
                                if (classicComponents.Remove(component) && arguments.ClassicInclude.Count > 0)
                                {
                                    AnsiConsole.MarkupLine(
                                        $"[yellow]The '{component}' component is not available in a Classic assessment; use --mode AddInsACS instead. Skipping it.[/]");
                                }
                            }

                            if (classicComponents.Count == 0)
                            {
                                AnsiConsole.MarkupLine(
                                    $"[red]No supported classic scan components were selected. Supported components: InfoPath, Pages, Lists, Extensibility.[/]");
                                AnsiConsole.MarkupLine("");
                                return;
                            }

                            if (classicComponents.Contains(ClassicComponent.PageAnalysis))
                            {
                                // Page analysis runs alone over its page list; the command line was checked for that.
                                PageAnalysisModule.AddProperties(start, arguments.PagesFile.FullName);
                            }
                            else
                            {
                                ClassicStartRequestBuilder.AddClassicProperties(
                                    start,
                                    classicComponents,
                                    arguments.ExportWebPartProperties,
                                    arguments.SkipUsageInformation,
                                    arguments.SkipUserInformation,
                                    arguments.HomePageOnly,
                                    arguments.AuditLogWindowDays,
                                    arguments.ExcludeSiteTemplates);
                            }
                        }

#if DEBUG
                if (arguments.Mode == Mode.Test)
                {
                    start.Properties.Add(new PropertyRequest
                    {
                        Property = testNumberOfSitesOption.Name.TrimStart('-'),
                        Type = "int",
                        Value = arguments.TestNumberOfSites.ToString(),
                    });
                }
#endif
                        bool encounteredError = false;
                        AsyncServerStreamingCall<StartStatus> call = client.Start(start);
                        await foreach (StartStatus message in call.ResponseStream.ReadAllAsync())
                        {
                            if (message.Type == Constants.MessageError)
                            {
                                exitCode = 1;
                                AnsiConsole.MarkupLine($"[red]{message.Status}[/]");
                                encounteredError = true;
                            }
                            else if (message.Type == Constants.MessageWarning)
                            {
                                AnsiConsole.MarkupLine($"[orange3]{message.Status}[/]");
                            }
                            else
                            {
                                AnsiConsole.MarkupLine($"[gray]{message.Status}[/]");
                            }

                            // Add delay for an improved "visual" experience
                            await Task.Delay(TimeSpan.FromMilliseconds(500));
                        }

                        if (!encounteredError)
                        {
                            AnsiConsole.MarkupLine("");
                            AnsiConsole.MarkupLine($"[gray]Microsoft 365 Assessment is running![/]");
                            AnsiConsole.MarkupLine(
                                $"[gray]Use the [green]status[/] command to get realtime feedback[/]");
                            AnsiConsole.MarkupLine(
                                $"[gray]Use the [green]list[/] command to an overview of all Microsoft 365 Assessments[/]");
                        }
                    });
            return exitCode;
        }
    }
}