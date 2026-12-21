# Page dependencies tab: model sheet and tab sheet

This sheet describes the **Page dependencies (preview)** tab of the Classic report as the template holds it: the tables, column types, relationships and measures of the model (section 1 to 4), and each visual of the tab with its fields (section 5). The tab is part of the existing `ClassicAssessmentReport` template; no other tab changes, and the tabs after the ASPX tab move one position to the right. The CSV files are described for users in `docs/classic/csv-classicdependency*.md` and `docs/classic/csv-classicpagedependencies.md`.

The tab was written into the template from this sheet, in the format of the ASPX tab: the model (`DataModelSchema`), the layout (`Report/Layout`) and the model diagram (`DiagramLayout`) of `ClassicAssessmentReport.pbit`, with the document properties left empty. Both copies are the same file: `src/PnP.Scanning/Reports/Classic/ClassicAssessmentReport.pbit` and `src/PnP.Scanning/PnP.Scanning.Core/Scanners/Classic/ClassicAssessmentReport.pbit`. `PbitRewriteTests` checks the tables, relationships, measures and visuals against this sheet.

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
- `classicdependencies` adds one column in its query, `WhereItLives`: the levels `SiteUrl`, `WebUrl`, `Location`, `Item` and `Part` that apply, joined with ` > `. The Dependencies table shows it, so two dependencies with the same name, stored in different webs or libraries, stay two rows.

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
`classicdependencies` | `Dependencies` | `COUNTROWS ( classicdependencies ) + 0`
`classicpagedependencies` | `Used by` | `IF ( COUNTROWS ( classicdependencies ) > 0, CALCULATE ( DISTINCTCOUNT ( classicpagedependencies[PageKey] ), REMOVEFILTERS ( classicdependencypages ) ) + 0 )`
`classicdependencies` | `Shared dependencies` | `COUNTROWS ( FILTER ( classicdependencies, [Used by] >= 2 ) ) + 0`
`classicdependencies` | `Not read` | `COUNTROWS ( FILTER ( classicdependencies, classicdependencies[ReadState] <> "Complete" ) ) + 0`
`classicdependencyreferences` | `References` | `IF ( COUNTROWS ( classicdependencyreferences ) > 0, COUNTROWS ( classicdependencyreferences ) )`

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

## 5. The tab

Title: **Page dependencies (preview)**. It follows the ASPX tab. The tab has no filter shared with the other tabs: the new tables are not joined to the older Classic tables.

Area | Visual | Title | Fields and settings
-----|--------|-------|--------------------
Top left | Text box | | The title, then "Everything your listed pages are built from, and everything on the site that applies to them." and "Filled when the assessment ran the PageAnalysis component. Every count is of your listed pages."
Top right | Card | Listed pages | `[Listed pages]`
Top right | Card | Dependencies | `[Dependencies]`
Top right | Card | Shared dependencies | `[Shared dependencies]`, with the subtitle "Used by two or more listed pages"
Top right | Card | Not read | `[Not read]`
Top | Slicer, drop-down | Page | `classicdependencypages[PageUrl]`
Top | Slicer, drop-down | Group | `classicdependencygroups[DependencyGroup]`, in the order of `SortOrder`
Top | Slicer, drop-down | Comes from | `classicdependencies[Origin]`. Selected by default: every value except `SharePoint` (all selected, `SharePoint` cleared)
Top | Slicer, drop-down | Read state | `classicdependencies[ReadState]`
Left | Hierarchy slicer | Where it lives | `classicdependencies[SiteUrl]` as "Site collection", `[WebUrl]` as "Web", `[Location]`, `[Item]`, `[Part]`
Centre | Table | Dependencies | `DisplayName` as "Name", `DependencyGroup` as "Group", `DependencyType` as "Type", `TypeDetail` as "Type detail", `Origin` as "Comes from", `CustomizedPageStatus` as "Customized", `ReadState` as "Read state", `WhereItLives` as "Where it lives", `[Used by]` as "Used by (of your listed pages)". Sorted by the last column, largest first
Bottom left | Table | Pages that use it | `classicdependencypages[PageUrl]` as "Page URL", `classicpagedependencies[AppliesThrough]` as "Applies through", `classicpagedependencies[Depth]` as "Depth"
Bottom right | Table | How it is referenced | `classicdependencyreferences[FromName]` as "From", `[FoundIn]` as "Found in", `[Attribute]` as "Attribute", `[ReferenceAsWritten]` as "Reference as written", `[Line]` as "Line", `[References]` as "References"

The tab has two entry points into the same Dependencies table. The hierarchy slicer answers "what is stored here and which pages use it"; the Page slicer answers "what does this page depend on". Selecting a row of the Dependencies table filters the two tables below it.

The tab states facts only. No title, column name or value on it says whether a page or dependency is fit for anything.
