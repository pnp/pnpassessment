# Page dependencies (preview)

Page dependencies shows what a list of classic pages is built from. You give the tool the pages you care about; it reads each page and everything the page is built from, and shows the result in the **Page dependencies (preview)** tab of the Classic report: what each page depends on, where each dependency lives, and how many of your listed pages use it.

> [!NOTE]
> Page dependencies is a **preview**, in the releases after version 1.17.1 of the Microsoft 365 Assessment tool. The preview writes its versions into [classicdependencyrun.csv](csv-classicdependencyrun.md): input version `page-dependencies-v1`, analysis version `page-dependencies-analysis-v1` and pattern version `1`, with the version of the tool that collected the pages.

The tab states facts: what is there, where it lives and which pages use it. It does not say whether a page or a dependency is fit for anything.

## What is read

For each listed page the tool reads, from the page and from what the page names:

- master pages and page layouts;
- web parts and web part zones;
- lists and libraries, their visible views and content types, and the columns a page or web part names;
- the web and site collection that hold the page, their settings and navigation menus;
- page handlers, assemblies and user controls the markup names;
- the HTML content of the page, and the files and links it and its web parts name;
- the features activated on the web and site collection;
- the user custom actions of the web, the site collection and the lists.

Each dependency is listed once, however many listed pages use it. Anything the tool could not read keeps its row, with a read state that says why (see [Read states](#read-states)).

The tool only reads; it writes nothing to SharePoint. Of a list it reads the structure (columns, views and content types), not the items, apart from the item of each listed page; it does not look up people. A link to another page is listed as a link; the tool does not follow it. A file over 4 MiB is listed without its text, and a page that reaches more than 2,000 dependencies, 5,000 references, or 512 KiB of reference text is listed as `TooLarge`.

As a guide, a run on a test site took about 2.3 seconds and about 250 KiB of assessment database for each listed page (shared webs, master pages, and list schemas are read and stored once per run).

## Requirements

Page dependencies uses the Entra application and permissions of the classic pages assessment: see [Requirements](requirements.md). Reading the web parts of a page needs `Sites.FullControl.All`, as it does for the classic pages assessment. It does not use the audit log.

## The page list

The page list is a text file with one absolute page URL per line:

```text
# Pages to analyze
https://contoso.sharepoint.com/sites/marketing/SitePages/Home.aspx
https://contoso.sharepoint.com/sites/marketing/Pages/News.aspx
https://contoso.sharepoint.com/sites/marketing/news/SitePages/Archive.aspx
```

- Blank lines and lines starting with `#` are left out.
- A page listed twice, also in another case, counts once.
- An empty list or a line that is not an absolute page URL ends the assessment with an error that names the problem, such as the numbers of the lines that are not page URLs. Large lists are chunked inside the snapshot and processed in site-collection waves with bounded memory and open web connections.
- The pages can be in several site collections and webs. The tool finds the web of each page from its URL.

The list is read once, when the assessment starts, and kept with the assessment.

## Run the analysis

Page analysis is the `PageAnalysis` component of a Classic assessment, with the page list in `--pagesfile`:

Task | CLI
-----|------
Analyze the pages in a page list (application permissions) | microsoft365-assessment.exe start --mode Classic --classicinclude PageAnalysis --pagesfile "c:\assessment\pages.txt" <br> --authmode application --tenant contoso.sharepoint.com --applicationid 26ff597b-03bf-401a-9f4f-bb3ee8b82478 <br> --certpath "My&#124;CurrentUser&#124;A1FCF8AFC6E7421CCB2FA2877743E74C6CE80ABD"
Follow the assessment | microsoft365-assessment.exe status
Export all compatible analyzed pages into the dedicated Power BI report | microsoft365-assessment.exe report --mode PageAnalysis --path "c:\assessment\page-report"
Export a single assessment into the dedicated Power BI report | microsoft365-assessment.exe report --mode PageAnalysis --id 22989c75-f08f-4af9-8857-6f19e333d6d3

`PageAnalysis` runs on its own:

- It is a component of a Classic assessment: it cannot be used with another `--mode`.
- It is not included when `--classicinclude` is omitted, and it cannot be combined with other classic components.
- `--siteslist` and `--sitesfile` cannot be used with it: the page list says what to read.
- The page-scan arguments of the classic pages assessment (`--homepageonly`, `--skipusageinformation`, `--auditlogwindowdays`, `--skipuserinformation`, `--exportwebpartproperties`, `--excludesitetemplates`) cannot be used with it.

The assessment first reads the listed pages and what they are built from, and keeps what it read. It then analyzes what it kept without reading SharePoint again, and the report shows that analysis.

The path of the page list file stays on your machine: it is kept with the assessment so that a paused assessment can restart, and it is neither written to the report's `properties.csv` nor sent with the tool's telemetry. Unless [telemetry is turned off](../using-the-assessment-tool/configuration.md#disabling-telemetry), the event the tool sends when the assessment finishes adds counts of the analysis: the numbers of listed pages, dependencies, page dependencies and references, by read state, page type, where they come from and group. Like every assessment event of the tool, it also carries the tool version, the assessment mode, the tenant id and the assessment id. It carries no URL, path, title, key or page text.

[!INCLUDE [Clarify the --id parameter](./../fragments/clarify-id-parameter.md)]

## The dedicated PageDependenciesReport Power BI report

Page analysis exports into its own lightweight, dedicated template (**`PageDependenciesReport.pbit`**) rather than embedding inside `ClassicAssessmentReport.pbit`. Running `microsoft365-assessment.exe report --mode PageAnalysis --path <folder>` compounds **every compatible finished PageAnalysis assessment** on disk into `<folder>` (latest compatible run wins per page when a page is re-analyzed; incompatible versions or unfinished runs are skipped with a warning). Re-running the export into the same `<folder>` updates the CSVs atomically so clicking **Refresh** in Power BI Desktop pulls newly analyzed pages right in.

Two visible tabs are included (plus a hidden Microsoft Learn hover tooltip page), each focused on one workflow:

### 1. Page dependencies (preview) — break down one page

Select **one listed page** at a time in the **Page URL** drop-down. The cards at the top summarize that page:

Card | What it shows
-----|--------------
Page type | The selected page's type (`WikiPage`, `WebPartPage`, `PublishingPage`, `ASPXPage`, and so on)
Page read status | Whether the selected page was read completely (`Complete`, `Denied`, `Missing`, `Failed`, `Size limit exceeded`)
Dependencies shown | The dependencies of the selected page matching the current filters
Shared (2+ pages) | The shown dependencies of the selected page that two or more of your listed pages use
Incomplete reads | The shown dependencies that could not be read completely (`Missing`, `Denied`, `Failed`, `Size limit exceeded`; excludes intentionally unrequested platform or external references)

The slicers narrow the view by **Dependency group** (ordered as in [classicdependencygroups.csv](csv-classicdependencygroups.md), excluding `Features` by default), **Dependency location** (`On a listed page`, `SharePoint site`, `External host`, `SharePoint platform` — excluding `SharePoint platform` by default so custom page and site components stay in focus), and **Dependency read status** (see [Read states](#read-states)). Select `Features` or `SharePoint platform` in those slicers whenever you want to inspect the full list.

The full-width **Page composition** tree nests the selected page's dependencies by actual SharePoint ownership and reference chains (`Site collection` → `Web` → `Master page` / `Holding library` → `[Page]` direct page components → `Web parts` → `Lists & views` → `Files`). If a filter hides a component's parent, the row notes `(via <parent>)` so parent–child relationships remain clear. Hover over any row to see a Microsoft Learn–based definition explaining the component type, group, scope, and full tree path. Each row also shows **Type** (including type details such as specific web part or file kinds), **Dependency location**, **File customization**, **Read status**, **Pages using** (how many of your listed pages share it), and its **Dependency ID**. Right-click any row to **Drill through** directly to **Dependency details (preview)** (or copy its **Dependency ID**).

### 2. Dependency details (preview) — inspect one dependency

Drill through from any row on **Page dependencies (preview)** or switch directly to **Dependency details (preview)** to inspect a single dependency across all listed pages:

- Browse **Dependency inventory** (ordered page and site components first, then most-used first), search by **# (search)** (using a row's `#` number or label from Tab 1), or paste a **Dependency ID** into **Dependency ID (search or paste)**. All **Dependency location** values including `SharePoint platform` are visible by default so drilled-through or pasted platform items are always found.
- The top cards show **Listed pages**, **Dependencies shown** (matching the current slicers), **Pages using selected**, and **References to selected** (`–` until one dependency is selected).
- **Dependency inventory** shows each dependency's **Name**, **Pages using**, **Type**, **Dependency location**, **Read status**, **File customization**, server-relative **Location path**, clickable **URL** icon (for site, web, list, page, file, link and page-hosted items), and **Dependency ID**.
- Select one dependency row (or drill through from Tab 1) to populate **Pages using this dependency** (full wrapped **Page URL**, **Page type**, **Applies through**, and **Depth**) and **References to this dependency** (**Source**, **Found in**, **Attribute**, **References**, **Line**, and **Reference text**).

A user custom action of a web or site collection applies to a page without the page naming it. It is a dependency of the page all the same, and **References to this dependency** shows the web or site collection that holds it.

A single-run report (`report --id <id>` or `report --mode PageAnalysis --id <id>`) also uses `PageDependenciesReport.pbit` for that assessment. Standard Classic tenant reports (`ClassicAssessmentReport.pbit`) remain untouched.

## Read states

Every listed page and every dependency has a read state:

Value | Meaning
------|--------
`Complete` | Read completely
`Missing` | It does not exist
`Denied` | The account running the assessment may not read it
`TooLarge` | Over the size limit (4 MiB per file, 2,000 dependencies, 5,000 references, or 512 KiB of reference text per page)
`Failed` | The read failed for another reason
`NotRequested` | Recorded but not read on purpose: SharePoint's own files, other hosts, and pages that a listed page links to

A listed page read in part keeps what was read, with the state of the part that was not. When its list item cannot be read, its file is still read and its dependencies are listed, its web parts are not read, and its state is `Denied` or `Failed`. When its web parts cannot be read, what its file and list item name is listed, and its state is `Denied` or `Failed`.

## CSV files

Every Classic report writes the eight files of the tab, with their header only when the assessment did not run `PageAnalysis`:

File | Content
-----|--------
[classicdependencypages.csv](csv-classicdependencypages.md) | One row per listed page
[classicdependencies.csv](csv-classicdependencies.md) | One row per dependency
[classicdependencyreferences.csv](csv-classicdependencyreferences.md) | One row per reference, as written in its source
[classicpagedependencies.csv](csv-classicpagedependencies.md) | One row per listed page and dependency it reaches
[classicdependencygroups.csv](csv-classicdependencygroups.md) | The groups, in their order
[classicdependencyrun.csv](csv-classicdependencyrun.md) | The run: its versions, when the pages were collected and how many were listed
[classicdependencyrules.csv](csv-classicdependencyrules.md) | Reserved for a later release; header only
[classicdependencyfindings.csv](csv-classicdependencyfindings.md) | Reserved for a later release; header only
