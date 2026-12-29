# Page dependencies report: model sheet and tab sheet

This sheet describes the dedicated **`PageDependenciesReport.pbit`** template for `PageAnalysis` (`report --mode PageAnalysis`): the 8 tables, column types, relationships and measures of the model (sections 1 to 4), and each visual of both tabs plus the hidden hover tooltip page (section 5). `ClassicAssessmentReport.pbit` remains untouched for standard Classic tenant scans. The CSV files are described for users in `docs/classic/csv-classicdependency*.md` and `docs/classic/csv-classicpagedependencies.md`.

Both copies of the dedicated template are byte-identical: `src/PnP.Scanning/Reports/Classic/PageDependenciesReport.pbit` and `src/PnP.Scanning/PnP.Scanning.Core/Scanners/Classic/PageDependenciesReport.pbit`. `PbitRewriteTests` checks the 8 tables, 6 relationships, measures, and visuals against this sheet, and verifies `ClassicAssessmentReport.pbit` carries no Page dependencies tables.

Running `report --mode PageAnalysis` without `--id` compounds all compatible finished `PageAnalysis` assessments on disk (checking `InputVersion`, `AnalysisVersion`, `PatternVersion`, and committed digest), letting the latest compatible run win per listed `PageKey` and updating the export folder atomically so Power BI Desktop **Refresh** pulls in newly analyzed pages.

To change the template in Power BI Desktop, open `PageDependenciesReport.pbit` against the synthetic sample files in `src/PnP.Scanning/Reports/Classic` (four listed pages on one invented site collection, with dependencies in all ten groups, every "applies through" value and several read states), then follow `src/PnP.Scanning/Reports/instructions for creating and updating power bi pbit files.md` to save it and replace both copies.

## 1. Tables

One table per file, named like the file without `.csv`, as the other Classic tables are. Every query reads the file from the authoring folder, `q:\github\pnpassessment\src\PnP.Scanning\Reports\Classic\`, which `report` rewrites to the export folder, together with the delimiter.

Each query follows this pattern; only the file name, the number of columns and the typed columns change:

```text
let
    Source = Csv.Document(File.Contents("q:\github\pnpassessment\src\PnP.Scanning\Reports\Classic\classicdependencies.csv"),[Delimiter=",", Columns=19, Encoding=65001, QuoteStyle=QuoteStyle.Csv]),
    #"Promoted Headers" = Table.PromoteHeaders(Source, [PromoteAllScalars=true]),
    #"Replaced Value" = Table.ReplaceValue(#"Promoted Headers","",null,Replacer.ReplaceValue,{"Length"}),
    #"Changed Type" = Table.TransformColumnTypes(#"Replaced Value",{{"Length", Int64.Type}}, "en-US")
in
    #"Changed Type"
