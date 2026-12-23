# classicpagedependencies.csv file details

## Summary

This csv file contains one row per listed page and dependency it reaches: what each listed page depends on, directly or through other dependencies. It joins [classicdependencypages.csv](csv-classicdependencypages.md) to [classicdependencies.csv](csv-classicdependencies.md), so the number of listed pages that use a dependency is the number of its rows here. It is one of the files of the dedicated `PageDependenciesReport.pbit` Power BI report (`report --mode PageAnalysis`), where it builds the **Page dependencies (preview)** composition tree and fills the "Pages that use it" table.

## Columns

Column|Description
------|-----------
ScanId | Id of the assessment
PageKey | Key of the listed page, a row of [classicdependencypages.csv](csv-classicdependencypages.md)
DependencyKey | Key of the dependency, a row of [classicdependencies.csv](csv-classicdependencies.md)
Depth | Number of references on the shortest path from the page to the dependency. A dependency the page names itself has depth 1
AppliesThrough | How the dependency reaches the page. See [Applies through](#applies-through)
ParentKey | Key of the parent dependency on the shortest path from the page within the originating assessment (`PageKey` at depth 1), preserving per-run hierarchy provenance across compounded reports

## Applies through

`Page` when the page owns the whole path. Otherwise the type of the first shared dependency on the shortest path from the page:

Value | The dependency reaches the page through
------|----------------------------------------
`Page` | The page itself
`Page layout` | The page layout of the page
`Master page` | A master page
`List or library` | A list or library, such as the library that stores the page or a list a web part shows
`Web` | The web that holds the page
`Site collection` | The site collection that holds the page
