namespace PnP.Scanning.Core.Scanners
{
    internal class ClassicOptions : OptionsBase
    {
        internal bool InfoPath { get; set; }

        internal bool Workflow { get; set; }

        internal bool AzureACS { get; set; }

        internal bool SharePointAddIns { get; set; }

        internal bool Pages { get; set; }

        internal bool Lists { get; set; }

        internal bool Extensibility { get; set; }

        // Page-scan flags (see classic-page-scan merge plan §7). Additive; consumed by the
        // page scan path (T5/T10/T13). Defaults below are the no-flag behavior.

        /// <summary>Persist classic web part properties (JSON) when assessing pages.</summary>
        internal bool ExportWebPartProperties { get; set; }

        /// <summary>Skip audit log usage collection (ClassicPageViewed/ClassicPageCreated/ClassicPageEdited). When set, classicpageauditusage.csv is not generated.</summary>
        internal bool SkipUsageInformation { get; set; }

        /// <summary>Skip user information lookups (e.g. page ModifiedBy).</summary>
        internal bool SkipUserInformation { get; set; }

        /// <summary>Only assess the home page of each web.</summary>
        internal bool HomePageOnly { get; set; }

        /// <summary>Frozen Web-template patterns. An explicit list replaces the defaults; sole none clears them.</summary>
        internal string ExcludeSiteTemplates { get; set; } = Discovery.Aspx.SiteTemplateExclusionPolicy.DefaultPatterns;

        /// <summary>Number of days back to query the audit log via Graph (1-180, default 14). Max 180 days (Audit Standard) / 1 year (Audit Premium).</summary>
        internal int AuditLogWindowDays { get; set; } = 14;

        /// <summary>
        /// Whether the assessment asks the audit log for page usage: only when it assesses pages and usage information
        /// is not skipped. Usage is counted per page, so an assessment without pages has nothing to count it for.
        /// </summary>
        internal bool CollectsUsageInformation => Pages && !SkipUsageInformation;
    }
}