```

- `Encoding=65001`. The files are UTF-8. A level of "Where it lives" that does not apply holds `–`, and titles and URLs can hold any character. The older Classic tables read Windows-1252; these do not.
- `QuoteStyle=QuoteStyle.Csv`. A value can hold commas, quotes and line breaks, for example a reference as written.
- Columns that can be empty are replaced with null before they are typed: an empty text does not convert to a number or a date.
- Every column not listed below is text, keys included. The date column is converted in its query with the `en-US` culture, as the template tests require of every date column (the model's `sourceQueryCulture` is already `en-US`).
- `classicdependencies` adds nine computed columns in its query:
  - `WhereItLives`: the levels `SiteUrl`, `WebUrl`, `Location`, `Item` and `Part` that apply, joined with ` > `.
  - `TypeDisplay`: combines `DependencyType` and distinct non-empty `TypeDetail` as `<DependencyType> (<TypeDetail>)` (for example `Web part (SiteFeedWebPart)` or `File (Script)`), falling back to `DependencyType`.
  - `DependencyUrl` (`dataCategory: WebUrl`): displays the C#-computed `Url` column from `classicdependencies.csv` (hidden `Url` source column) directly when non-empty, or `–` when the dependency has no navigable URL.
  - `LocationPathDisplay`: server-relative SharePoint path (or full URL for `External` items, and exact site-relative-resolved `webPath` for `Web` dependencies) so distinguishing paths appear without repeating the tenant hostname.
  - `DependencyLocation` (sorted by hidden `DependencyLocationOrder` `1..4`): friendly display labels for `Origin` (`On a listed page`, `SharePoint site`, `External host`, `SharePoint platform`).
  - `ReadStatusDisplay`: friendly display labels for `ReadState` (`NotRequested` → `Not requested`, `TooLarge` → `Size limit exceeded`; others unchanged).
  - `FileCustomizationDisplay`: friendly display labels for SharePoint's `CustomizedPageStatus` enum (`Uncustomized` → `Built-in (unmodified)`, `Customized` → `Built-in (customized)`, `None` → `Custom file`, blank for non-files).
  - `TreeItem` (hidden): globally case-insensitively unique, nonblank, progressively context-qualified label used across Tab 2's inventory and hover tooltip (`Name (item/location)` when unique, adding short web leaf, parent folder/site path, short GUID hint, and reserved-set deterministic `[n]` fallback only if still colliding).
- `classicdependencypages` adds `PageDisplay` (`PageUrl`, or `PageUrl (host)` when two hosts share a server-relative path), `PageReadStatusDisplay` (`NotRequested` → `Not requested`, `TooLarge` → `Size limit exceeded`), `PageWebUrl` (`dataCategory: WebUrl`), and `InboundLinkPages` (`Int64`, count of other listed classic pages linking to this page). Page type keeps the `ClassicPageRules` constants (`WikiPage`, `WebPartPage`, `PublishingPage`, `ASPXPage`, etc.) consistent with the Pages and ASPX tabs.
- `classicpagedependencies` adds `AppliesThroughOrder` (hidden, `1` = `Page` … `6` = `Site collection`, Sort by column on `AppliesThrough`), `TreeOrder` (`Int64`, strict DFS parent-before-children pre-order index per page), `TreeOrderSearch` (searchable text `#<TreeOrder> – <leafLabel>`, qualifying `Ghosted`/`Unghosted`/`Uploaded` status leaves as `<name> (<status>)` so file and master page names stay searchable, sorted by `TreeOrder`, powering Tab 2's `# (search)` slicer), `NodeDepth` (`Int64`, hidden, exact leaf depth `1..13`), `NodeRole` (hidden, single-word role `Root` | `Storage` | `Reference` | `Setting` | `Markup` | `Runtime`), stepped hierarchy columns **`L1..L13`** (each sorted by hidden global case-insensitive 1-to-1 dense rank **`L1Sort..L13Sort`** so `SortByColumn` never hits 1-to-many collisions across pages) with corresponding hidden **`L1Role..L13Role`** columns, plus hidden `TreeNode`, `TreeParentKey`, `TreeParentName`, and `TreePath` columns computed per page directly from `classicpagedependencies.csv`, `classicdependencies.csv`, and `classicdependencyreferences.csv`.
  - **SPOM + ASP.NET True-Containment Page Model (unflattened, zero compound `·` labels):** Organizes every page into true object-model containment under `SPSite` (`Site Features`, `Site UserCustomActions`, `Root SPWeb` → `Master Page Gallery` → `Master Page Files` / `Publishing Page Layout Files` → `<filename>` → `Ghosted` / `Unghosted` / `Uploaded` → internal markup) and `SPWeb` (`Web Settings` [`Web Template`, `Master & Layout Settings`, `Branding & Script URLs`, `Navigation`], `Web Features`, `Web UserCustomActions`, `Data SPList` → `<List>` → `Views` / `Content Types` / `List Columns` / `List Custom Actions`, `Hosting SPList` → `<Holding Library>` → `Views` / `Content Types` / `List Columns` / `List Custom Actions`, and `ASPX Page` → `SPFile` [`<page.aspx>` → `Ghosted` / `Unghosted` / `Uploaded` → inline controls & assets], `SPListItem` [`Rich Content` & `Page Columns`], and `ASP.NET Runtime` [`Page Handler`, `Master Page Reference`, `Page Layout Reference`, and `SPWebPartManager` → `Web Part Zones` / `Web Parts` → `<Web Part Type>` → `<Instance>` → `Inline Markup` / referenced files]).
  - Maps `SPCustomizedPageStatus` directly into the tree (`Uncustomized` → `Ghosted`, `Customized` → `Unghosted`, `None` → `Uploaded`; omitted when blank/unread) and uses explicit parent → child nodes with no parenthetical sub-types.
  - Lazily skips grouping `classicdependencyreferences.csv` into `refsByTo` whenever all `Depth > 1` rows already carry `ParentKey`.

