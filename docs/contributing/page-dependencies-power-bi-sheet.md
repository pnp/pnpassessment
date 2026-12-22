# Page dependencies tabs: model sheet and tab sheet

This sheet describes the **Page dependencies (preview)** and **Dependency details (preview)** tabs of the Classic report as the template holds them: the tables, column types, relationships and measures of the model (sections 1 to 4), and each visual of both tabs with its fields (section 5). The two tabs are part of the existing `ClassicAssessmentReport` template; no other tab changes, and the tabs after the ASPX tab move two positions to the right. The CSV files are described for users in `docs/classic/csv-classicdependency*.md` and `docs/classic/csv-classicpagedependencies.md`.

The tabs were written into the template from this sheet, in the format of the ASPX tab: the model (`DataModelSchema`), the layout (`Report/Layout`) and the model diagram (`DiagramLayout`) of `ClassicAssessmentReport.pbit`, with the document properties left empty. Both copies are the same file: `src/PnP.Scanning/Reports/Classic/ClassicAssessmentReport.pbit` and `src/PnP.Scanning/PnP.Scanning.Core/Scanners/Classic/ClassicAssessmentReport.pbit`. `PbitRewriteTests` checks the tables, relationships, measures and visuals against this sheet.

To change the tab in Power BI Desktop, start from the `.pbit`, not from `ClassicAssessmentReport.pbix`, which does not have the tab: open the template against the synthetic sample files in `src/PnP.Scanning/Reports/Classic` (four listed pages on one invented site collection, with dependencies in all ten groups, every "applies through" value and several read states), then follow `src/PnP.Scanning/Reports/instructions for creating and updating power bi pbit files.md` to save it and replace both copies.

## 1. Tables

One table per file, named like the file without `.csv`, as the other Classic tables are. Every query reads the file from the authoring folder, `q:\github\pnpassessment\src\PnP.Scanning\Reports\Classic\`, which `report` rewrites to the export folder, together with the delimiter.

Each query follows this pattern; only the file name, the number of columns and the typed columns change:

```text
let
    Source = Csv.Document(File.Contents("q:\github\pnpassessment\src\PnP.Scanning\Reports\Classic\classicdependencies.csv"),[Delimiter=",", Columns=18, Encoding=65001, QuoteStyle=QuoteStyle.Csv]),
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
- `classicdependencies` adds three computed columns in its query:
  - `WhereItLives`: the levels `SiteUrl`, `WebUrl`, `Location`, `Item` and `Part` that apply, joined with ` > `.
  - `TreeItem` (hidden): unique case-insensitive leaf label within each `DependencyGroup` for Tab 1's SPOM composition matrix (`Part` when disambiguated, otherwise `DisplayName`, appending `[DependencyKey]` whenever two items collide case-insensitively within a group).
  - `DependencyUrl` (`dataCategory: WebUrl`): clickable `http://` or `https://` URL with decoded path segments escaped via `Uri.EscapeDataString` for site, web, list, page, file, link, and page-hosted web part/zone/content items, or `–` for non-URL SharePoint objects (features, columns, views, content types, assemblies, handlers, settings, navigation menus, custom actions).
- `classicdependencypages` adds `PageDisplay`: `PageUrl` when unique across the run, or `PageUrl (host)` when two listed pages on different hosts share the same server-relative path.
- `classicpagedependencies` adds a hidden `AppliesThroughOrder` column (`1` = `Site collection`, `2` = `Web`, `3` = `List or library`, `4` = `Master page`, `5` = `Page layout`, `6` = `Page`) and sets "Sort by column" on `AppliesThrough` so the SPOM composition tree always orders top-down from site collection to page.

