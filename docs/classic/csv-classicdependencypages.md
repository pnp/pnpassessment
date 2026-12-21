# classicdependencypages.csv file details

## Summary

This csv file contains one row per listed page: each page of the page list given to the `PageAnalysis` component. It is one of the files of the **Page dependencies (preview)** tab of the Classic report, which shows what each listed page depends on, where each dependency lives and how many of the listed pages use it.

Every Classic report writes this file. When the assessment did not run `PageAnalysis`, the file holds its header and no rows.

A listed page that could not be read keeps its row, with a `ReadState` other than `Complete`. When SharePoint gave no page, `SiteUrl` and `WebUrl` hold `–`.

## Columns

Column|Description
------|-----------
ScanId | Id of the assessment
PageKey | Key of the listed page. The page is also a row of [classicdependencies.csv](csv-classicdependencies.md) with this key, and [classicpagedependencies.csv](csv-classicpagedependencies.md) uses it to list what the page depends on
SiteUrl | Fully qualified site collection URL, or `–` when the page was not read
WebUrl | Relative URL of the web that holds the page, or `–` when the page was not read
PageUrl | Server-relative URL of the listed page
PageType | The page type: `WikiPage`, `WebPartPage`, `PublishingPage`, `ModernPage` or `ASPXPage`. Empty when SharePoint gave no page
ReadState | How far the page was read. See [Read states](#read-states)
DependencyCount | Number of dependencies the page reaches: its rows in [classicpagedependencies.csv](csv-classicpagedependencies.md)

## Read states

Value | Meaning
------|--------
`Complete` | The page was read completely
`Missing` | The page does not exist
`Denied` | The account running the assessment may not read the page, or SharePoint refused to give its web parts
`TooLarge` | The page file is over 4 MiB, or the page reaches more dependencies than the limit per page (2,000), so its dependencies are not listed in full
`Failed` | The read of the page or of its web parts failed for another reason

A page that was read in part keeps what was read:

- When the page file was read and its web parts were not, the page is `Denied` or `Failed`, and `DependencyCount` counts what the page file and its fields name. Its web parts are not listed.
- When the page file is over 4 MiB, the page is `TooLarge`. Its text is not read, so `DependencyCount` counts where the page is stored and what its fields name.

The page type is the one the `PageType` column of [classicpages.csv](csv-classicpages.md) gives the page: the type its page handler names. When the page file was not read, or its page handler names none of these types, the page type comes from the page's list item, or for a page without one from the template SharePoint created it from.

A page list holds up to 100 pages.