Table | Columns | Typed columns (empty to null first)
------|---------|------------------------------------
`classicdependencypages` | 8 | `DependencyCount` whole number
`classicdependencies` | 19 | `Length` whole number (empty to null); `Url` hidden text source column
`classicdependencyreferences` | 10 | `Line` whole number (empty to null)
`classicpagedependencies` | 6 | `Depth` whole number
`classicdependencygroups` | 3 | `SortOrder` whole number
`classicdependencyrun` | 9 | `PatternVersion` and `ListedPages` whole numbers; `CollectedAtUtc` date/time with `en-US` (empty to null)
`classicdependencyrules` | 11 | none
`classicdependencyfindings` | 7 | `Line` whole number (empty to null)

Every Classic report writes all eight files, with their headers only when the assessment did not run `PageAnalysis`, so the tables load in every Classic report and are then empty.

## 2. Relationships

From (one) | To (many) | Cross filter
-----------|-----------|-------------
`classicdependencypages[PageKey]` | `classicpagedependencies[PageKey]` | Single
`classicdependencies[DependencyKey]` | `classicpagedependencies[DependencyKey]` | Both, so the Page slicer filters the Dependencies table
`classicdependencygroups[DependencyGroup]` | `classicdependencies[DependencyGroup]` | Single
`classicdependencies[DependencyKey]` | `classicdependencyreferences[ToKey]` | Single
`classicdependencies[DependencyKey]` | `classicdependencyfindings[DependencyKey]` | Single
`classicdependencyrules[RuleId]` | `classicdependencyfindings[RuleId]` | Single

The new tables have no relationship to the older Classic tables. `classicdependencyrun` stands alone. `classicdependencyrules` and `classicdependencyfindings` are empty in this release; their relationships are there so a later release adds rows without changing the model.

## 3. Measures

Each measure is on the table it counts, and each is a whole number. The four measures of the cards are 0 rather than blank when nothing is counted, so the cards of a report without page analysis show 0.

