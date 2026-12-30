# classicdependencyrun.csv file details

## Summary

This csv file contains one row that describes the run behind the **Page dependencies (preview)** tab of the Classic report: which collection the rows come from, the versions that read and analyzed the listed pages, and when the pages were collected.

Every Classic report writes this file. When the assessment did not run `PageAnalysis`, the file holds its header and no rows.

## Columns

Column|Description
------|-----------
ScanId | Id of the assessment
SnapshotId | Id of the stored snapshot the rows were analyzed from. The assessment keeps what collection read, so the same snapshot can be analyzed again without reading SharePoint
InputVersion | Version of what collection reads
AnalysisVersion | Version of the analysis that produced the rows
PatternVersion | Version of the reference patterns: where in markup, fields and properties one dependency can name another
RulePackVersion | Reserved for a later release. Empty
ToolVersion | Version of the assessment tool that analyzed the snapshot
CollectedAtUtc | When collection started, in UTC: the time it read the page list. Written as `MM/dd/yyyy HH:mm:ss`
ListedPages | Number of pages in the page list
