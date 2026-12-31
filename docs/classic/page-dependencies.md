# Page dependencies (preview)

Page dependencies shows what a list of classic pages is built from. You give the tool the pages you care about; it reads each page and everything the page is built from, and shows the result in the **Page dependencies (preview)** tab of the Classic report: what each page depends on, where each dependency lives, and how many of your listed pages use it.

> [!NOTE]
> Page dependencies is a **preview**, in the releases after version 1.17.1 of the Microsoft 365 Assessment tool. The preview writes its versions into [classicdependencyrun.csv](csv-classicdependencyrun.md): input version `page-dependencies-v1`, analysis version `page-dependencies-analysis-v1` and pattern version `1`, with the version of the tool that collected the pages.

The tab states facts: what is there, where it lives and which pages use it. It does not say whether a page or a dependency is fit for anything.

## Classic page modernization roadmap (direction)

> [!NOTE]
> This roadmap outlines our current direction and priorities to help you plan ahead. Specific capabilities and timelines may evolve based on community feedback.

### 1. Why start with a clean page composition model

Reliable modernization — whether automated or developer-driven — depends on knowing *everything* a classic page actually relies on (master pages, layouts, web parts, lists, views, scripts, styles, custom actions, and settings). `PageAnalysis` establishes that clean, factual, machine-readable bill of materials first so every downstream modernization path builds on the same source of truth.

### 2. How modernization will work: two complementary paths

Building on this classic page model, we are investing in bridging classic pages to modern SharePoint targets through two complementary approaches:

