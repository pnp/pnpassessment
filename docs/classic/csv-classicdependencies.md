# classicdependencies.csv file details

## Summary

This csv file contains one row per dependency of the listed pages: everything the pages are built from, and everything on the site collection and web that applies to them. A dependency is one row however many listed pages use it; [classicpagedependencies.csv](csv-classicpagedependencies.md) says which pages use it. The listed pages themselves are rows of the group `Page`, so that their parts have a dependency to belong to. It is one of the files of the **Page dependencies (preview)** tab of the Classic report.

Every Classic report writes this file. When the assessment did not run `PageAnalysis`, the file holds its header and no rows.

The file holds facts only: what a dependency is, where it lives and how far it was read. It holds no markup, script, property values or column content; those stay in the assessment's stored snapshot. Anything that could not be read keeps its row with a `ReadState` other than `Complete`.

## Columns

Column|Description
------|-----------
ScanId | Id of the assessment
DependencyKey | Key of the dependency. [classicpagedependencies.csv](csv-classicpagedependencies.md) and [classicdependencyreferences.csv](csv-classicdependencyreferences.md) use it
DependencyGroup | The group of the dependency, as [classicdependencygroups.csv](csv-classicdependencygroups.md) lists them
DependencyType | The type of the dependency. See [Types](#types)
TypeDetail | More about the type, such as the page type, the web part type or the type of file. See [Types](#types)
Origin | Where the dependency comes from. See [Origin](#origin)
ContainerKey | Key of the dependency that stores this one, such as the page that holds a web part or the list that holds a view. Empty when there is none
Name | The path, address or internal name of the dependency
DisplayName | The title a person would recognise, such as the file name or the title of a web part
ReadState | How far the dependency was read. See [Read states](#read-states)
CustomizedPageStatus | SharePoint's own customization status of a file (`None`, `Uncustomized` or `Customized`), when SharePoint gave one
Length | Length in bytes of a file that was read
SourceSha256 | SHA-256 of a file that was read
SiteUrl | Where it lives, level 1: the fully qualified site collection URL. See [Where it lives](#where-it-lives)
WebUrl | Where it lives, level 2: the relative URL of the web
Location | Where it lives, level 3: the list or library, or a fixed entry
Item | Where it lives, level 4: the file with its folder path, or the column, view, feature, custom action or setting
Part | Where it lives, level 5: a part inside an item, such as a web part zone, web part or control
Url | Canonical clickable HTTP(S) URL for the dependency (direct file, page, site, web, list, view, or SharePoint settings URL with RFC-3986 path escaping), or empty when the dependency has no navigable URL (such as SharePoint platform files, page handlers or assemblies)

## Types

DependencyType | DependencyGroup | TypeDetail holds
---------------|-----------------|-----------------
`Page` | Page | The page type
`Master page` | Master pages and page layouts |
`Page layout` | Master pages and page layouts |
`User control` | Server controls |
`Page handler` | Server controls | The class name
`Assembly` | Server controls |
`Web part zone` | Web parts |
`Web part` | Web parts | The short web part type. Only the web parts SharePoint stores for the page are rows of this type
`HTML content` | Page content and files | Where the content is held: `Page body`, or the web part that holds it
`File` | Page content and files | `Script`, `Style sheet`, `Image`, `XSL` or `Other`
`Link` | Page content and files |
`List or library` | Lists and views | The list template
`List view` | Lists and views |
`Content type` | Lists and views |
`Column` | Columns | The column type
`Web` | Web settings and navigation | The web template
`Site collection` | Web settings and navigation |
`Web setting` | Web settings and navigation | The name of the setting
`Navigation menu` | Web settings and navigation |
`Feature` | Features | `Web` or `Site collection`: where the feature is activated
`Custom action` | Custom actions | The location of the custom action

A wiki page's text blocks and the images and embedded frames in its wiki content are not web parts here. The `WebPartCount` of [classicpages.csv](csv-classicpages.md) counts them as parts of the page; this file lists the wiki content as `HTML content` and the files it names as `File`.

## Origin

Value | Meaning
------|--------
`Page` | Held inside a listed page: its web parts, web part zones and HTML content
`Site` | Stored in the customer's site collections: files, lists, webs and their settings
`SharePoint` | Part of SharePoint itself, such as files under `_layouts` and the code that pages run on. Recorded, not read
`External` | On another host. Recorded, not read

## Read states

Value | Meaning
------|--------
`Complete` | Read completely
`Missing` | It does not exist at the address it is named by
`Denied` | The account running the assessment may not read it
`TooLarge` | A file over the size limit of 4 MiB. Nothing is read in part
`Failed` | The read failed for another reason
`NotRequested` | Recorded but not read on purpose: SharePoint's own files, other hosts, and pages that a listed page links to

## Where it lives

Each dependency sits where it is stored, not under the page that reached it, as five levels: `SiteUrl`, `WebUrl`, `Location`, `Item` and `Part`. A level that does not apply holds `–`; no level is empty.

`Location` holds the title of a list or library, or one of these fixed entries:

Value | Holds
------|------
`Web settings` | The settings of a web
`Features` | The features of a web or site collection
`Custom actions` | The custom actions of a web or site collection. A custom action of a list sits under the list
`Navigation` | The navigation menus of a web
`SharePoint` | Files and code that are part of SharePoint itself
`Other hosts` | Everything on another host

Where it lives names one dependency. When two things held in one dependency would have the same `Item` or `Part`, such as two web parts of a page with the same title, each adds its id or internal name in brackets, for example `Content Editor (6f1c2b9e-0c4d-4b8a-9e51-2a7d3c4b5e6f)`. `DisplayName` keeps the name as it is.

A file of another site collection than the listed pages' sits in the site collection SharePoint gives for it. A file that was not read sits in the site collection of a listed page whose URL it starts with, else `SiteUrl` holds `–`.
