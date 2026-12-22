using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using PnP.Scanning.Core.PageDependencies;
using PnP.Scanning.Core.Services;
using Xunit;

namespace PnP.Scanning.Core.Tests.Storage
{
    /// <summary>
    /// Verifies the shipped Power BI template schema and the <c>.pbit</c> data-location rewrite
    /// (<see cref="ReportManager.RewriteDataLocationsInPbit"/>). The rewrite is what makes the
    /// generated report point at the freshly exported CSVs instead of the hard-coded authoring
    /// directory the template was created against. Visual rendering remains a manual Power BI check;
    /// schema contracts and path/delimiter rewriting are exercised here.
    /// </summary>
    public class PbitRewriteTests
    {
        // The literal directory prefix the Classic template references at authoring time, exactly as
        // passed by ReportManager.CreatePowerBiReportAsync. Inside the DataModelSchema's JSON-escaped M
        // code the backslashes are doubled, so the runtime string value carries doubled backslashes too.
        private const string OldLocation =
            "q:\\\\github\\\\pnpassessment\\\\src\\\\PnP.Scanning\\\\Reports\\\\Classic\\\\";

        [Fact]
        public void ClassicTemplate_PropertiesValue_IsText()
        {
            const string resourceName = "PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit";
            using var pbit = typeof(ReportManager).Assembly.GetManifestResourceStream(resourceName);
            pbit.Should().NotBeNull();

            var schema = ReadDataModelSchema(pbit);
            using var document = JsonDocument.Parse(schema);
            var tables = document.RootElement.GetProperty("model").GetProperty("tables");
            var properties = tables.EnumerateArray()
                .Single(table => table.GetProperty("name").GetString() == "properties");
            var value = properties.GetProperty("columns")
                .EnumerateArray()
                .Single(column => column.GetProperty("name").GetString() == "Value");

            value.GetProperty("dataType").GetString().Should().Be("string");
            value.TryGetProperty("formatString", out _).Should().BeFalse();

            var expression = string.Join(
                "\n",
                properties.GetProperty("partitions")[0]
                    .GetProperty("source")
                    .GetProperty("expression")
                    .EnumerateArray()
                    .Select(line => line.GetString()));
            expression.Should().Contain("{\"Value\", type text}");
            expression.Should().NotContain("{\"Value\", type logical}");
        }

        [Fact]
        public void ClassicTemplate_UsesInvariantCsvImportCulture()
        {
            using var document = ReadEmbeddedClassicTemplate();

            // ReportManager exports CSV values using InvariantCulture (MM/dd/yyyy dates).
            document.RootElement.GetProperty("model")
                .GetProperty("sourceQueryCulture")
                .GetString()
                .Should()
                .Be("en-US");
        }

        [Theory]
        [InlineData("scans", "StartDate")]
        [InlineData("scans", "EndDate")]
        [InlineData("sitecollections", "StartDate")]
        [InlineData("sitecollections", "EndDate")]
        [InlineData("history", "EventDate")]
        [InlineData("webs", "StartDate")]
        [InlineData("webs", "EndDate")]
        [InlineData("classicpages", "ModifiedAt")]
        [InlineData("classiclists", "LastModifiedAt")]
        [InlineData("workflows", "LastSubscriptionEdit")]
        [InlineData("workflows", "LastDefinitionEdit")]
        [InlineData("classicinfopath", "LastItemUserModifiedDate")]
        [InlineData("classicwebsummaries", "LastItemUserModifiedDate")]
        [InlineData("classicsitesummaries", "LastItemUserModifiedDate")]
        [InlineData("classicdependencyrun", "CollectedAtUtc")]
        public void ClassicTemplate_StandardDateColumns_ParseWithExplicitCulture(string tableName, string columnName)
        {
            using var document = ReadEmbeddedClassicTemplate();
            var table = GetClassicTable(document, tableName);
            var column = table.GetProperty("columns")
                .EnumerateArray()
                .Single(value => value.GetProperty("name").GetString() == columnName);

            column.GetProperty("dataType").GetString().Should().Be("dateTime");

            // Assert the culture on the actual conversion, not just elsewhere in the query/model.
            var conversion = GetQueryLines(table)
                .Single(line => line.Contains($"{{\"{columnName}\", type datetime}}", StringComparison.Ordinal));
            conversion.Should().Contain("Table.TransformColumnTypes(");
            conversion.TrimEnd().TrimEnd(',').Should().EndWith(", \"en-US\")");
        }

        [Fact]
        public void ClassicTemplate_ClassicPages_PreservesQuotedLineBreaks()
        {
            using var document = ReadEmbeddedClassicTemplate();
            var source = GetQueryLines(GetClassicTable(document, "classicpages"))
                .Single(line => line.Contains("Csv.Document(", StringComparison.Ordinal));

            source.Should().MatchRegex(@"QuoteStyle\s*=\s*QuoteStyle\.Csv");
            source.Should().NotContain("QuoteStyle.None");
        }

        [Fact]
        public void ClassicTemplate_AuthoringCopy_MatchesEmbeddedSchema()
        {
            const string resourceName = "PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit";
            using var embedded = typeof(ReportManager).Assembly.GetManifestResourceStream(resourceName);
            embedded.Should().NotBeNull();
            var authoringCopy = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ClassicAssessmentReport.pbit");

            File.Exists(authoringCopy).Should().BeTrue();
            ReadDataModelSchema(authoringCopy).Should().Be(ReadDataModelSchema(embedded));
        }

        /// <summary>Both shipped Classic templates use the supported page CSV independently of the retired projection.</summary>
        [Fact]
        public void ClassicTemplates_UseSupportedPageCsv()
        {
            const string resourceName = "PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit";
            using Stream embedded = typeof(ReportManager).Assembly.GetManifestResourceStream(resourceName);
            embedded.Should().NotBeNull();
            string authoringCopy = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ClassicAssessmentReport.pbit");
            string[] schemas = { ReadDataModelSchema(embedded), ReadDataModelSchema(authoringCopy) };
            foreach (string schema in schemas)
            {
                schema.Should()
                    .Contain("classicpages.csv")
                    .And.NotContain("classicaspx.csv")
                    .And.NotContain("classicaspxsummary.json");
            }
        }