Table | Measure | Definition
------|---------|-----------
`classicdependencypages` | `Listed pages` | `COUNTROWS ( classicdependencypages ) + 0`
`classicdependencypages` | `Selected page type` | `COALESCE ( SELECTEDVALUE ( classicdependencypages[PageType] ), "–" )`
`classicdependencypages` | `Selected page read state` | `COALESCE ( SELECTEDVALUE ( classicdependencypages[PageReadStatusDisplay] ), "–" )`
`classicdependencypages` | `Inbound .aspx links` | `IF ( HASONEVALUE ( classicdependencypages[PageKey] ), FORMAT ( SELECTEDVALUE ( classicdependencypages[InboundLinkPages] ) + 0, "#,0" ), "–" )`
`classicdependencies` | `Dependencies` | `COUNTROWS ( classicdependencies ) + 0`
`classicdependencies` | `Shared dependencies` | `COUNTROWS ( FILTER ( classicdependencies, [Used by] >= 2 ) ) + 0`
`classicdependencies` | `Incomplete reads` | `COUNTROWS ( FILTER ( classicdependencies, classicdependencies[ReadState] IN { "Missing", "Denied", "Failed", "TooLarge" } ) ) + 0`
`classicdependencies` | `Selected dependency key` *(hidden)* | `CALCULATE ( SELECTEDVALUE ( classicdependencies[DependencyKey] ), REMOVEFILTERS ( classicdependencypages ), REMOVEFILTERS ( classicpagedependencies[PageKey], classicpagedependencies[AppliesThrough], classicpagedependencies[AppliesThroughOrder], classicpagedependencies[Depth] ), REMOVEFILTERS ( classicdependencyreferences[ReferenceKey], classicdependencyreferences[FromKey], classicdependencyreferences[FromName], classicdependencyreferences[FoundIn], classicdependencyreferences[Attribute], classicdependencyreferences[ReferenceAsWritten], classicdependencyreferences[Line] ) )` (single helper resolving the selected dependency while preserving `L1..L13` drill-through and `TreeOrderSearch` slicer filters)
`classicdependencies` | `One dependency selected` | `NOT ISBLANK ( [Selected dependency key] )`
`classicpagedependencies` | `Used by` | `IF ( COUNTROWS ( classicdependencies ) > 0, VAR depKeys = VALUES ( classicdependencies[DependencyKey] ) RETURN CALCULATE ( DISTINCTCOUNT ( classicpagedependencies[PageKey] ), REMOVEFILTERS ( classicpagedependencies ), classicpagedependencies[DependencyKey] IN depKeys ) + 0 )`
`classicpagedependencies` | `Composition node` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, ... )` — displays `TreeNode` (`└─ ` indented label) and dynamically appends ` (via <TreeParentName>)` whenever a slicer hides the row's direct parent (`ALLSELECTED ()` visibility check)
`classicpagedependencies` | `Pages using selected` | `VAR selectedDep = [Selected dependency key] RETURN IF ( NOT ISBLANK ( selectedDep ), FORMAT ( CALCULATE ( DISTINCTCOUNT ( classicpagedependencies[PageKey] ), REMOVEFILTERS ( classicpagedependencies ), classicpagedependencies[DependencyKey] = selectedDep ) + 0, "#,0" ), "–" )` (counts all listed pages using the selected dependency even when drilled via `L1..L13` or searched by `#`)
`classicpagedependencies` | `Page items` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, DISTINCTCOUNT ( classicpagedependencies[DependencyKey] ) )`
`classicpagedependencies` | `Item type` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[TypeDisplay] ) ) )`
`classicpagedependencies` | `Item location` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[DependencyLocation] ) ) )`
`classicpagedependencies` | `Item customized` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[CustomizedPageStatus] ) ) )`
`classicpagedependencies` | `Item read state` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[ReadStatusDisplay] ) ) )`
`classicpagedependencies` | `Item used by` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), [Used by] ) )`
`classicpagedependencies` | `Item ID` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[DependencyKey] ) ) )`
`classicpagedependencies` | `Page applies through` | `IF ( COUNTROWS ( classicdependencypages ) > 0, VAR selectedDep = [Selected dependency key] RETURN IF ( NOT ISBLANK ( selectedDep ), VAR rowPageKeys = VALUES ( classicdependencypages[PageKey] ) RETURN CALCULATE ( IF ( NOT ISEMPTY ( classicpagedependencies ), COALESCE ( CONCATENATEX ( FILTER ( VALUES ( classicpagedependencies[AppliesThrough] ), NOT ISBLANK ( classicpagedependencies[AppliesThrough] ) && classicpagedependencies[AppliesThrough] <> "" ), classicpagedependencies[AppliesThrough], ", ", classicpagedependencies[AppliesThrough], ASC ), "–" ) ), REMOVEFILTERS ( classicpagedependencies ), classicpagedependencies[PageKey] IN rowPageKeys, classicpagedependencies[DependencyKey] = selectedDep ) ) )`
`classicpagedependencies` | `Page depth` | `IF ( COUNTROWS ( classicdependencypages ) > 0, VAR selectedDep = [Selected dependency key] RETURN IF ( NOT ISBLANK ( selectedDep ), VAR rowPageKeys = VALUES ( classicdependencypages[PageKey] ) RETURN CALCULATE ( MIN ( classicpagedependencies[Depth] ), REMOVEFILTERS ( classicpagedependencies ), classicpagedependencies[PageKey] IN rowPageKeys, classicpagedependencies[DependencyKey] = selectedDep ) ) )`
`classicpagedependencies` | `Matrix order`, `Matrix role`, `Matrix read status`, `Matrix pages using`, `Matrix URL`, `Matrix dependency ID` | SQLBI ragged-hierarchy Matrix measures (`BrowseDepth = ISINSCOPE(L1) + ... + ISINSCOPE(L13)` guarded by `BrowseDepth > 0 && BrowseDepth <= MAX(NodeDepth)` so shallower branches never render `(Blank)` child rows); displays exact leaf attributes at `NodeDepth = BrowseDepth` and container `L{k}Role` / minimum `TreeOrder` on structural parent rows (`[Matrix pages using]` pins `classicdependencies[DependencyKey] = exactKey` so `[Used by]` stays exact across `REMOVEFILTERS(classicpagedependencies)`; `[Matrix URL]` carries `dataCategory: WebUrl` with `http://`/`https://` guard and renders as a clickable URL icon via visual `urlIcon: true`)
`classicpagedependencies` | `Tooltip heading`, `Tooltip badge`, `Tooltip description`, `Tooltip scope and group`, `Tooltip footer`, `Tooltip body` | Contextual Microsoft Learn–grounded hover card measures used by the hidden **Composition tooltip** Report Page Tooltip across every `L1..L13` Matrix level via `ISINSCOPE` (concrete dependency details at `NodeDepth = BrowseDepth` and SPOM/ASP.NET container definitions on structural branch rows, guarded by `BrowseDepth <= MAX(NodeDepth)`) as well as Tab 2's flat **Dependency inventory** rows (`BrowseDepth = 0` fallback on `classicdependencies[DependencyKey]` / `TreeItem`)
`classicdependencyreferences` | `References` | `IF ( COUNTROWS ( classicdependencyreferences ) > 0, COUNTROWS ( classicdependencyreferences ) )`
`classicdependencyreferences` | `Selected references` | `IF ( COUNTROWS ( classicdependencyreferences ) > 0, IF ( [One dependency selected], COUNTROWS ( classicdependencyreferences ) ) )`
`classicdependencyreferences` | `References to selected` | `VAR selectedDep = [Selected dependency key] RETURN IF ( NOT ISBLANK ( selectedDep ), FORMAT ( CALCULATE ( COUNTROWS ( classicdependencyreferences ), REMOVEFILTERS ( classicpagedependencies ), classicdependencyreferences[ToKey] = selectedDep ) + 0, "#,0" ), "–" )`

