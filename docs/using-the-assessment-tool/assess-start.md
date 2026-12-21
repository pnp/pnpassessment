# Start an assessment

If you want to use the Microsoft 365 Assessment tool for a particular adoption or deprecation assessment you need to use [the Microsoft 365 Assessment tool CLI](assess.md) to start the assessment. When starting an assessment you can provide input that defines how authentication will happen, input specific for the assessment you're running and generic configuration input.

## Sample assessment start commands

Before diving into all the possible command line arguments let's first show some typical use cases:

Task | CLI
-----|------
Start a new Add-Ins and ACS assessment (application permissions) for a complete tenant | microsoft365-assessment.exe start --mode AddInsACS --authmode application <br> --tenant bertonline.sharepoint.com --applicationid c545f9ce-1c11-440b-812b-0b35217d9e83 <br> --certpath "My&#124;CurrentUser&#124;b133d1cb4d19ce539986c7ac67de005481084c84"
Start a new Alerts assessment (delegated permissions) for a set of site collections | microsoft365-assessment.exe start --mode Alerts --authmode interactive <br> --tenant bertonline.sharepoint.com --applicationid c545f9ce-1c11-440b-812b-0b35217d9e83 <br> --siteslist "https://bertonline.sharepoint.com/sites/ussales,https://bertonline.sharepoint.com/sites/europesales"
Start a new Classic page assessment (application permissions) for a complete tenant | microsoft365-assessment.exe start --mode Classic --authmode application <br> --tenant bertonline.sharepoint.com --applicationid c545f9ce-1c11-440b-812b-0b35217d9e83 <br> --certpath "My&#124;CurrentUser&#124;b133d1cb4d19ce539986c7ac67de005481084c84"

## Command line arguments

The easiest way to see all possible command line arguments for a command (e.g. for `start`) is using the `--help` parameter.

![start argument overview](../images/startargumentshelp.png)

In the next chapters the arguments are described in more details, grouped by category

## Assessment mode

The main argument to use is the `--mode` argument that enables you to pick the assessment to run. This argument is required and when not specified it defaults to `Classic`. Overtime more assessment modules will be added. Currently supported assessments are:

[!INCLUDE [Assessment overview](./../fragments/supportedassessments.md)]

## Assessment scope

When running an assessment you do have the option to scope the assessment to either the complete tenant or a set of site collections. When running an assessment for all site collections in your tenant then you have to specify the required `--tenant` argument. Some samples are: `--tenant bertonline.sharepoint.com` or `--tenant sites.contoso.com` in case you're using vanity URLs. If you want to limit the assessment to one or more site collections then you additionally can add either the `--siteslist` argument or the `--sitesfile` argument.

> [!Important]
> When you're using a vanity URL tenant you also need to either use the `--sitesfile` or `--siteslist` arguments when [starting a new assessment](assess-start.md). Enumerating all site collections in a vanity URL tenant will be added in a future release.

### Scoping via `--siteslist`

When using the `--siteslist` argument you can on the command line provided a comma delimited list of site collections that will have to be assessed. A sample: `--siteslist "https://bertonline.sharepoint.com/sites/ussales,https://bertonline.sharepoint.com/sites/europesales,https://bertonline.sharepoint.com/sites/apacsales"`.

> [!Note]
> You cannot combine both `--siteslist` and `--sitesfile`.

### Scoping via `--sitesfile`

While above `--siteslist` option is convenient it becomes hard to use when you want to scope to tens or hundreds of site collections. For that purpose the `--sitesfile` argument is a better solution. You simply point the Microsoft 365 Assessment tool to a text file containing the site collection URLs to assess. A sample: `--sitesfile "C:\Microsoft365AssessmentTool\sites.txt"`. The text file itself is just a list of site URLs:

```text
https://bertonline.sharepoint.com/sites/ussales
https://bertonline.sharepoint.com/sites/europesales
https://bertonline.sharepoint.com/sites/apacsales
```

> [!Note]
> You cannot combine both `--siteslist` and `--sitesfile`.

When you don't have a sites file available it's quite easy to generate one following these steps:

