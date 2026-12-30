using Grpc.Core;
using PnP.Scanning.Core;
using PnP.Scanning.Core.Services;
using PnP.Scanning.Process.Services;
using Spectre.Console;
using System.CommandLine;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PnP.Scanning.Process.Commands
{
    /// <summary>
    /// Binds existing report options and returns explicit failure without launching invalid output.
    /// </summary>
    internal sealed class ReportCommandHandler
    {
        private readonly ScannerManager processManager;

        private Command cmd;

        private Option<Guid> scanIdOption;
        private Option<ReportMode> modeOption;
        private Option<Delimiter> delimiterOption;
        private Option<string> exportPathOption;
        private Option<bool> openGeneratedReportOption;

        internal ReportCommandHandler(ScannerManager processManagerInstance)
        {
            processManager = processManagerInstance;

            cmd = new Command("report", "Generates the Microsoft 365 Assessment reports");

            scanIdOption = new(
                name: $"--{Constants.PauseScanId}",
                description: "Id of the Microsoft 365 Assessment to generate the report for") { IsRequired = false, };
            cmd.AddOption(scanIdOption);

            modeOption = new(
                name: $"--{Constants.ReportMode}",
                getDefaultValue: () => ReportMode.PowerBI,
                description: "Select the report option") { IsRequired = true, };
            cmd.AddOption(modeOption);

            delimiterOption = new(
                name: $"--{Constants.ReportDelimiter}",
                getDefaultValue: () => Delimiter.Comma,
                description: "The delimiter to use for the CSV files") { IsRequired = false, };
            cmd.AddOption(delimiterOption);

            exportPathOption = new(
                name: $"--{Constants.ReportPath}",
                getDefaultValue: () => "",
                description: "The path to create the report in") { IsRequired = false, };
            cmd.AddOption(exportPathOption);

            openGeneratedReportOption = new(
                name: $"--{Constants.ReportOpen}",
                getDefaultValue: () => true,
                description: "Open the generated report") { IsRequired = false, };
            cmd.AddOption(openGeneratedReportOption);
        }

        /// <summary>
        /// Binds existing report options and propagates report failure to the CLI exit code.
        /// </summary>
        public Command Create()
        {
            // Custom validation of provided command input, use to validate option combinations
            //cmd.AddValidator(commandResult =>
            //{                               
            //});

            cmd.SetHandler(async context =>
            {
                System.CommandLine.Parsing.ParseResult result = context.ParseResult;
                bool scanIdSpecified = result.FindResultFor(scanIdOption) is { IsImplicit: false };
                context.ExitCode = await HandleStartAsync(
                    result.GetValueForOption(scanIdOption),
                    scanIdSpecified,
                    result.GetValueForOption(modeOption),
                    result.GetValueForOption(delimiterOption),
                    result.GetValueForOption(exportPathOption),
                    result.GetValueForOption(openGeneratedReportOption));
            });

            return cmd;
        }

        /// <summary>
        /// Exports through the existing report RPC and opens output only after successful completion.
        /// </summary>
        private async Task<int> HandleStartAsync(
            Guid scanId,
            bool scanIdSpecified,
            ReportMode mode,
            Delimiter delimiter,
            string path,
            bool open)
        {
            int exitCode = 0;
            await AnsiConsole.Status()
                .Spinner(Spinner.Known.BouncingBar)
                .StartAsync(
                    "Creating reports...",
                    async ctx =>
                    {
                        // Setup client to talk to scanner
                        PnPScanner.PnPScannerClient client = await processManager.GetScannerClientAsync();

                        string delimChar = ",";
                        if (delimiter == Delimiter.Semicolon)
                        {
                            delimChar = ";";
                        }

                        string resolvedPath = string.IsNullOrWhiteSpace(path) ? "" : Path.GetFullPath(path);
                        // Send empty string only when --id was omitted; preserve explicit 00000000-... so the
                        // server rejects an explicitly supplied empty GUID instead of compounding every run.
                        string requestId = scanIdSpecified ? scanId.ToString() : "";

                        // Start the report work
                        AsyncServerStreamingCall<ReportStatus> call = client.Report(
                            new Core.Services.ReportRequest
                            {
                                Id = requestId, Mode = mode.ToString(), Delimiter = delimChar, Path = resolvedPath
                            });

                        string finalReportPath = "";

                        await foreach (ReportStatus message in call.ResponseStream.ReadAllAsync())
                        {
                            string safeStatus = Markup.Escape(message.Status ?? "");
                            if (message.Type == Constants.MessageError)
                            {
                                exitCode = 1;
                                AnsiConsole.MarkupLine($"[red]{safeStatus}[/]");
                            }
                            else if (message.Type == Constants.MessageWarning)
                            {
                                AnsiConsole.MarkupLine($"[orange3]{safeStatus}[/]");
                            }
                            else
                            {
                                AnsiConsole.MarkupLine($"[gray]{safeStatus}[/]");
                            }

                            // Add delay for normal progress steps only (never stall on warnings/errors)
                            if (message.Type != Constants.MessageWarning && message.Type != Constants.MessageError)
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(500));
                            }

                            if (!string.IsNullOrEmpty(message.ReportPath))
                            {
                                finalReportPath = message.ReportPath;
                            }
                        }

                        AnsiConsole.WriteLine();

                        if (exitCode == 0 && !string.IsNullOrEmpty(finalReportPath))
                        {
                            string outputDirectory = Directory.Exists(finalReportPath)
                                ? finalReportPath
                                : Path.GetDirectoryName(finalReportPath) ?? finalReportPath;

                            if (open && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                            {
                                if ((mode == ReportMode.PowerBI || mode == ReportMode.PageAnalysis) &&
                                    finalReportPath.EndsWith(".pbit", StringComparison.OrdinalIgnoreCase))
                                {
                                    // Open the PowerBI Desktop client
                                    System.Diagnostics.Process powerBiDesktop =
                                        PowerBiManager.LaunchPowerBiAsync(finalReportPath);
                                }
                                else
                                {
                                    // Open Windows explorer
                                    try
                                    {
                                        _ = System.Diagnostics.Process.Start(
                                            "explorer.exe",
                                            string.Format("\"{0}\"", outputDirectory));
                                    }
                                    catch (Win32Exception win32Exception)
                                    {
                                        AnsiConsole.WriteException(win32Exception);
                                    }
                                }
                            }
                            else
                            {
                                AnsiConsole.MarkupLine(
                                    $"[green]Report output is available in folder {Markup.Escape(outputDirectory)}[/]");
                            }
                        }
                    });
            return exitCode;
        }
    }
}