        /// <summary>The ASPX tab reads the physical inventory as UTF-8, keeps quoted line breaks and decodes the null token.</summary>
        [Fact]
        public void ClassicTemplate_Aspx_ReadsPhysicalInventoryCsv()
        {
            using var document = ReadEmbeddedClassicTemplate();
            var lines = GetQueryLines(GetClassicTable(document, "aspx")).ToArray();
            var source = lines.Single(line => line.Contains("Csv.Document(", StringComparison.Ordinal));

            source.Should().Contain("aspx.csv").And.Contain("Encoding=65001");
            source.Should().MatchRegex(@"QuoteStyle\s*=\s*QuoteStyle\.Csv");
            lines.Any(line => line.Contains("\"\\N\",null", StringComparison.Ordinal)).Should().BeTrue();
        }

        /// <summary>The Pages tab reads the audit usage counts from the supported page CSV as whole numbers.</summary>
        [Theory]
        [InlineData("AuditViewsCount")]
        [InlineData("AuditUniqueUsers")]
        public void ClassicTemplate_ClassicPages_LoadsAuditUsage(string columnName)
        {
            using var document = ReadEmbeddedClassicTemplate();
            var table = GetClassicTable(document, "classicpages");
            var column = table.GetProperty("columns")
                .EnumerateArray()
                .Single(value => value.GetProperty("name").GetString() == columnName);

            column.GetProperty("dataType").GetString().Should().Be("int64");
            GetQueryLines(table)
                .Any(line => line.Contains($"{{\"{columnName}\", Int64.Type}}", StringComparison.Ordinal))
                .Should()
                .BeTrue();
        }

        /// <summary>An empty date in a classic CSV becomes a blank before the date conversion.</summary>
        [Theory]
        [InlineData("classicpages", "ModifiedAt")]
        [InlineData("classiclists", "LastModifiedAt")]
        [InlineData("workflows", "LastSubscriptionEdit")]
        [InlineData("workflows", "LastDefinitionEdit")]
        [InlineData("classicinfopath", "LastItemUserModifiedDate")]
        [InlineData("classicwebsummaries", "LastItemUserModifiedDate")]
        [InlineData("classicsitesummaries", "LastItemUserModifiedDate")]
        [InlineData("classicdependencyrun", "CollectedAtUtc")]
        public void ClassicTemplate_DateColumns_ReadEmptyValueAsBlank(string tableName, string columnName)
        {
            using var document = ReadEmbeddedClassicTemplate();
            var lines = GetQueryLines(GetClassicTable(document, tableName)).ToArray();
            var blanks = Array.FindIndex(
                lines,
                line => line.Contains("Table.ReplaceValue(", StringComparison.Ordinal) &&
                        line.Contains("\"\",null", StringComparison.Ordinal) &&
                        line.Contains($"\"{columnName}\"", StringComparison.Ordinal));
            var conversion = Array.FindIndex(
                lines,
                line => line.Contains($"{{\"{columnName}\", type datetime}}", StringComparison.Ordinal));

            blanks.Should().NotBe(-1);
            conversion.Should().BeGreaterThan(blanks);
        }