- Go to your SharePoint admin center and under **Sites** select **Active sites**
- Select the view that the most closely matches the list of sites you want to assess and click on **Export**. This will generate a sites CSV file
- Open the CSV file in Excel, select the URL column (column B) and press CTRL-C to copy that column
- Open a text editor (e.g. Notepad) and paste the copied column
- Final step will be to remove the first line as that's the column title (URL) and save the file

### Assessing selected site collections again

A Classic assessment can end with parts it could not read: the `report` command warns about locations whose files could not be listed completely, and the Issues column of `list` counts reads incomplete and items not assessed. Instead of assessing the whole tenant again, start a new assessment of only the site collections concerned with `--sitesfile` (or `--siteslist` for a few), and keep the other arguments of the first assessment: the mode, the `--classicinclude` components and the authentication.

[discovery.csv](../classic/csv-discovery.md) and [aspx.csv](../classic/csv-aspx.md) of the first assessment name those site collections:

- In `discovery.csv`: the `SiteUrl` of `Scope` or `Gap` rows whose `DiscoveryStatus` is `Denied`, `Failed`, `Partial`, `Cancelled` or `Unknown` (excluding metadata-only `FolderIdentityMetadataLookup` / `folder_identity_unavailable` rows), and of `Page` rows whose `AssessmentStatus` is `Failed`.
- In `aspx.csv`: the `SiteUrl` of `.aspx` rows whose `SourceReadState` is a read failure (`Failed` or `Denied` — not `Available` or intentional `NotRequested`) or whose `RoleReadState` is `Failed` or `Partial` (not `Complete`, and not intentional `NotAttempted` from `--homepageonly` assessments). Persistent conditions such as an unmapped custom page class (`UnmappedHandler`) or an acquired-but-unparseable file (`SourceReadState = Available` with `HandlerResolution = Unresolved`) read the same way on a new run and do not need to be added for retry.

Write each such URL once, one per line, in the sites file. A sample:

Task | CLI
-----|------
Assess again the site collections a Classic page assessment could not read completely | microsoft365-assessment.exe start --mode Classic --classicinclude Pages --authmode application <br> --tenant contoso.sharepoint.com --applicationid <application id> <br> --certpath "My&#124;CurrentUser&#124;<certificate thumbprint>" <br> --sitesfile "C:\Microsoft365AssessmentTool\sitesagain.txt"

The new assessment has its own id and its own report; the first assessment and its report are unchanged. A location that throttling or a timeout cut short, and a page whose source could not be read, are read again. A page whose page class the assessment does not know is read the same way and stays unclassified.

## Authentication configuration

The main authentication argument to use the `--authmode` argument that allows you to choose how the Microsoft 365 Assessment tool will authenticate to your tenant. Possible values are:

Authentication mode | Description
--------------------|------------
`Application` | Use this mode if you want to use application permissions. This assumes you've [configured an Entra application](setupauth.md) to support application permissions. You'll need to specify the certificate to use for authentication via either the `--certpath` argument or use the `--certfile` and `--certpassword` arguments.
`Interactive` | Use this mode if you want to use delegated permissions and you're using a Windows or macOS computer. This assumes you've [configured an Entra application](setupauth.md) to support delegated permissions. When you use this mode a browser window will be opened asking you to authenticate.
`Device` | Use this mode if you want to use delegated permissions and you're using a Linux computer. This assumes you've [configured an Entra application](setupauth.md) to support delegated permissions. When using this mode you'll see a code on the command line which you'll need to use at https://aka.ms/devicelogin to complete the authentication flow.

### Defining the Entra application to use via `--applicationid`

As mentioned in the [configure authentication](setupauth.md) page it's required to create an Entra application. To tell the Microsoft 365 Assessment tool which Entra application it should use you need to specify the Entra application id via the `--applicationid` argument. A sample: `--applicationid c545f9ce-1c11-440b-812b-0b35217d9e83`.

### Specifying the certificate to use when using application permissions