`Used by` counts the listed pages that use a dependency whichever page the Page slicer selects: with one page selected, the Dependencies table lists that page's dependencies, and `Used by` still says how many of the listed pages use each. `Shared dependencies` follows it: with one page selected, it counts that page's dependencies that another listed page uses too.

`Used by` is blank for a dependency the slicers leave out, and 0 for a dependency that no listed page uses, such as the row of a listed page that no other listed page uses. A table lists a row while one of its measures has a value. Without the test on `classicdependencies`, `Used by` would have a value for every dependency, because it removes the filter of the Page slicer, and the Dependencies table would list every dependency of the run with one page selected. The test is on `classicdependencies` because the Page slicer reaches it through `classicpagedependencies`, the relationship that filters in both directions. A report without page analysis has no dependency, so `Used by` is blank and the table is empty.

`References` and `Selected references` count the references a row of the **References to this dependency** table stands for (`Selected references` stays blank until `[One dependency selected]` is true). The table groups its rows by what it shows, so two references written alike on one line, or by two dependencies with the same name, are one row with `References` 2.

`Dependencies` counts every row matching the current slicers, the listed pages included: each listed page is a row of the group `Page`, with its read state. `Incomplete reads` counts only dependencies with `ReadState` in `{ Missing, Denied, Failed, TooLarge }` (excluding intentionally `NotRequested` platform or external references).

## 4. Values the slicers show