Table | Columns | Typed columns (empty to null first)
------|---------|------------------------------------
`classicdependencypages` | 8 | `DependencyCount` whole number
`classicdependencies` | 18 | `Length` whole number (empty to null)
`classicdependencyreferences` | 10 | `Line` whole number (empty to null)
`classicpagedependencies` | 5 | `Depth` whole number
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
`classicdependencypages` | `Selected page read state` | `COALESCE ( SELECTEDVALUE ( classicdependencypages[ReadState] ), "–" )`
`classicdependencies` | `Dependencies` | `COUNTROWS ( classicdependencies ) + 0`
`classicpagedependencies` | `Used by` | `IF ( COUNTROWS ( classicdependencies ) > 0, CALCULATE ( DISTINCTCOUNT ( classicpagedependencies[PageKey] ), REMOVEFILTERS ( classicdependencypages ), REMOVEFILTERS ( classicpagedependencies[AppliesThrough], classicpagedependencies[AppliesThroughOrder] ) ) + 0 )`
`classicpagedependencies` | `Pages using` | `DISTINCTCOUNT ( classicpagedependencies[PageKey] ) + 0`
`classicpagedependencies` | `Page items` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, DISTINCTCOUNT ( classicpagedependencies[DependencyKey] ) )`
`classicpagedependencies` | `Item type` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[DependencyType] ) ) )`
`classicpagedependencies` | `Item origin` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[Origin] ) ) )`
`classicpagedependencies` | `Item customized` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[CustomizedPageStatus] ) ) )`
`classicpagedependencies` | `Item read state` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[ReadState] ) ) )`
`classicpagedependencies` | `Item used by` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), [Used by] ) )`
`classicpagedependencies` | `Item ID` | `IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[DependencyKey] ) ) )`
`classicdependencies` | `Shared dependencies` | `COUNTROWS ( FILTER ( classicdependencies, [Used by] >= 2 ) ) + 0`
`classicdependencies` | `Not read` | `COUNTROWS ( FILTER ( classicdependencies, classicdependencies[ReadState] <> "Complete" ) ) + 0`
`classicdependencyreferences` | `References` | `IF ( COUNTROWS ( classicdependencyreferences ) > 0, COUNTROWS ( classicdependencyreferences ) )`
`classicdependencyreferences` | `Total references` | `COUNTROWS ( classicdependencyreferences ) + 0`

`Used by` counts the listed pages that use a dependency whichever page the Page slicer selects: with one page selected, the Dependencies table lists that page's dependencies, and `Used by` still says how many of the listed pages use each. `Shared dependencies` follows it: with one page selected, it counts that page's dependencies that another listed page uses too.

`Used by` is blank for a dependency the slicers leave out, and 0 for a dependency that no listed page uses, such as the row of a listed page that no other listed page uses. A table lists a row while one of its measures has a value. Without the test on `classicdependencies`, `Used by` would have a value for every dependency, because it removes the filter of the Page slicer, and the Dependencies table would list every dependency of the run with one page selected. The test is on `classicdependencies` because the Page slicer reaches it through `classicpagedependencies`, the relationship that filters in both directions. A report without page analysis has no dependency, so `Used by` is blank and the table is empty.

`References` counts the references a row of the How it is referenced table stands for. The table groups its rows by what it shows, so two references written alike on one line, or by two dependencies with the same name, are one row with `References` 2. Like `Used by`, it first tests that the rows of its table are there, so it is blank for a reference the slicers leave out.

`Dependencies` counts every row, the listed pages included: each listed page is a row of the group `Page`, with its read state, so a listed page that was not read is in the table and in `Not read`. A listed page is not a row of its own page dependencies, so with one page selected it is not counted.

## 4. Values the slicers show

Column | Values
-------|-------
`DependencyGroup` | The ten groups of `classicdependencygroups`, ordered by `SortOrder` (set "Sort by column" on `DependencyGroup`)
`Origin` | `Page`, `Site`, `SharePoint`, `External`
`ReadState` | `Complete`, `Missing`, `Denied`, `TooLarge`, `Failed`, `NotRequested`
`AppliesThrough` | `Page`, `Page layout`, `Master page`, `List or library`, `Web`, `Site collection`

## 5. The two tabs

The feature provides two tabs following the ASPX tab, reflecting two distinct workflows: breaking down one listed page, and inspecting one shared dependency across all listed pages. Neither tab shares filters with the older Classic tabs.

