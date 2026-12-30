namespace PnP.Scanning.Core.Services
{
    internal enum ClassicComponent
    {
        InfoPath,
        Workflow,
        AzureACS,
        SharePointAddIns,
        Pages,
        Lists,
        Extensibility,

        /// <summary>
        /// Page analysis: reads the classic pages a customer lists and what they are built from, for the Page
        /// dependencies tab. It runs alone, with a page list file, and is not part of a default Classic assessment.
        /// </summary>
        PageAnalysis,
        
    }
}