Column | Values
-------|-------
`DependencyGroup` | The ten groups of `classicdependencygroups`, ordered by `SortOrder` (set "Sort by column" on `DependencyGroup`)
`DependencyLocation` | `On a listed page`, `SharePoint site`, `External host`, `SharePoint platform` (ordered by `DependencyLocationOrder`)
`SnapshotScope` | `Page & custom`, `Container background` (ordered by `SnapshotScopeOrder`); classifies `Feature` rows and uncustomized OOB `Content type` / `List view` rows (no outgoing non-`SharePoint` reference) as `Container background`
`ReadStatusDisplay` | `Complete`, `Missing`, `Denied`, `Size limit exceeded`, `Failed`, `Not requested`
`AppliesThrough` | `Page`, `Page layout`, `Master page`, `List or library`, `Web`, `Site collection` (ordered by `AppliesThroughOrder`)

## 5. The two tabs

The feature provides two tabs following the ASPX tab, reflecting two distinct workflows: breaking down one listed page, and inspecting one shared dependency across all listed pages. Neither tab shares filters with the older Classic tabs.

### 5.1 Tab 1: Page dependencies (preview)

Title: **Page dependencies (preview)** (directly after ASPX). Single-page page-first composition perspective.

Area | Visual | Title | Fields and settings
-----|--------|-------|--------------------
Top left | Text box | | `#118dff` 14pt bold heading, concise subtitle, and note explaining default exclusions (`Container background`, `SharePoint platform`)
Top right | Card | Page type | `[Selected page type]` (`WikiPage`, `WebPartPage`, etc.)
Top right | Card | Page read status | `[Selected page read state]`
Top right | Card | Inbound .aspx links | `[Inbound .aspx links]` (count of other analyzed classic pages linking to the selected page)
Top right | Card | Dependencies shown | `[Dependencies]`
Top right | Card | Shared (2+ pages) | `[Shared dependencies]`
Top right | Card | Incomplete reads | `[Incomplete reads]` (`Missing`, `Denied`, `Failed`, `TooLarge`; excludes `NotRequested`)
Top | Slicer, searchable drop-down (single select) | Page URL | `classicdependencypages[PageDisplay]`, `singleSelect: true`, `strictSingleSelect: true`
Top | Table (single-cell icon link) | Open | `classicdependencypages[PageWebUrl]` (`dataCategory: WebUrl`, `urlIcon: true`) — O(1) lookup of `[PageKey]` into `classicdependencies[Url]`; single-click jump to open the currently selected scanned page in the browser
Top | Slicer, drop-down | Dependency group | `classicdependencygroups[DependencyGroup]`, ordered by `SortOrder`
Top | Slicer, drop-down | Dependency location | `classicdependencies[DependencyLocation]`, ordered by `DependencyLocationOrder`; excludes `SharePoint platform` by default
Top | Slicer, drop-down | Snapshot scope | `classicdependencies[SnapshotScope]`, ordered by `SnapshotScopeOrder`; excludes `Container background` (`Feature`, plus uncustomized OOB `Content type` and `List view` rows) by default — check `Container background` to inspect the full container snapshot
Top | Slicer, drop-down | Dependency read status | `classicdependencies[ReadStatusDisplay]`
Main (full width) | Matrix (`pivotTable`, stepped layout with `+/-` expand/collapse icons) | Page composition | Rows: `L1..L13` (stepped unflattened SPOM + ASP.NET true-containment hierarchy, sorted globally 1-to-1 by `L1Sort..L13Sort`, SQLBI ragged guard `BrowseDepth <= MAX(NodeDepth)` hiding `(Blank)` child rows). Values: `[Matrix order]` as "#", `[Matrix role]` as "Role" (`Root` \| `Storage` \| `Reference` \| `Setting` \| `Markup` \| `Runtime`), `[Matrix read status]` as "Read status", `[Matrix pages using]` as "Pages using", `[Matrix URL]` as clickable URL icon ("URL", `dataCategory: WebUrl`, `urlIcon: true`), `[Matrix dependency ID]` as "Dependency ID". Bound to the hidden **Composition tooltip** Report Page Tooltip (`visualTooltip.type = 'Canvas'`)

### 5.2 Tab 2: Dependency details (preview)