### 5.1 Tab 1: Page dependencies (preview)

Title: **Page dependencies (preview)** (directly after ASPX). Single-page SPOM composition perspective.

Area | Visual | Title | Fields and settings
-----|--------|-------|--------------------
Top left | Text box | | Title, subtitle and instruction to select one page and copy any Dependency ID for Tab 2
Top right | Card | Page type | `[Selected page type]`
Top right | Card | Page read state | `[Selected page read state]`
Top right | Card | Dependencies | `[Dependencies]`
Top right | Card | Shared dependencies | `[Shared dependencies]`, subtitle "Used by 2+ listed pages"
Top right | Card | Not read | `[Not read]`
Top | Slicer, searchable drop-down (single select) | Page (select one) | `classicdependencypages[PageDisplay]`, `singleSelect: true`, `strictSingleSelect: true`
Top | Slicer, drop-down | Group | `classicdependencygroups[DependencyGroup]`, in the order of `SortOrder`
Top | Slicer, drop-down | Comes from | `classicdependencies[Origin]`. Selected by default: every value except `SharePoint`
Top | Slicer, drop-down | Read state | `classicdependencies[ReadState]`
Main (full width) | Matrix (stepped layout) | Page composition | Rows (3 non-ragged levels): `classicpagedependencies[AppliesThrough]` (SPOM order, expanded), `classicdependencygroups[DependencyGroup]` (`SortOrder`, expanded), `classicdependencies[TreeItem]` (leaf, no `+` icon). Values: `[Page items]` as "Count", `[Item type]` as "Type", `[Item origin]` as "Comes from", `[Item customized]` as "Customized", `[Item read state]` as "Read state", `[Item used by]` as "Used by", `[Item ID]` as "Dependency ID"

### 5.2 Tab 2: Dependency details (preview)

Title: **Dependency details (preview)** (directly after Page dependencies). Single-dependency impact & reference perspective.

Area | Visual | Title | Fields and settings
-----|--------|-------|--------------------
Top left | Text box | | Title, subtitle and instruction to paste a Dependency ID from Page dependencies or search by name
Top right | Card | Listed pages | `[Listed pages]`
Top right | Card | Dependencies | `[Dependencies]`
Top right | Card | Pages using it | `[Pages using]`
Top right | Card | Total references | `[Total references]`
Top | Slicer, searchable drop-down | Dependency ID (paste from Page dependencies) | `classicdependencies[DependencyKey]`, `selfFilterEnabled: true`
Top | Slicer, searchable drop-down | Name (search) | `classicdependencies[DisplayName]`, `selfFilterEnabled: true`
Top | Slicer, drop-down | Group | `classicdependencygroups[DependencyGroup]`, in the order of `SortOrder`
Top | Slicer, drop-down | Comes from | `classicdependencies[Origin]` (all values included by default so pasted SharePoint IDs are always visible)
Upper (full width) | Table | Dependency details | `DisplayName` as "Name", `DependencyGroup` as "Group", `DependencyType` as "Type", `TypeDetail` as "Type detail", `Origin` as "Comes from", `CustomizedPageStatus` as "Customized", `ReadState` as "Read state", `DependencyUrl` as "URL" (`WebUrl`), `WhereItLives` as "Where it lives", `DependencyKey` as "Dependency ID", `[Used by]` as "Used by (of your listed pages)". Sorted by the last column, largest first
Bottom left | Table | Pages that use it | `classicdependencypages[PageDisplay]` as "Page URL", `classicdependencypages[PageType]` as "Page type", `classicpagedependencies[AppliesThrough]` as "Applies through", `classicpagedependencies[Depth]` as "Depth"
Bottom right | Table | How it is referenced | `classicdependencyreferences[FromName]` as "From", `[FoundIn]` as "Found in", `[Attribute]` as "Attribute", `[ReferenceAsWritten]` as "Reference as written", `[Line]` as "Line", `[References]` as "References"

Both tabs state facts only. No title, column name or value on either tab says whether a page or dependency is fit for anything.