1. **Programmatic bulk modernization (via PnP Core SDK and PnP PowerShell):** Recognize classic ingredients that have clear modern equivalents and transform standard pages consistently at scale.
2. **Coding-agent–assisted fine-grained modernization (via Microsoft Learn and PnP open-source guidance):** Pair the exported composition report and classic assets with modern coding agents to selectively modernize or rewrite high-value, heavily customized pages (for example, into [SPFx](https://learn.microsoft.com/en-us/sharepoint/dev/spfx/sharepoint-framework-overview) solutions) with human review.

### 3. Who this enables and where capabilities will land

| Audience | Channel | How you modernize |
| --- | --- | --- |
| **PnP users — broad estimation & standard pages** | Stable Microsoft 365 Assessment (`Classic`) + **PnP PowerShell** (`PnP.Core`) | Inventory tenant-wide readiness and programmatically convert eligible classic pages at scale (see [Migrate to modern](migrate-minimal-permissions.md)). |
| **PnP power users — customized pages + coding agents** | `PageAnalysis` preview + **Microsoft Learn / PnP open-source guidance** | Export page composition CSVs and Power BI report and use coding agents for fine-grained conversion or SPFx rewrites (reusing generic media/CSS and translating classic `.master`/layout/`.js` assets; visual redesign remains human-guided). |
| **Organizations without access to open-source PnP tools** | **Built-in Microsoft first-party SharePoint experiences** | Over time, bring comparable assessment and modernization capabilities into first-party Microsoft experiences for customers who cannot run community/open-source tooling. |

### 4. What to expect today

Our goal is to help every customer move classic pages into modern SharePoint, while being transparent about today's gaps:

- **Incomplete 1:1 composition mapping:** Classic SharePoint concepts (custom master pages, page layouts, nested scripts, and legacy server controls) do not always have a direct 1:1 equivalent in modern pages.
- **Limited shared customization and asset reuse in modern:** Modern SharePoint does not yet match every classic capability for page-level customization or tenant-, site-, and web-level shared asset and chrome reuse.
- **Recommended approach today:** Stay on the latest stable release for broad estimation and standard pages, and convert complex, heavily used, or high-value customized pages in **small batches** using `PageAnalysis` while platform and tooling gaps continue to close.

Have modern targets you already use (or want classic pages mapped to)? Share your scenarios in [GitHub Issues](https://github.com/pnp/pnpassessment/issues).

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
Inbound .aspx links | Other analyzed classic pages that link to the selected page
Dependencies shown | The dependencies of the selected page matching the current filters
Shared (2+ pages) | The shown dependencies of the selected page that two or more of your listed pages use
Incomplete reads | The shown dependencies that could not be read completely (`Missing`, `Denied`, `Failed`, `Size limit exceeded`; excludes intentionally unrequested platform or external references)

The slicers narrow the view by **Dependency group** (ordered as in [classicdependencygroups.csv](csv-classicdependencygroups.md)), **Dependency location** (`On a listed page`, `SharePoint site`, `External host`, `SharePoint platform` — excluding `SharePoint platform` by default so custom page and site components stay in focus), **Snapshot scope** (`Page & custom` vs `Container background` — excluding `Container background` features and uncustomized built-in content types and list views by default), and **Dependency read status** (see [Read states](#read-states)). Select `SharePoint platform` or `Container background` in those slicers whenever you want to inspect the full list.

The full-width **Page composition** tree nests the selected page's dependencies by actual SharePoint ownership and reference chains (`Site collection` → `Web` → `Master page` / `Holding library` → `[Page]` direct page components → `Web parts` → `Lists & views` → `Files`). If a filter hides a component's parent, the row notes `(via <parent>)` so parent–child relationships remain clear. Hover over any row to see a Microsoft Learn–based definition explaining the component type, group, scope, and full tree path. Each row also shows **Role**, **Read status**, **Pages using** (how many of your listed pages share it), a clickable **URL** icon (for dependencies with a navigable URL), and its **Dependency ID**. Right-click any row to **Drill through** directly to **Dependency details (preview)** (or copy its **Dependency ID**).

### 2. Dependency details (preview) — inspect one dependency

Drill through from any row on **Page dependencies (preview)** or switch directly to **Dependency details (preview)** to inspect a single dependency across all listed pages:

- Browse **Dependency inventory** (ordered page and site components first, then most-used first), search by **Name (search)**, or paste a **Dependency ID** into **Dependency ID (search or paste)**. All **Dependency location** values including `SharePoint platform` are visible by default so drilled-through or pasted platform items are always found.
- The top cards show **Listed pages**, **Dependencies shown** (matching the current slicers), **Pages using selected**, and **References to selected** (`–` until one dependency is selected).
- **Dependency inventory** shows each dependency's **Name**, **Pages using**, **Type**, **Dependency location**, **Read status**, **File customization**, server-relative **Location path**, clickable **URL** icon (for site, web, list, page, file, link and page-hosted items), and **Dependency ID**.
- Select one dependency row (or drill through from Tab 1) to populate **Pages using this dependency** (full wrapped **Page URL**, **Page type**, **Applies through**, and **Depth**) and **References to this dependency** (**Source**, **Found in**, **Attribute**, **References**, **Line**, and **Reference text**).

A user custom action of a web or site collection applies to a page without the page naming it. It is a dependency of the page all the same, and **References to this dependency** shows the web or site collection that holds it.

A single-run report (`report --id <id>` or `report --mode PageAnalysis --id <id>`) also uses `PageDependenciesReport.pbit` for that assessment. Standard Classic tenant reports (`ClassicAssessmentReport.pbit`) remain untouched.

## End-to-end example: Classic portal to SPFx

To illustrate what `PageAnalysis` surfaces on a realistic classic customization — and how teams can use that inventory when prototyping a modern replacement — this walkthrough traces **Contoso Connect**, a sample classic Publishing Portal home page (`Contoso-Home.aspx`), from discovery to a running [SPFx (SharePoint Framework)](https://learn.microsoft.com/en-us/sharepoint/dev/spfx/sharepoint-framework-overview) React web part.

The sample portal combines the typical building blocks of a customized classic intranet:

- **Master page and layout:** Custom master page (`contoso-portal.master`) and a custom 3-column page layout (`ContosoPortalHomeLayout.aspx`) defining 4 web part zones (`ContosoHero`, `ContosoLeft`, `ContosoCenter`, `ContosoRight`).
- **Styling, scripts, and media:** Custom CSS theme (`contoso-portal.css`), 4 modular JavaScript widgets (hero carousel, news category filter tabs, global clocks and quick search, and an interactive pulse poll), and 8 branded images.
- **Classic web parts and backing lists:** 5 `ScriptEditorWebPart`, 1 `ContentEditorWebPart`, and 3 `XsltListViewWebPart` web parts backed by SharePoint lists (`Contoso Announcements`, `Contoso Upcoming Events`, and `Contoso Policy Updates`).

### 1. Classic page ("Before")

Rendered in classic SharePoint, `Contoso-Home.aspx` displays the branded header with live world clocks and navigation bar, a scrolling ticker, an interactive hero carousel, category-filtered news cards, operational KPIs with a live countdown, an employee pulse poll, and classic list views fed by SharePoint lists:

![Contoso Connect classic SharePoint Publishing Portal home page before modernization](../images/page-dependencies-example-before-classic.png)

### 2. Analyze page composition with `PageAnalysis`

Add the target page URL to a page list file (for example, `https://contoso.sharepoint.com/sites/contoso-portal/Pages/Contoso-Home.aspx` in `c:\assessment\pages.txt`), run the `PageAnalysis` assessment, and export the CSV files and dedicated Power BI report (`PageDependenciesReport.pbit`):

```console
microsoft365-assessment.exe start --mode Classic --classicinclude PageAnalysis --pagesfile "c:\assessment\pages.txt" --authmode application --tenant contoso.sharepoint.com --applicationid 26ff597b-03bf-401a-9f4f-bb3ee8b82478 --certpath "My|CurrentUser|A1FCF8AFC6E7421CCB2FA2877743E74C6CE80ABD"
microsoft365-assessment.exe report --mode PageAnalysis --path "c:\assessment\page-report"
```

Across this single page, the analysis surfaced **146 total dependencies** and **201 references** with **0 incomplete reads** (`Complete` page read status). In the default **Page dependencies (preview)** view — which focuses on custom and site components by hiding `SharePoint platform` and `Container background` items (features and uncustomized built-in content types and list views) — **51 dependencies** appear in the hierarchical composition tree, tracing `contoso-portal.master`, `ContosoPortalHomeLayout.aspx`, `contoso-portal.css`, all 4 scripts, all 8 images, all 9 web parts, and the 3 backing lists:

![Page dependencies Power BI report tab showing 51 custom and site dependencies in the Page composition tree for Contoso-Home.aspx](../images/page-dependencies-example-report-composition.png)

Switching to **Dependency details (preview)** (or drilling through from any row) exposes all **146 dependencies** in the inventory and shows exact source references. Selecting `contoso-portal.master`, for example, shows **1** page using it and **2** exact references: the page directive (`~masterurl/custom.master` on line 1 of `Contoso-Home.aspx`) and the web's `CustomMasterUrl` setting:

![Dependency details Power BI report tab showing 146 total dependencies and exact page directive and web setting references for contoso-portal.master](../images/page-dependencies-example-report-details.png)

### 3. Experiment with a coding agent to reproduce in SPFx ("After")

Power users who have access to modern coding agents and a business need to move customized classic pages into modern SharePoint can feed the exported CSV files, the Power BI report, and the inventoried classic assets directly to a coding agent to prototype an SPFx React solution. Because the dependency report enumerates every master page, layout, stylesheet, script, image, web part, and backing list with exact reference lines, the agent starts from a complete bill of materials instead of guessing what the page loads.

> [!NOTE]
> Modern coding agents are effective at reusing generic web assets (such as `.jpg`, `.png`, `.mp4`, and `.css`) and translating classic SharePoint assets (`.master` files, page layouts, `.js` widgets, classic web part markup, and list views) into React and SPFx components. However, they **will not automatically refresh the visual experience in a new design language**: as shown below, the agent faithfully reproduces the classic layout and interactive behavior inside modern SharePoint unless you explicitly direct it to redesign the user experience.

After deploying the generated SPFx React web part to a modern SharePoint page and connecting it to the live SharePoint lists, the portal runs natively inside modern SharePoint while preserving its interactive carousel, category tabs, countdown, pulse poll, and live list data:

![Contoso Connect portal running as a deployed SPFx React web part on a modern SharePoint page with live SharePoint list data](../images/page-dependencies-example-after-spfx.png)

#### How all 146 Contoso Connect ingredients mapped to modern SPFx

The table below accounts for every dependency `PageAnalysis` discovered on `Contoso-Home.aspx` (`51` custom and site components shown by default on Tab 1, plus `95` background and platform items hidden by default and visible in Tab 2):

| Classic ingredient (`PageAnalysis`) | Count | Disposition | Modern SPFx target (`Contoso-Home-SPFx.aspx`) |
| --- | ---: | --- | --- |
| **Page:** `Contoso-Home.aspx` (`PublishingPage`) | 1 | Replaced | Modern Communication Site page (`LayoutType: Home`, full-width section) |
| **Master page & layout:** `contoso-portal.master` (+ `seattle.master`), `ContosoPortalHomeLayout.aspx` | 3 | Translated | `<ContosoHeader />`, `<ContosoFooter />`, and 4-zone CSS Grid in `ContosoConnectPortal.tsx` |
| **CSS & images:** `contoso-portal.css`, `contoso-logo.png`, 3 hero banners (`hero-*.jpg`), 4 thumbnails (`news-*.jpg`, `spotlight-exec.jpg`) | 9 | **Reused** | CSS scoped in `ContosoConnectPortal.module.scss`; all 8 images bundled in SPFx `ClientSideAssets` (`portalAssets.ts`) |
| **Custom scripts:** `contoso-portal.js`, `contoso-carousel.js`, `contoso-news-tabs.js`, `contoso-pulse-poll.js` | 4 | Translated | React state and effects in `<ContosoHeader />`, `<HeroCarousel />`, `<NewsHighlights />`, and `<EmployeePulsePoll />` |
| **Web part zones:** `ContosoHero`, `ContosoLeft`, `ContosoCenter`, `ContosoRight` | 4 | Translated | Responsive hero banner + 3-column CSS Grid (`260px minmax(0, 1fr) 300px`) |
| **Script & Content Editor web parts + HTML:** 5 `ScriptEditorWebPart`, 1 `ContentEditorWebPart`, 6 `HTML content` blocks | 12 | Translated | `<HeroCarousel />`, `<QuickTools />`, `<ExecutiveSpotlight />`, `<NewsHighlights />`, `<OperationsPulse />`, `<EmployeePulsePoll />` |
| **List views & backing lists:** 3 `XsltListViewWebPart`, 3 data lists (`Contoso Announcements`, `Contoso Upcoming Events`, `Contoso Policy Updates`), `Pages` library, `Title` column, 4 `AllItems.aspx` links | 12 | **Connected live** | 3 modern SharePoint lists queried via `SPHttpClient` (`PortalListService.ts`) and rendered by `<SharePointListCard />` |
| **Site, web, settings & nav:** Site, Web, `CustomMasterUrl` / `MasterUrl`, `TopNavigationMenu` / `V4QuickLaunchMenu` | 6 | Reconfigured | Modern Communication Site, native site nav, and mega-nav links in `ContosoHeader.tsx` |
| **Container background** *(hidden by default on Tab 1)*: 64 `Features`, 10 built-in `Content types`, 4 default `List views` | 78 | **Skipped** | Replaced by modern site capabilities, modern list schemas, and SPFx `skipFeatureDeployment` |
| **SharePoint platform** *(hidden by default on Tab 1)*: 9 `_layouts` files, 3 `Assemblies`, 2 `Page handlers`, 2 `User controls`, `viewlsts.aspx` | 17 | **Skipped** | Replaced natively by the modern SharePoint runtime and SPFx |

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