Title: **Dependency details (preview)** (directly after Page dependencies). Native Drillthrough destination (`pods` binding on `classicdependencies[DependencyKey]` and `classicpagedependencies[L1..L13]` so right-clicking any row header or value cell in Tab 1's Matrix offers Drill through, `Keep all filters: Off`) and standalone dependency lookup.

Area | Visual | Title | Fields and settings
-----|--------|-------|--------------------
Top left | Text box | | `#118dff` 14pt bold heading, subtitle, and browse/search/drillthrough instruction
Top right | Card | Listed pages | `[Listed pages]`
Top right | Card | Dependencies shown | `[Dependencies]` (cross-filtering from Dependency inventory disabled via section `relationships` `NoFilter` so selecting a row keeps the filtered inventory total)
Top right | Card | Pages using selected | `[Pages using selected]` (`–` until one dependency is selected, whole integer when selected)
Top right | Card | References to selected | `[References to selected]` (`–` until one dependency is selected, whole integer when selected)
Top | Slicer, searchable drop-down | # (search) | `classicpagedependencies[TreeOrderSearch]` (`#<TreeOrder> – <leafLabel>`, with `Ghosted`/`Unghosted`/`Uploaded` leaves qualified as `<name> (<status>)`, sorted numerically by `TreeOrder`), `selfFilterEnabled: true`
Top | Slicer, searchable drop-down | Dependency ID (search or paste) | `classicdependencies[DependencyKey]`, `selfFilterEnabled: true`
Top | Slicer, drop-down | Dependency group | `classicdependencygroups[DependencyGroup]`, ordered by `SortOrder`
Top | Slicer, drop-down | Dependency location | `classicdependencies[DependencyLocation]` (all locations included by default so drilled-through or pasted platform IDs are always visible)
Upper (full width) | Table | Dependency inventory | `TreeItem` as "Name", `[Used by]` as "Pages using", `TypeDisplay` as "Type", `DependencyLocation` as "Dependency location", `ReadStatusDisplay` as "Read status", `FileCustomizationDisplay` as "File customization", `LocationPathDisplay` as "Location path", `DependencyUrl` as clickable URL icon ("URL", `urlIcon: true`), `DependencyKey` as "Dependency ID". Sorted by `DependencyLocation` ascending (`On a listed page` → `SharePoint site` → `External host` → `SharePoint platform`), then `[Used by]` descending, then `TreeItem` ascending
Bottom left | Table | Pages using this dependency | `classicdependencypages[PageDisplay]` as "Page URL" (`wordWrap: true`), `classicdependencypages[PageType]` as "Page type", `[Page applies through]` as "Applies through", `[Page depth]` as "Depth" (blank until one dependency is selected; resolves across all listed pages even under `L1..L13` drill-through or `# (search)`; cross-filtering out to the cards, inventory, and references tables disabled via section `relationships` `NoFilter` so clicking a page row never blanks Tab 2 under `L1..L13` or `# (search)`)
Bottom right | Table | References to this dependency | `classicdependencyreferences[FromName]` as "Source", `FoundIn` as "Found in", `Attribute` as "Attribute", `[Selected references]` as "References" (blank until one dependency is selected), `Line` as "Line", `ReferenceAsWritten` as "Reference text" (`wordWrap: true`)

### 5.3 Hidden Report Page Tooltip: Composition tooltip

Title: **Composition tooltip** (`ReportSectionCompositionTooltip`, hidden in View mode, `410 × 250` ActualSize, `type: 1`, bound via `PodCompositionTooltip` `type: 2`). Attached via `vcObjects.visualTooltip` (`type: 'Canvas'`) to Tab 1's **Page composition** matrix and Tab 2's **Dependency inventory** table. Displays Microsoft Learn–grounded definitions on hover for every SPOM + ASP.NET structural container level on Tab 1 and all 21 individual **Dependency type** items across both Tab 1 and Tab 2.

Both tabs and the hover tooltip state facts only. No title, column name, tooltip or value on either tab says whether a page or dependency is fit for anything.