        /// <summary>Every date/time column of the model receives its values from a date conversion in the table's query.</summary>
        [Fact]
        public void ClassicTemplate_AllDateColumns_AreConvertedInTheirQuery()
        {
            using var document = ReadEmbeddedClassicTemplate();
            var loadedAsText = new List<string>();

            foreach (var table in document.RootElement.GetProperty("model").GetProperty("tables").EnumerateArray())
            {
                if (!table.TryGetProperty("partitions", out var partitions) ||
                    !partitions[0].GetProperty("source").TryGetProperty("expression", out var expression) ||
                    expression.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var query = string.Join("\n", expression.EnumerateArray().Select(line => line.GetString()));
                foreach (var column in table.GetProperty("columns").EnumerateArray())
                {
                    if (column.TryGetProperty("type", out _) ||
                        !column.TryGetProperty("dataType", out var dataType) ||
                        dataType.GetString() != "dateTime")
                    {
                        continue;
                    }

                    var source = column.GetProperty("sourceColumn").GetString();
                    if (!query.Contains($"{{\"{source}\", type datetime}}", StringComparison.Ordinal))
                    {
                        loadedAsText.Add($"{table.GetProperty("name").GetString()}.{source}");
                    }
                }
            }

            loadedAsText.Should().BeEmpty();
        }

        /// <summary>The report has an ASPX tab, and its Pages table shows audit usage in place of the remediation code.</summary>
        [Fact]
        public void ClassicTemplate_Layout_HasAspxTabAndPagesAuditColumns()
        {
            ReadEmbeddedClassicTabVisuals("ASPX").Should().Contain("aspx.AspxCategory");
            ReadEmbeddedClassicTabVisuals("Pages").Should()
                .Contain("classicpages.AuditViewsCount")
                .And.Contain("classicpages.AuditUniqueUsers")
                .And.Contain("MC1464926")
                .And.NotContain("RemediationCode");
        }

        /// <summary>
        /// The ASPX table tells how SharePoint serves each file: a download for NoExecute true and rendered for every other
        /// file, an empty NoExecute included. The customization status stays in the CSV.
        /// </summary>
        [Fact]
        public void ClassicTemplate_Layout_AspxTableShowsServedAs()
        {
            using var document = ReadEmbeddedClassicTemplate();
            var served = GetQueryLines(GetClassicTable(document, "aspx"))
                .Single(line => line.Contains("\"ServedAs\"", StringComparison.Ordinal));

            served.Should()
                .Contain("each if [NoExecute] = true then \"Download\" else \"Render\",")
                .And.NotContain("May render")
                .And.NotContain("Unknown");
            ReadEmbeddedClassicTabVisuals("ASPX").Should()
                .Contain("aspx.ServedAs")
                .And.NotContain("aspx.NoExecute")
                .And.NotContain("CustomizedPageStatus");
        }

        /// <summary>
        /// Every file of the Page dependencies tab is a table named like the file, read from the authoring folder as
        /// UTF-8 with quoted values, with the columns of its rows in their order. The Dependencies table adds the
        /// column WhereItLives, which joins the levels of where a dependency lives.
        /// </summary>
        [Fact]
        public void ClassicTemplate_PageDependencies_ReadsEveryFileAsUtf8Csv()
        {
            using var document = ReadEmbeddedClassicTemplate();

            foreach (var (file, row) in DependencyTables.Files)
            {
                var columns = row.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .OrderBy(property => property.MetadataToken)
                    .Select(property => property.Name)
                    .ToArray();
                var table = GetClassicTable(document, Path.GetFileNameWithoutExtension(file));
                var source = GetQueryLines(table).Single(line => line.Contains("Csv.Document(", StringComparison.Ordinal));

                source.Should()
                    .Contain("q:\\github\\pnpassessment\\src\\PnP.Scanning\\Reports\\Classic\\" + file + "\"")
                    .And.Contain("Delimiter=\",\"")
                    .And.Contain($"Columns={columns.Length},")
                    .And.Contain("Encoding=65001");
                source.Should().MatchRegex(@"QuoteStyle\s*=\s*QuoteStyle\.Csv");

                var expected = file == DependencyTables.DependenciesFile
                    ? columns.Concat(new[] { "WhereItLives", "TreeItem", "DependencyUrl" })
                    : file == DependencyTables.PageDependenciesFile
                        ? columns.Append("AppliesThroughOrder")
                        : file == DependencyTables.PagesFile
                            ? columns.Append("PageDisplay")
                            : columns;
                table.GetProperty("columns").EnumerateArray()
                    .Select(column => column.GetProperty("sourceColumn").GetString())
                    .Should()
                    .Equal(expected);
                if (file == DependencyTables.DependenciesFile)
                {
                    var depCols = table.GetProperty("columns").EnumerateArray().ToArray();
                    depCols.Single(column => column.GetProperty("name").GetString() == "TreeItem")
                        .GetProperty("isHidden").GetBoolean().Should().BeTrue();
                    depCols.Single(column => column.GetProperty("name").GetString() == "DependencyUrl")
                        .GetProperty("dataCategory").GetString().Should().Be("WebUrl");
                    var depQuery = string.Join("\n", GetQueryLines(table));
                    depQuery.Should().Contain("Text.Upper([_BaseLabel])").And.Contain("Uri.EscapeDataString");
                }
                if (file == DependencyTables.PageDependenciesFile)
                {
                    var pdCols = table.GetProperty("columns").EnumerateArray().ToArray();
                    pdCols.Single(column => column.GetProperty("name").GetString() == "AppliesThrough")
                        .GetProperty("sortByColumn").GetString().Should().Be("AppliesThroughOrder");
                    pdCols.Single(column => column.GetProperty("name").GetString() == "AppliesThroughOrder")
                        .GetProperty("isHidden").GetBoolean().Should().BeTrue();
                }
            }
        }

        /// <summary>The number columns of the Page dependencies tables are whole numbers, and an empty value is a blank.</summary>
        [Theory]
        [InlineData("classicdependencypages", "DependencyCount")]
        [InlineData("classicdependencies", "Length")]
        [InlineData("classicdependencyreferences", "Line")]
        [InlineData("classicpagedependencies", "Depth")]
        [InlineData("classicdependencygroups", "SortOrder")]
        [InlineData("classicdependencyrun", "PatternVersion")]
        [InlineData("classicdependencyrun", "ListedPages")]
        [InlineData("classicdependencyfindings", "Line")]
        public void ClassicTemplate_PageDependencies_NumberColumnsAreWholeNumbers(string tableName, string columnName)
        {
            using var document = ReadEmbeddedClassicTemplate();
            var table = GetClassicTable(document, tableName);
            var lines = GetQueryLines(table).ToArray();
            var column = table.GetProperty("columns")
                .EnumerateArray()
                .Single(value => value.GetProperty("name").GetString() == columnName);

            column.GetProperty("dataType").GetString().Should().Be("int64");
            var blanks = Array.FindIndex(
                lines,
                line => line.Contains("Table.ReplaceValue(", StringComparison.Ordinal) &&
                        line.Contains("\"\",null", StringComparison.Ordinal) &&
                        line.Contains($"\"{columnName}\"", StringComparison.Ordinal));
            var conversion = Array.FindIndex(
                lines,
                line => line.Contains($"{{\"{columnName}\", Int64.Type}}", StringComparison.Ordinal));

            blanks.Should().NotBe(-1);
            conversion.Should().BeGreaterThan(blanks);
            lines[conversion].TrimEnd().TrimEnd(',').Should().EndWith(", \"en-US\")");
        }

        /// <summary>
        /// The Page dependencies tables are joined among themselves only. The page dependencies filter the dependencies,
        /// so the Page slicer filters the Dependencies table.
        /// </summary>
        [Fact]
        public void ClassicTemplate_PageDependencies_Relationships()
        {
            using var document = ReadEmbeddedClassicTemplate();
            var tables = DependencyTables.Files.Select(file => Path.GetFileNameWithoutExtension(file.File)).ToHashSet();
            var relationships = document.RootElement.GetProperty("model")
                .GetProperty("relationships")
                .EnumerateArray()
                .Select(relationship => new
                {
                    From = relationship.GetProperty("fromTable").GetString() + "[" +
                           relationship.GetProperty("fromColumn").GetString() + "]",
                    To = relationship.GetProperty("toTable").GetString() + "[" +
                         relationship.GetProperty("toColumn").GetString() + "]",
                    Both = relationship.TryGetProperty("crossFilteringBehavior", out var cross) &&
                           cross.GetString() == "bothDirections",
                    New = tables.Contains(relationship.GetProperty("fromTable").GetString()) ||
                          tables.Contains(relationship.GetProperty("toTable").GetString()),
                    Joined = tables.Contains(relationship.GetProperty("fromTable").GetString()) &&
                             tables.Contains(relationship.GetProperty("toTable").GetString()),
                })
                .Where(relationship => relationship.New)
                .ToArray();

            relationships.Select(relationship => (relationship.From, relationship.To, relationship.Both))
                .Should()
                .BeEquivalentTo(new[]
                {
                    ("classicpagedependencies[PageKey]", "classicdependencypages[PageKey]", false),
                    ("classicpagedependencies[DependencyKey]", "classicdependencies[DependencyKey]", true),
                    ("classicdependencies[DependencyGroup]", "classicdependencygroups[DependencyGroup]", false),
                    ("classicdependencyreferences[ToKey]", "classicdependencies[DependencyKey]", false),
                    ("classicdependencyfindings[DependencyKey]", "classicdependencies[DependencyKey]", false),
                    ("classicdependencyfindings[RuleId]", "classicdependencyrules[RuleId]", false),
                });
            relationships.Should().OnlyContain(relationship => relationship.Joined);
        }

        /// <summary>
        /// The measures of the tab count the listed pages and their dependencies. Used by counts the listed pages that use
        /// a dependency, also when one page is selected, and is blank for a dependency the slicers leave out. References
        /// counts the references a row of the references table stands for, so two references written alike on one line
        /// show 2. The measures of the cards are 0 rather than blank when nothing is counted.
        /// </summary>
        [Theory]
        [InlineData("classicdependencypages", "Listed pages", "COUNTROWS ( classicdependencypages ) + 0", "0")]
        [InlineData("classicdependencypages", "Selected page type", "COALESCE ( SELECTEDVALUE ( classicdependencypages[PageType] ), \"–\" )", null)]
        [InlineData("classicdependencypages", "Selected page read state", "COALESCE ( SELECTEDVALUE ( classicdependencypages[ReadState] ), \"–\" )", null)]
        [InlineData("classicdependencies", "Dependencies", "COUNTROWS ( classicdependencies ) + 0", "0")]
        [InlineData("classicdependencies", "Shared dependencies", "COUNTROWS ( FILTER ( classicdependencies, [Used by] >= 2 ) ) + 0", "0")]
        [InlineData("classicdependencies", "Not read", "COUNTROWS ( FILTER ( classicdependencies, classicdependencies[ReadState] <> \"Complete\" ) ) + 0", "0")]
        [InlineData("classicpagedependencies", "Used by", "IF ( COUNTROWS ( classicdependencies ) > 0, CALCULATE ( DISTINCTCOUNT ( classicpagedependencies[PageKey] ), REMOVEFILTERS ( classicdependencypages ), REMOVEFILTERS ( classicpagedependencies[AppliesThrough], classicpagedependencies[AppliesThroughOrder] ) ) + 0 )", "0")]
        [InlineData("classicpagedependencies", "Pages using", "DISTINCTCOUNT ( classicpagedependencies[PageKey] ) + 0", "0")]
        [InlineData("classicpagedependencies", "Page items", "IF ( COUNTROWS ( classicpagedependencies ) > 0, DISTINCTCOUNT ( classicpagedependencies[DependencyKey] ) )", "0")]
        [InlineData("classicpagedependencies", "Item type", "IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[DependencyType] ) ) )", null)]
        [InlineData("classicpagedependencies", "Item origin", "IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[Origin] ) ) )", null)]
        [InlineData("classicpagedependencies", "Item customized", "IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[CustomizedPageStatus] ) ) )", null)]
        [InlineData("classicpagedependencies", "Item read state", "IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[ReadState] ) ) )", null)]
        [InlineData("classicpagedependencies", "Item used by", "IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), [Used by] ) )", "0")]
        [InlineData("classicpagedependencies", "Item ID", "IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[DependencyKey] ) ) )", null)]
        [InlineData("classicdependencyreferences", "References", "IF ( COUNTROWS ( classicdependencyreferences ) > 0, COUNTROWS ( classicdependencyreferences ) )", "0")]
        [InlineData("classicdependencyreferences", "Total references", "COUNTROWS ( classicdependencyreferences ) + 0", "0")]
        public void ClassicTemplate_PageDependencies_Measures(string tableName, string measureName, string expression, string expectedFormat)
        {
            using var document = ReadEmbeddedClassicTemplate();
            var measure = GetClassicTable(document, tableName)
                .GetProperty("measures")
                .EnumerateArray()
                .Single(value => value.GetProperty("name").GetString() == measureName);

            measure.GetProperty("expression").GetString().Should().Be(expression);
            if (expectedFormat != null)
            {
                measure.GetProperty("formatString").GetString().Should().Be(expectedFormat);
            }
        }

        /// <summary>The groups are listed in their order, not by name.</summary>
        [Fact]
        public void ClassicTemplate_PageDependencies_GroupsSortByTheirOrder()
        {
            using var document = ReadEmbeddedClassicTemplate();
            var group = GetClassicTable(document, "classicdependencygroups")
                .GetProperty("columns")
                .EnumerateArray()
                .Single(value => value.GetProperty("name").GetString() == "DependencyGroup");

            group.GetProperty("sortByColumn").GetString().Should().Be("SortOrder");
        }

        /// <summary>
        /// The Page dependencies (preview) tab follows the ASPX tab. It has its line of text, four cards, the Page,
        /// Group, Comes from and Read state slicers, the Where it lives hierarchy and the three tables. Comes from leaves
        /// SharePoint out by default, and the Dependencies table lists the most used dependencies first.
        /// </summary>
        [Fact]
        public void ClassicTemplate_Layout_HasPageDependenciesTab()
        {
            using var layout = ReadEmbeddedClassicLayout();
            var sections = layout.RootElement.GetProperty("sections").EnumerateArray().ToArray();
            var aspx = sections.Single(section => section.GetProperty("displayName").GetString() == "ASPX");
            var tab1 = sections.Single(section => section.GetProperty("displayName").GetString() == PageDependenciesTab);
            var tab2 = sections.Single(section => section.GetProperty("displayName").GetString() == DependencyDetailsTab);
            tab1.GetProperty("ordinal").GetInt32().Should().Be(aspx.GetProperty("ordinal").GetInt32() + 1);
            tab2.GetProperty("ordinal").GetInt32().Should().Be(aspx.GetProperty("ordinal").GetInt32() + 2);
            sections.Select(section => section.GetProperty("ordinal").GetInt32())
                .Should()
                .OnlyHaveUniqueItems();

            // Tab 1: Page dependencies (preview) — single-page SPOM composition tree
            var visuals1 = ReadEmbeddedClassicTabVisuals(PageDependenciesTab, out _);
            visuals1.Select(visual => visual.GetProperty("visualType").GetString())
                .GroupBy(type => type)
                .ToDictionary(group => group.Key, group => group.Count())
                .Should()
                .BeEquivalentTo(new Dictionary<string, int> { ["textbox"] = 1, ["card"] = 5, ["slicer"] = 4, ["pivotTable"] = 1 });

            var text1 = VisualsOfType(visuals1, "textbox").Single().GetRawText();
            text1.Should()
                .Contain(PageDependenciesTab)
                .And.Contain("Everything your listed pages are built from, and everything on the site that applies to them.");

            VisualsOfType(visuals1, "card").SelectMany(card => Projections(card, "Values"))
                .Should()
                .Equal(
                    "classicdependencypages.Selected page type",
                    "classicdependencypages.Selected page read state",
                    "classicdependencies.Dependencies",
                    "classicdependencies.Shared dependencies",
                    "classicdependencies.Not read");

            var slicers1 = VisualsOfType(visuals1, "slicer");
            slicers1.Select(slicer => string.Join("|", Projections(slicer, "Values")))
                .Should()
                .Equal(
                    "classicdependencypages.PageDisplay",
                    "classicdependencygroups.DependencyGroup",
                    "classicdependencies.Origin",
                    "classicdependencies.ReadState");
            var pageSel = slicers1[0].GetProperty("objects").GetProperty("selection")[0].GetProperty("properties");
            Literal(pageSel.GetProperty("singleSelect")).Should().Be("true");
            Literal(pageSel.GetProperty("strictSingleSelect")).Should().Be("true");
            Literal(slicers1[0].GetProperty("objects").GetProperty("general")[0].GetProperty("properties").GetProperty("selfFilterEnabled"))
                .Should()
                .Be("true");

            var comesFrom = slicers1[2].GetProperty("objects");
            Literal(comesFrom.GetProperty("data")[0].GetProperty("properties").GetProperty("isInvertedSelectionMode"))
                .Should()
                .Be("true");
            var excluded = comesFrom.GetProperty("general")[0].GetProperty("properties").GetProperty("filter")
                .GetProperty("filter").GetProperty("Where")[0].GetProperty("Condition").GetProperty("Not")
                .GetProperty("Expression").GetProperty("In");
            excluded.GetProperty("Expressions")[0].GetProperty("Column").GetProperty("Property").GetString()
                .Should()
                .Be("Origin");
            excluded.GetProperty("Values").EnumerateArray()
                .Select(value => value[0].GetProperty("Literal").GetProperty("Value").GetString())
                .Should()
                .Equal("'SharePoint'");

            var matrix = VisualsOfType(visuals1, "pivotTable").Single();
            Title(matrix).Should().Be("'Page composition'");
            Projections(matrix, "Rows")
                .Should()
                .Equal(
                    "classicpagedependencies.AppliesThrough",
                    "classicdependencygroups.DependencyGroup",
                    "classicdependencies.TreeItem");
            Projections(matrix, "Values")
                .Should()
                .Equal(
                    "classicpagedependencies.Page items",
                    "classicpagedependencies.Item type",
                    "classicpagedependencies.Item origin",
                    "classicpagedependencies.Item customized",
                    "classicpagedependencies.Item read state",
                    "classicpagedependencies.Item used by",
                    "classicpagedependencies.Item ID");
            var rowHeaders = matrix.GetProperty("objects").GetProperty("rowHeaders")[0].GetProperty("properties");
            Literal(rowHeaders.GetProperty("stepped")).Should().Be("true");
            Literal(rowHeaders.GetProperty("steppedLayoutIcons")).Should().Be("true");

            // Tab 2: Dependency details (preview) — single-ingredient lookup, URL, pages using it, references
            var visuals2 = ReadEmbeddedClassicTabVisuals(DependencyDetailsTab, out _);
            visuals2.Select(visual => visual.GetProperty("visualType").GetString())
                .GroupBy(type => type)
                .ToDictionary(group => group.Key, group => group.Count())
                .Should()
                .BeEquivalentTo(new Dictionary<string, int> { ["textbox"] = 1, ["card"] = 4, ["slicer"] = 4, ["tableEx"] = 3 });

            VisualsOfType(visuals2, "card").SelectMany(card => Projections(card, "Values"))
                .Should()
                .Equal(
                    "classicdependencypages.Listed pages",
                    "classicdependencies.Dependencies",
                    "classicpagedependencies.Pages using",
                    "classicdependencyreferences.Total references");

            var slicers2 = VisualsOfType(visuals2, "slicer");
            slicers2.Select(slicer => string.Join("|", Projections(slicer, "Values")))
                .Should()
                .Equal(
                    "classicdependencies.DependencyKey",
                    "classicdependencies.DisplayName",
                    "classicdependencygroups.DependencyGroup",
                    "classicdependencies.Origin");
            Literal(slicers2[0].GetProperty("objects").GetProperty("general")[0].GetProperty("properties").GetProperty("selfFilterEnabled"))
                .Should()
                .Be("true");
            Literal(slicers2[1].GetProperty("objects").GetProperty("general")[0].GetProperty("properties").GetProperty("selfFilterEnabled"))
                .Should()
                .Be("true");

            var tables2 = VisualsOfType(visuals2, "tableEx");
            tables2.Select(Title).Should().Equal("'Dependency details'", "'Pages that use it'", "'How it is referenced'");
            Projections(tables2[0], "Values")
                .Should()
                .Equal(
                    "classicdependencies.DisplayName",
                    "classicdependencies.DependencyGroup",
                    "classicdependencies.DependencyType",
                    "classicdependencies.TypeDetail",
                    "classicdependencies.Origin",
                    "classicdependencies.CustomizedPageStatus",
                    "classicdependencies.ReadState",
                    "classicdependencies.DependencyUrl",
                    "classicdependencies.WhereItLives",
                    "classicdependencies.DependencyKey",
                    "classicpagedependencies.Used by");
            var order = tables2[0].GetProperty("prototypeQuery").GetProperty("OrderBy")[0];
            order.GetProperty("Direction").GetInt32().Should().Be(2);
            order.GetProperty("Expression").GetProperty("Measure").GetProperty("Property").GetString()
                .Should()
                .Be("Used by");
            Projections(tables2[1], "Values")
                .Should()
                .Equal(
                    "classicdependencypages.PageDisplay",
                    "classicdependencypages.PageType",
                    "classicpagedependencies.AppliesThrough",
                    "classicpagedependencies.Depth");
            Projections(tables2[2], "Values")
                .Should()
                .Equal(
                    "classicdependencyreferences.FromName",
                    "classicdependencyreferences.FoundIn",
                    "classicdependencyreferences.Attribute",
                    "classicdependencyreferences.ReferenceAsWritten",
                    "classicdependencyreferences.Line",
                    "classicdependencyreferences.References");
        }

        /// <summary>
        /// Every measure in a table or matrix on both Page dependencies tabs is blank for rows the slicers leave out.
        /// </summary>
        [Fact]
        public void ClassicTemplate_Layout_PageDependenciesTableMeasuresAreBlankForRowsTheSlicersLeaveOut()
        {
            using var document = ReadEmbeddedClassicTemplate();
            var tab1Visuals = ReadEmbeddedClassicTabVisuals(PageDependenciesTab, out _);
            var tab2Visuals = ReadEmbeddedClassicTabVisuals(DependencyDetailsTab, out _);
            var measures = new List<string>();
            foreach (var visual in VisualsOfType(tab1Visuals, "pivotTable").Concat(VisualsOfType(tab2Visuals, "tableEx")))
            {
                var query = visual.GetProperty("prototypeQuery");
                var selected = query.GetProperty("Select").EnumerateArray().ToArray();
                var rowTables = selected.Where(select => select.TryGetProperty("Column", out _))
                    .Select(select => SourceEntity(query, select.GetProperty("Column")))
                    .Distinct()
                    .ToArray();
                foreach (var select in selected.Where(select => select.TryGetProperty("Measure", out _)))
                {
                    var field = select.GetProperty("Measure");
                    var name = field.GetProperty("Property").GetString();
                    var expression = GetClassicTable(document, SourceEntity(query, field))
                        .GetProperty("measures")
                        .EnumerateArray()
                        .Single(measure => measure.GetProperty("name").GetString() == name)
                        .GetProperty("expression")
                        .GetString();

                    rowTables.Should().Contain(table =>
                        expression.StartsWith("IF ( COUNTROWS ( " + table + " ) > 0, ", StringComparison.Ordinal) &&
                        expression.EndsWith(" )", StringComparison.Ordinal));
                    measures.Add(name);
                }
            }

            measures.Should().Equal(
                "Page items", "Item type", "Item origin", "Item customized", "Item read state", "Item used by", "Item ID",
                "Used by", "References");
        }

        /// <summary>Both tabs state facts only: no title, label or text on them gives a verdict.</summary>
        [Fact]
        public void ClassicTemplate_Layout_PageDependenciesTabStatesFactsOnly()
        {
            ReadEmbeddedClassicTabVisuals(PageDependenciesTab, out var configs1);
            ReadEmbeddedClassicTabVisuals(DependencyDetailsTab, out var configs2);

            (configs1 + "\n" + configs2).Should()
                .NotMatchRegex(@"(?i)\b(blocked|unsupported|supported|risky|risk|deprecated|ready|verdict|finding)\b");
        }

        /// <summary>The authoring copy of the Classic template is the template the tool ships, byte for byte.</summary>
        [Fact]
        public void ClassicTemplates_AreTheSameFile()
        {
            const string resourceName = "PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit";
            using var embedded = typeof(ReportManager).Assembly.GetManifestResourceStream(resourceName);
            embedded.Should().NotBeNull();
            using var bytes = new MemoryStream();
            embedded.CopyTo(bytes);
            var authoringCopy = Path.Combine(AppContext.BaseDirectory, "Fixtures", "ClassicAssessmentReport.pbit");

            File.ReadAllBytes(authoringCopy).Should().Equal(bytes.ToArray());
        }

        /// <summary>
        /// The model, the layout with each visual and the diagram of the Classic template are UTF-16 JSON, and the
        /// template carries no document properties.
        /// </summary>
        [Fact]
        public void ClassicTemplate_EveryJsonPartParses()
        {
            const string resourceName = "PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit";
            using var pbit = typeof(ReportManager).Assembly.GetManifestResourceStream(resourceName);
            pbit.Should().NotBeNull();
            using var archive = new ZipArchive(pbit, ZipArchiveMode.Read);

            foreach (var name in new[] { "DataModelSchema", "Report/Layout", "DiagramLayout" })
            {
                using var reader = new StreamReader(archive.GetEntry(name).Open(), Encoding.Unicode);
                using var part = JsonDocument.Parse(reader.ReadToEnd());
                if (name == "Report/Layout")
                {
                    foreach (var section in part.RootElement.GetProperty("sections").EnumerateArray())
                    {
                        foreach (var visual in section.GetProperty("visualContainers").EnumerateArray())
                        {
                            JsonDocument.Parse(visual.GetProperty("config").GetString()).Dispose();
                        }
                    }
                }
            }

            using var properties = new StreamReader(archive.GetEntry("docProps/custom.xml").Open());
            properties.ReadToEnd().Should().NotContain("<property", "the template is saved without its properties");
        }

        [Fact]
        public void RewriteDataLocationsInPbit_NewCsvSources_PathsRewritten()
        {
            var dir = NewTempDir();
            try
            {
                // A fixture DataModelSchema referencing the existing page CSV plus the two new
                // T11 page-scan sources, all under the authoring-time directory prefix.
                var schema = string.Join(
                    "\r\n",
                    new[]
                    {
                        SourceLine("classicpages.csv", "11"), SourceLine("classicpagewebparts.csv", "15"),
                        SourceLine("classicwebpartunique.csv", "4"),
                    });

                var pbit = BuildFixturePbit(dir, schema);

                // Rewrite exactly as the Classic branch of CreatePowerBiReportAsync does: same old
                // location, delimiter unchanged (",").
                ReportManager.RewriteDataLocationsInPbit(pbit, ",", OldLocation, ",");

                var rewritten = ReadDataModelSchema(pbit);

                // The hard-coded authoring directory prefix is gone...
                rewritten.Should().NotContain("q:\\\\github");

                // ...replaced by the .pbit's own directory (backslashes doubled, trailing separator),
                // and the new CSV sources now resolve against that export directory.
                var newPrefix = dir.Replace("\\", "\\\\") + "\\\\";
                rewritten.Should().Contain(newPrefix + "classicpages.csv");
                rewritten.Should().Contain(newPrefix + "classicpagewebparts.csv");
                rewritten.Should().Contain(newPrefix + "classicwebpartunique.csv");
            }
            finally
            {
                DeleteTempDir(dir);
            }
        }

        [Fact]
        public void RewriteDataLocationsInPbit_PageDependencyFiles_PathsRewritten()
        {
            var dir = NewTempDir();
            try
            {
                // Every file of the Page dependencies tab, read from the authoring-time folder like the other
                // Classic tables, is pointed at the export folder with no change to the rewrite.
                var files = PnP.Scanning.Core.PageDependencies.DependencyTables.Files
                    .Select(file => file.File)
                    .ToArray();
                var schema = string.Join("\r\n", files.Select(file => SourceLine(file, "5")));
                var pbit = BuildFixturePbit(dir, schema);

                ReportManager.RewriteDataLocationsInPbit(pbit, ",", OldLocation, ",");

                var rewritten = ReadDataModelSchema(pbit);
                rewritten.Should().NotContain("q:\\\\github");
                var newPrefix = dir.Replace("\\", "\\\\") + "\\\\";
                foreach (var file in files)
                {
                    rewritten.Should().Contain(newPrefix + file);
                }
            }
            finally
            {
                DeleteTempDir(dir);
            }
        }

        /// <summary>
        /// The rewrite of the shipped Classic template points every Page dependencies table at the export folder with the
        /// export delimiter, and leaves the model valid JSON.
        /// </summary>
        [Fact]
        public void RewriteDataLocationsInPbit_ClassicTemplate_PageDependencyTablesReadTheExport()
        {
            var dir = NewTempDir();
            try
            {
                const string resourceName = "PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit";
                var pbit = Path.Combine(dir, "ClassicAssessmentReport.pbit");
                using (var embedded = typeof(ReportManager).Assembly.GetManifestResourceStream(resourceName))
                using (var copy = File.Create(pbit))
                {
                    embedded.Should().NotBeNull();
                    embedded.CopyTo(copy);
                }

                ReportManager.RewriteDataLocationsInPbit(pbit, ";", OldLocation, ",");

                var rewritten = ReadDataModelSchema(pbit);
                using var document = JsonDocument.Parse(rewritten);
                var newPrefix = dir.Replace("\\", "\\\\") + "\\\\";
                rewritten.Should().NotContainEquivalentOf("q:\\\\github");
                foreach (var (file, _) in DependencyTables.Files)
                {
                    rewritten.Should().Contain(newPrefix + file + "\\\"),[Delimiter=\\\";\\\"");
                }
            }
            finally
            {
                DeleteTempDir(dir);
            }
        }

        [Fact]
        public void RewriteDataLocationsInPbit_NewDelimiter_DelimiterRewritten()
        {
            var dir = NewTempDir();
            try
            {
                var schema = SourceLine("classicpagewebparts.csv", "15");
                var pbit = BuildFixturePbit(dir, schema);

                // Caller chose ";" as the export delimiter; the template was authored with ",".
                ReportManager.RewriteDataLocationsInPbit(pbit, ";", OldLocation, ",");

                var rewritten = ReadDataModelSchema(pbit);

                rewritten.Should().Contain("Delimiter=\\\";\\\"");
                rewritten.Should().NotContain("Delimiter=\\\",\\\"");
            }
            finally
            {
                DeleteTempDir(dir);
            }
        }

        // One DataModelSchema M "Source" line for a CSV, mirroring the real template's JSON-escaped form:
        //   Source = Csv.Document(File.Contents("q:\\github\\...\\Classic\\<csv>"),[Delimiter=",", ...]),
        private static string SourceLine(string csv, string columns)
        {
            return $"    Source = Csv.Document(File.Contents(\\\"{OldLocation}{csv}\\\")," +
                   $"[Delimiter=\\\",\\\", Columns={columns}, Encoding=1252, QuoteStyle=QuoteStyle.None]),";
        }

        // Builds a minimal valid .pbit (a zip) in its own directory containing a single
        // "DataModelSchema" entry. The real template stores that entry as UTF-16 (Unicode), which is
        // how RewriteDataLocationsInPbit reads it back, so the fixture is written the same way.
        private static string BuildFixturePbit(string dir, string dataModelSchema)
        {
            var pbit = Path.Combine(dir, "ClassicAssessmentReport.pbit");

            using (var archive = ZipFile.Open(pbit, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("DataModelSchema");
                using var entryStream = entry.Open();
                var bytes = new UnicodeEncoding(bigEndian: false, byteOrderMark: true).GetBytes(dataModelSchema);
                entryStream.Write(bytes, 0, bytes.Length);
            }

            return pbit;
        }

        private static JsonDocument ReadEmbeddedClassicTemplate()
        {
            const string resourceName = "PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit";
            using var pbit = typeof(ReportManager).Assembly.GetManifestResourceStream(resourceName);
            pbit.Should().NotBeNull();
            return JsonDocument.Parse(ReadDataModelSchema(pbit));
        }

        private const string PageDependenciesTab = "Page dependencies (preview)";
        private const string DependencyDetailsTab = "Dependency details (preview)";

        private static JsonDocument ReadEmbeddedClassicLayout()
        {
            const string resourceName = "PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit";
            using var pbit = typeof(ReportManager).Assembly.GetManifestResourceStream(resourceName);
            pbit.Should().NotBeNull();
            using var archive = new ZipArchive(pbit, ZipArchiveMode.Read);
            var entry = archive.GetEntry("Report/Layout");
            entry.Should().NotBeNull();
            using var reader = new StreamReader(entry.Open(), Encoding.Unicode);
            return JsonDocument.Parse(reader.ReadToEnd());
        }

        // Returns the visuals of one report tab in their order on the tab, and their configurations as one text.
        private static JsonElement[] ReadEmbeddedClassicTabVisuals(string displayName, out string configs)
        {
            configs = ReadEmbeddedClassicTabVisuals(displayName);
            using var layout = ReadEmbeddedClassicLayout();
            return layout.RootElement.GetProperty("sections")
                .EnumerateArray()
                .Single(section => section.GetProperty("displayName").GetString() == displayName)
                .GetProperty("visualContainers")
                .EnumerateArray()
                .Select(visual =>
                {
                    using var config = JsonDocument.Parse(visual.GetProperty("config").GetString());
                    return config.RootElement.GetProperty("singleVisual").Clone();
                })
                .ToArray();
        }

        private static JsonElement[] VisualsOfType(IEnumerable<JsonElement> visuals, string visualType)
        {
            return visuals.Where(visual => visual.GetProperty("visualType").GetString() == visualType).ToArray();
        }

        private static IEnumerable<string> Projections(JsonElement visual, string role)
        {
            return visual.GetProperty("projections")
                .GetProperty(role)
                .EnumerateArray()
                .Select(projection => projection.GetProperty("queryRef").GetString())
                .ToArray();
        }

        // Returns the table a field of a visual's query reads, through the name its From gives the table.
        private static string SourceEntity(JsonElement query, JsonElement field)
        {
            var source = field.GetProperty("Expression").GetProperty("SourceRef").GetProperty("Source").GetString();
            return query.GetProperty("From")
                .EnumerateArray()
                .Single(from => from.GetProperty("Name").GetString() == source)
                .GetProperty("Entity")
                .GetString();
        }

        private static string Title(JsonElement visual)
        {
            return Literal(visual.GetProperty("vcObjects").GetProperty("title")[0].GetProperty("properties").GetProperty("text"));
        }

        private static string Literal(JsonElement value)
        {
            return value.GetProperty("expr").GetProperty("Literal").GetProperty("Value").GetString();
        }

        // Returns the visual configurations of one report tab from the embedded template's layout.
        private static string ReadEmbeddedClassicTabVisuals(string displayName)
        {
            const string resourceName = "PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit";
            using var pbit = typeof(ReportManager).Assembly.GetManifestResourceStream(resourceName);
            pbit.Should().NotBeNull();
            using var archive = new ZipArchive(pbit, ZipArchiveMode.Read);
            var entry = archive.GetEntry("Report/Layout");
            entry.Should().NotBeNull();
            using var reader = new StreamReader(entry.Open(), Encoding.Unicode);
            using var layout = JsonDocument.Parse(reader.ReadToEnd());

            var tab = layout.RootElement.GetProperty("sections")
                .EnumerateArray()
                .Single(section => section.GetProperty("displayName").GetString() == displayName);
            return string.Concat(
                tab.GetProperty("visualContainers")
                    .EnumerateArray()
                    .Select(visual => visual.GetProperty("config").GetString()));
        }

        private static JsonElement GetClassicTable(JsonDocument document, string name)
        {
            return document.RootElement.GetProperty("model")
                .GetProperty("tables")
                .EnumerateArray()
                .Single(table => table.GetProperty("name").GetString() == name);
        }

        private static IEnumerable<string> GetQueryLines(JsonElement table)
        {
            return table.GetProperty("partitions")[0]
                .GetProperty("source")
                .GetProperty("expression")
                .EnumerateArray()
                .Select(line => line.GetString());
        }

        private static string ReadDataModelSchema(string pbit)
        {
            using var stream = File.OpenRead(pbit);
            return ReadDataModelSchema(stream);
        }

        private static string ReadDataModelSchema(Stream pbit)
        {
            using var archive = new ZipArchive(pbit, ZipArchiveMode.Read, leaveOpen: true);
            var entry = archive.GetEntry("DataModelSchema");
            entry.Should().NotBeNull();

            using var stream = entry.Open();
            using var reader = new StreamReader(stream, Encoding.Unicode);
            return reader.ReadToEnd();
        }

        private static string NewTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "pnp-t12-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void DeleteTempDir(string dir)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup; a leaked temp dir must not fail the test.
            }
        }
    }
}