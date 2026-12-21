# classicdependencyreferences.csv file details

## Summary

This csv file contains one row per reference: each time one dependency names another, as it is written in the source. A dependency named twice has two references, also when both are written alike on one line. It is one of the files of the **Page dependencies (preview)** tab of the Classic report, where it fills the "How it is referenced" table.

Every Classic report writes this file. When the assessment did not run `PageAnalysis`, the file holds its header and no rows.

A setting of a web or site collection can apply to a page without the page naming it. Those references are found in `Stored in` and `Web setting`.

## Columns

Column|Description
------|-----------
ScanId | Id of the assessment
ReferenceKey | Key of the reference. The same reference gets the same key in every assessment
FromKey | Key of the dependency that holds the reference, a row of [classicdependencies.csv](csv-classicdependencies.md)
ToKey | Key of the dependency it names, a row of [classicdependencies.csv](csv-classicdependencies.md)
FoundIn | Where the reference was found. See [Found in](#found-in)
Attribute | The attribute, field or property that holds the reference. Empty when SharePoint itself gave the reference
ReferenceAsWritten | The reference as it stands in the source
Line | The line in the markup, counted from 1. Empty when the reference is not in markup
FromName | Display name of the dependency that holds the reference
ToName | Display name of the dependency it names

## Found in

Value | Where the reference was found
------|------------------------------
`Page directive` | An attribute of a directive at the top of the markup, such as the master page or the class a page inherits from
`Control attribute` | An attribute of a server control in the markup
`HTML attribute` | An attribute of an HTML tag in the markup
`Page field` | A field of the page's list item
`Web parts of the page` | The web parts SharePoint stores for the page
`Web part property` | A property of a web part
`Web setting` | A setting of a web or site collection, and the features and custom actions they hold
`Custom action` | A property of a custom action
`List schema` | The views, content types and custom actions of a list, and the properties of its views, columns and content types
`Stored in` | From a page to the library, web and site collection that store it, and from a web to its site collection