When you've chosen to use application permissions you need to tell the Microsoft 365 Assessment tool the certificate it needs to use for authentication. Two modes are supported: you either point to a certificate already stored in a certificate store on your computer (`--certpath`) or you point to a PFX file containing the certificate (`--certfile`). When using a PFX file you also need to specify the password to open the file via `--certpassword`.

When using `--certpath` some additional information is needed to understand how the `--certpath` argument (e.g. `My|CurrentUser|b133d1cb4d19ce539986c7ac67de005481084c84`) needs to be defined. You typically use the `My` or `Root` store names followed by either `CurrentUser` or `LocalMachine` to identify the location of the certificate store on your computer. The last part is the thumbprint of the certificate you want to use.

> [!Note]
> If you're using the `LocalMachine` store location then be aware that you'll need to ensure the user running the Microsoft 365 Assessment tool has permissions to read the certificate private key in the `LocalMachine` store. You can do this by granting the account you're using to run the Microsoft 365 Assessment tool permissions to read the private key by opening up the local machine certificate console (`certlm.msc`), navigating to the certificate you're using, right click on the certificate, choose `All Tasks -> Manage private keys...` and add your user account with read permissions.

### Clearing the authentication cache

When using delegated permissions in combination with either `--authmode` equal to `Interactive` or `Device` then you're seeing a one time prompt for credentials when you use this option for the first time. As part of this operation the authentication library (MSAL) state is cached on disk using machine/user specific encryption. With this cache the Microsoft 365 Assessment tool can automatically request new access tokens whenever that's needed. If you're however switching between tenants or you want to remove this stored cache you can do so via the `cache` action. Sample: `microsoft365-assessment.exe cache --clearauthentication`.

> [!Note]
> An alternative way of clearing this cache is by deleting the `msalcache.bin` file inside the folder hosting `microsoft365-assessment.exe`.

## Other configuration options

Depending on the chosen assessment mode (`--mode` argument) you can optionally define extra arguments.

### Parallel operations

By default the Microsoft 365 Assessment tool will use multiple parallel operations to read data from your tenant. By default one operation per logical processor is used with a maximum of 10, but you can change this number via the `--threads` argument.

> [!Important]
> Running too many parallel operations will make it more likely the assessment will be throttled. Using between 4 and 8 threads is a good starting point.

## Running multiple parallel assessments

The Microsoft 365 Assessment tool supports running up to 3 parallel assessments, but do note that just like with bumping up the amount of parallel operations this will increase the likelihood of getting throttled.

## Assessing a Multi-Geo tenant

When you want to assess all sites in a Multi-Geo tenant you do have to run an assessment per geo location. For the main geo location you follow the standard flow like described above, for the other geo locations you need to specify the site collections to start via using either the `--sitesfile` or `--siteslist` arguments. Below table shows an example for a Classic page assessment:

Url | Geo location | Main | Assessment start arguments
----|-------------|------|---------------------------
contoso.sharepoint.com | EUR | Yes | start --mode classic --authmode application --tenant contoso.sharepoint.com --applicationid 26ff597b-03bf-401a-9f4f-bb3ee8b82478 --certpath "My&#124;CurrentUser&#124;A1FCF8AFC6E7421CCB2FA2877743E74C6CE80ABD"
contosonam.sharepoint.com | NAM | No |  start --mode classic --authmode application --tenant contoso.sharepoint.com --applicationid 26ff597b-03bf-401a-9f4f-bb3ee8b82478 --certpath "My&#124;CurrentUser&#124;A1FCF8AFC6E7421CCB2FA2877743E74C6CE80ABD" **--sitesfile "c:\assessment\namsites.txt"**
contosoapc.sharepoint.com | APC | No |  start --mode classic --authmode application --tenant contoso.sharepoint.com --applicationid 26ff597b-03bf-401a-9f4f-bb3ee8b82478 --certpath "My&#124;CurrentUser&#124;A1FCF8AFC6E7421CCB2FA2877743E74C6CE80ABD" **--sitesfile "c:\assessment\apcsites.txt"**

> [!Note]
> The `--tenant` parameter is the same for each assessment, no matter which geo location is being assessed.
