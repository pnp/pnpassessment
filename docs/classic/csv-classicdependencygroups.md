# classicdependencygroups.csv file details

## Summary

This csv file lists the groups of dependencies, with the order in which the **Page dependencies (preview)** tab of the Classic report shows them and a one-line description of each. Every dependency in [classicdependencies.csv](csv-classicdependencies.md) belongs to one group.

Every Classic report writes this file. When the assessment did not run `PageAnalysis`, the file holds its header and no rows.

## Columns

Column|Description
------|-----------
DependencyGroup | Name of the group
SortOrder | Position of the group in the tab, from 1
Description | What the group holds

## Groups

SortOrder | DependencyGroup | Description
----------|-----------------|------------
1 | Page | The listed pages themselves.
2 | Web parts | Web parts and web part zones of the pages, their page layouts and master pages.
3 | Lists and views | Lists and libraries that the pages show or are stored in, with their views and content types.
4 | Columns | Columns that a page, its page layout or a web part names.
5 | Web settings and navigation | The webs and site collections that hold the pages, their settings and navigation menus.
6 | Server controls | Page handlers, assemblies and user controls that the markup names.
7 | Master pages and page layouts | Master pages and page layouts that the pages use.
8 | Page content and files | HTML content of the pages, and the files and links that the pages and their parts name.
9 | Features | Features activated on the webs and site collections that hold the pages.
10 | Custom actions | User custom actions of the webs, site collections and lists that hold or show the pages.
