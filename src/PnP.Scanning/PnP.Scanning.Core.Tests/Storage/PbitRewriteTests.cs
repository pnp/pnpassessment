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
        public void RewriteDataLocationsInPbit_EscapesPowerQueryMSequencesAndBracketsInDirectoryNames()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "pbit-m-escape-" + Guid.NewGuid().ToString("N"));
            string trickyDir = Path.Combine(tempRoot, "[December]", "#(lf)");
            Directory.CreateDirectory(trickyDir);
            try
            {
                string pbitPath = ReportManager.CreatePageDependenciesPowerBiReport(trickyDir, "");
                pbitPath.Should().Be(Path.Combine(trickyDir, "PageDependenciesReport.pbit"));
                File.Exists(pbitPath).Should().BeTrue();

                using var fs = File.OpenRead(pbitPath);
                string schema = ReadDataModelSchema(fs);
                using var document = JsonDocument.Parse(schema);

                var expressions = document.RootElement
                    .GetProperty("model")
                    .GetProperty("tables")
                    .EnumerateArray()
                    .SelectMany(t => t.GetProperty("partitions").EnumerateArray())
                    .Select(p => string.Join("\n", p.GetProperty("source").GetProperty("expression").EnumerateArray().Select(e => e.GetString())))
                    .Where(expr => expr.Contains("File.Contents(", StringComparison.Ordinal))
                    .ToList();

                expressions.Should().NotBeEmpty();
                foreach (string expr in expressions)
                {
                    expr.Should().Contain("[December]");
                    expr.Should().Contain("#(#)(lf)");
                    expr.Should().NotContain("\\#(lf)");
                    expr.Should().Contain("Delimiter=\",\"");
                }
            }
            finally
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); }
                catch { }
            }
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
            using var document = tableName == "classicdependencyrun"
                ? ReadEmbeddedPageDependenciesTemplate()
                : ReadEmbeddedClassicTemplate();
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
            using var document = tableName == "classicdependencyrun"
                ? ReadEmbeddedPageDependenciesTemplate()
                : ReadEmbeddedClassicTemplate();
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
        /// Every file of the dedicated PageDependenciesReport template is a table named like the file, read from the
        /// authoring folder as UTF-8 with quoted values, with the columns of its rows in their order.
        /// ClassicAssessmentReport.pbit remains untouched without PageDependencies tables.
        /// </summary>
        [Fact]
        public void ClassicTemplate_PageDependencies_ReadsEveryFileAsUtf8Csv()
        {
            using var classicDoc = ReadEmbeddedClassicTemplate();
            var classicTables = classicDoc.RootElement.GetProperty("model").GetProperty("tables").EnumerateArray()
                .Select(t => t.GetProperty("name").GetString()).ToHashSet();
            foreach (var (file, _) in DependencyTables.Files)
            {
                classicTables.Should().NotContain(Path.GetFileNameWithoutExtension(file));
            }

            using var document = ReadEmbeddedPageDependenciesTemplate();
            document.RootElement.GetProperty("model").GetProperty("tables").GetArrayLength()
                .Should()
                .Be(DependencyTables.Files.Count);

            foreach (var (file, row) in DependencyTables.Files)
            {
                var columns = row.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .OrderBy(property => property.MetadataToken)
                    .Select(property => property.Name)
                    .ToArray();
                var table = GetClassicTable(document, Path.GetFileNameWithoutExtension(file));
                var csvLines = GetQueryLines(table)
                    .Where(line => line.Contains("Csv.Document(", StringComparison.Ordinal))
                    .ToArray();
                var source = csvLines.Single(line => line.Contains(file + "\"", StringComparison.Ordinal));

                source.Should()
                    .Contain("q:\\github\\pnpassessment\\src\\PnP.Scanning\\Reports\\Classic\\" + file + "\"")
                    .And.Contain("Delimiter=\",\"")
                    .And.Contain($"Columns={columns.Length},")
                    .And.Contain("Encoding=65001");
                source.Should().MatchRegex(@"QuoteStyle\s*=\s*QuoteStyle\.Csv");
                if (file == DependencyTables.PageDependenciesFile || file == DependencyTables.PagesFile)
                {
                    csvLines.Should().HaveCount(3);
                    foreach (var aux in csvLines)
                    {
                        aux.Should()
                            .Contain("q:\\github\\pnpassessment\\src\\PnP.Scanning\\Reports\\Classic\\")
                            .And.Contain("Delimiter=\",\"")
                            .And.Contain("Encoding=65001");
                        aux.Should().MatchRegex(@"QuoteStyle\s*=\s*QuoteStyle\.Csv");
                        if (aux.Contains(DependencyTables.DependenciesFile + "\"", StringComparison.Ordinal))
                        {
                            var depColumnCount = typeof(DependencyRow)
                                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                                .Length;
                            aux.Should().Contain($"Columns={depColumnCount},");
                        }
                    }
                }
                else if (file == DependencyTables.DependenciesFile)
                {
                    csvLines.Should().HaveCount(2);
                    foreach (var aux in csvLines)
                    {
                        aux.Should()
                            .Contain("q:\\github\\pnpassessment\\src\\PnP.Scanning\\Reports\\Classic\\")
                            .And.Contain("Delimiter=\",\"")
                            .And.Contain("Encoding=65001");
                        aux.Should().MatchRegex(@"QuoteStyle\s*=\s*QuoteStyle\.Csv");
                        if (aux.Contains(DependencyTables.DependenciesFile + "\"", StringComparison.Ordinal))
                        {
                            var depColumnCount = typeof(DependencyRow)
                                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                                .Length;
                            aux.Should().Contain($"Columns={depColumnCount},");
                        }
                    }
                }
                else
                {
                    csvLines.Should().HaveCount(1);
                }

                var expected = file == DependencyTables.DependenciesFile
                    ? columns.Concat(new[]
                    {
                        "WhereItLives",
                        "TreeItem",
                        "DependencyUrl",
                        "DependencyLocation",
                        "DependencyLocationOrder",
                        "ReadStatusDisplay",
                        "TypeDisplay",
                        "LocationPathDisplay",
                        "FileCustomizationDisplay",
                        "SnapshotScope",
                        "SnapshotScopeOrder",
                    })
                    : file == DependencyTables.PageDependenciesFile
                        ? columns.Concat(new[] { "AppliesThroughOrder", "TreeOrder", "TreeNode", "TreeParentKey", "TreeParentName", "TreePath", "NodeDepth", "NodeRole" })
                            .Concat(Enumerable.Range(1, 13).SelectMany(i => new[] { $"L{i}", $"L{i}Sort", $"L{i}Role" }))
                        : file == DependencyTables.PagesFile
                            ? columns.Concat(new[] { "PageDisplay", "PageReadStatusDisplay", "PageWebUrl", "InboundLinkPages" })
                            : columns;
                table.GetProperty("columns").EnumerateArray()
                    .Select(column => column.GetProperty("sourceColumn").GetString())
                    .Should()
                    .Equal(expected);
                if (file == DependencyTables.DependenciesFile)
                {
                    var depCols = table.GetProperty("columns").EnumerateArray().ToArray();
                    table.GetProperty("measures").EnumerateArray()
                        .Single(measure => measure.GetProperty("name").GetString() == "Selected dependency key")
                        .GetProperty("isHidden").GetBoolean().Should().BeTrue();
                    depCols.Single(column => column.GetProperty("name").GetString() == "Url")
                        .GetProperty("isHidden").GetBoolean().Should().BeTrue();
                    depCols.Single(column => column.GetProperty("name").GetString() == "TreeItem")
                        .GetProperty("isHidden").GetBoolean().Should().BeTrue();
                    depCols.Single(column => column.GetProperty("name").GetString() == "DependencyLocationOrder")
                        .GetProperty("isHidden").GetBoolean().Should().BeTrue();
                    depCols.Single(column => column.GetProperty("name").GetString() == "DependencyLocation")
                        .GetProperty("sortByColumn").GetString().Should().Be("DependencyLocationOrder");
                    depCols.Single(column => column.GetProperty("name").GetString() == "SnapshotScopeOrder")
                        .GetProperty("isHidden").GetBoolean().Should().BeTrue();
                    depCols.Single(column => column.GetProperty("name").GetString() == "SnapshotScope")
                        .GetProperty("sortByColumn").GetString().Should().Be("SnapshotScopeOrder");
                    depCols.Single(column => column.GetProperty("name").GetString() == "DependencyUrl")
                        .GetProperty("dataCategory").GetString().Should().Be("WebUrl");
                    var depQuery = string.Join("\n", GetQueryLines(table));
                    depQuery.Should()
                        .Contain("Table.IsEmpty")
                        .And.Contain("{\"Url\", type text}")
                        .And.Contain("if [Url] <> null and Text.Trim([Url]) <> \"\" then Text.Trim([Url]) else Character.FromNumber(8211)")
                        .And.NotContain("Uri.EscapeDataString")
                        .And.Contain("Text.StartsWith(site, \"http://\", Comparer.OrdinalIgnoreCase)")
                        .And.Contain("dt = \"Web\" and webPath <> \"\"")
                        .And.Contain("reserved = List.Buffer(List.Distinct(pass3Key[_Cand4Key]))")
                        .And.Contain("Record.HasFields(reservedSet,")
                        .And.Contain("Record.HasFields(customOutSet,")
                        .And.Contain("Container background")
                        .And.Contain("Page & custom")
                        .And.Contain("nextFree =");
                }
                if (file == DependencyTables.PageDependenciesFile)
                {
                    var pdCols = table.GetProperty("columns").EnumerateArray().ToArray();
                    pdCols.Single(column => column.GetProperty("name").GetString() == "AppliesThrough")
                        .GetProperty("sortByColumn").GetString().Should().Be("AppliesThroughOrder");
                    pdCols.Single(column => column.GetProperty("name").GetString() == "AppliesThroughOrder")
                        .GetProperty("isHidden").GetBoolean().Should().BeTrue();
                    pdCols.Single(column => column.GetProperty("name").GetString() == "NodeDepth")
                        .GetProperty("isHidden").GetBoolean().Should().BeTrue();
                    pdCols.Single(column => column.GetProperty("name").GetString() == "NodeRole")
                        .GetProperty("isHidden").GetBoolean().Should().BeTrue();
                    for (int lvl = 1; lvl <= 13; lvl++)
                    {
                        pdCols.Single(column => column.GetProperty("name").GetString() == $"L{lvl}")
                            .GetProperty("sortByColumn").GetString().Should().Be($"L{lvl}Sort");
                        pdCols.Single(column => column.GetProperty("name").GetString() == $"L{lvl}Sort")
                            .GetProperty("isHidden").GetBoolean().Should().BeTrue();
                        pdCols.Single(column => column.GetProperty("name").GetString() == $"L{lvl}Role")
                            .GetProperty("isHidden").GetBoolean().Should().BeTrue();
                    }

                    // Ensure zero case-insensitive column/measure name collisions in classicpagedependencies
                    var memberNames = pdCols.Select(c => c.GetProperty("name").GetString())
                        .Concat(table.GetProperty("measures").EnumerateArray().Select(m => m.GetProperty("name").GetString()))
                        .ToArray();
                    memberNames.Select(n => n.ToUpperInvariant()).Should().OnlyHaveUniqueItems();

                    var pdQuery = string.Join("\n", GetQueryLines(table));
                    pdQuery.Should()
                        .Contain("Ghosted")
                        .And.Contain("Unghosted")
                        .And.Contain("Uploaded")
                        .And.Contain("Root SPWeb")
                        .And.Contain("Master Page Gallery")
                        .And.Contain("Data SPList")
                        .And.Contain("Hosting SPList")
                        .And.Contain("ASPX Page")
                        .And.Contain("SPFile")
                        .And.Contain("SPListItem")
                        .And.Contain("Rich Content")
                        .And.Contain("ASP.NET Runtime")
                        .And.Contain("Master Page Reference")
                        .And.Contain("Page Layout Reference")
                        .And.Contain("addLevelSort")
                        .And.Contain("chooseTokens")
                        .And.Contain("parentFolderOf")
                        .And.Contain("sibKeyOf")
                        .And.Contain("r[Depth] ?? 1")
                        .And.Contain("Text.Upper(Text.Trim([L]))")
                        .And.Contain("Text.Upper")
                        .And.NotContain("middot")
                        .And.NotContain("\u00b7")
                        .And.NotContain("Character.FromNumber(183)")
                        .And.NotContain("Target SPList")
                        .And.NotContain("Holding Library Schema")
                        .And.NotContain("ASP.NET Page Handler")
                        .And.NotContain("ASPX Body File")
                        .And.NotContain("External File References");
                }
            }

            // Only Matrix URL carries dataCategory = WebUrl (renders clickable urlIcon in Tab 1 Matrix); no other measure sets dataCategory
            var sawMatrixUrl = false;
            foreach (var modelTable in document.RootElement.GetProperty("model").GetProperty("tables").EnumerateArray())
            {
                if (!modelTable.TryGetProperty("measures", out var tableMeasures))
                    continue;
                var tblName = modelTable.GetProperty("name").GetString();
                foreach (var measure in tableMeasures.EnumerateArray())
                {
                    var mName = measure.GetProperty("name").GetString();
                    if (tblName == "classicpagedependencies" && mName == "Matrix URL")
                    {
                        measure.GetProperty("dataCategory").GetString().Should().Be("WebUrl");
                        sawMatrixUrl = true;
                    }
                    else
                    {
                        measure.TryGetProperty("dataCategory", out _).Should().BeFalse(
                            $"measure {tblName}.{mName} must not set dataCategory");
                    }
                }
            }
            sawMatrixUrl.Should().BeTrue();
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
            using var document = ReadEmbeddedPageDependenciesTemplate();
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
            using var document = ReadEmbeddedPageDependenciesTemplate();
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
        [InlineData("classicdependencypages", "Selected page read state", "COALESCE ( SELECTEDVALUE ( classicdependencypages[PageReadStatusDisplay] ), \"–\" )", null)]
        [InlineData("classicdependencies", "Dependencies", "COUNTROWS ( classicdependencies ) + 0", "0")]
        [InlineData("classicdependencies", "Shared dependencies", "COUNTROWS ( FILTER ( classicdependencies, [Used by] >= 2 ) ) + 0", "0")]
        [InlineData("classicdependencies", "Incomplete reads", "COUNTROWS ( FILTER ( classicdependencies, classicdependencies[ReadState] IN { \"Missing\", \"Denied\", \"Failed\", \"TooLarge\" } ) ) + 0", "0")]
        [InlineData("classicdependencies", "Selected dependency key", "CALCULATE ( SELECTEDVALUE ( classicdependencies[DependencyKey] ), REMOVEFILTERS ( classicdependencypages ), REMOVEFILTERS ( classicpagedependencies[PageKey], classicpagedependencies[AppliesThrough], classicpagedependencies[AppliesThroughOrder], classicpagedependencies[Depth] ), REMOVEFILTERS ( classicdependencyreferences[ReferenceKey], classicdependencyreferences[FromKey], classicdependencyreferences[FromName], classicdependencyreferences[FoundIn], classicdependencyreferences[Attribute], classicdependencyreferences[ReferenceAsWritten], classicdependencyreferences[Line] ) )", null)]
        [InlineData("classicdependencies", "One dependency selected", "NOT ISBLANK ( [Selected dependency key] )", null)]
        [InlineData("classicpagedependencies", "Used by", "IF ( COUNTROWS ( classicdependencies ) > 0, VAR depKeys = VALUES ( classicdependencies[DependencyKey] ) RETURN CALCULATE ( DISTINCTCOUNT ( classicpagedependencies[PageKey] ), REMOVEFILTERS ( classicpagedependencies ), classicpagedependencies[DependencyKey] IN depKeys ) + 0 )", "0")]
        [InlineData("classicpagedependencies", "Composition node", "IF ( COUNTROWS ( classicpagedependencies ) > 0, VAR baseNode = SELECTEDVALUE ( classicpagedependencies[TreeNode] ) VAR pKey = SELECTEDVALUE ( classicpagedependencies[TreeParentKey] ) VAR pName = SELECTEDVALUE ( classicpagedependencies[TreeParentName] ) VAR visibleKeys = CALCULATETABLE ( VALUES ( classicpagedependencies[DependencyKey] ), ALLSELECTED () ) VAR parentVisible = ISBLANK ( pKey ) || pKey IN visibleKeys RETURN IF ( parentVisible || ISBLANK ( pName ), baseNode, baseNode & \" (via \" & pName & \")\" ) )", null)]
        [InlineData("classicpagedependencies", "Pages using selected", "VAR selectedDep = [Selected dependency key] RETURN IF ( NOT ISBLANK ( selectedDep ), FORMAT ( CALCULATE ( DISTINCTCOUNT ( classicpagedependencies[PageKey] ), REMOVEFILTERS ( classicpagedependencies ), classicpagedependencies[DependencyKey] = selectedDep ) + 0, \"#,0\" ), \"–\" )", null)]
        [InlineData("classicpagedependencies", "Page items", "IF ( COUNTROWS ( classicpagedependencies ) > 0, DISTINCTCOUNT ( classicpagedependencies[DependencyKey] ) )", "0")]
        [InlineData("classicpagedependencies", "Item type", "IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[TypeDisplay] ) ) )", null)]
        [InlineData("classicpagedependencies", "Item location", "IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[DependencyLocation] ) ) )", null)]
        [InlineData("classicpagedependencies", "Item customized", "IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[FileCustomizationDisplay] ) ) )", null)]
        [InlineData("classicpagedependencies", "Item read state", "IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[ReadStatusDisplay] ) ) )", null)]
        [InlineData("classicpagedependencies", "Item used by", "IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), [Used by] ) )", "0")]
        [InlineData("classicpagedependencies", "Item ID", "IF ( COUNTROWS ( classicpagedependencies ) > 0, IF ( ISINSCOPE ( classicdependencies[TreeItem] ), SELECTEDVALUE ( classicdependencies[DependencyKey] ) ) )", null)]
        [InlineData("classicpagedependencies", "Page applies through", "IF ( COUNTROWS ( classicdependencypages ) > 0, VAR selectedDep = [Selected dependency key] RETURN IF ( NOT ISBLANK ( selectedDep ), VAR rowPageKeys = VALUES ( classicdependencypages[PageKey] ) RETURN CALCULATE ( IF ( NOT ISEMPTY ( classicpagedependencies ), COALESCE ( CONCATENATEX ( FILTER ( VALUES ( classicpagedependencies[AppliesThrough] ), NOT ISBLANK ( classicpagedependencies[AppliesThrough] ) && classicpagedependencies[AppliesThrough] <> \"\" ), classicpagedependencies[AppliesThrough], \", \", classicpagedependencies[AppliesThrough], ASC ), \"–\" ) ), REMOVEFILTERS ( classicpagedependencies ), classicpagedependencies[PageKey] IN rowPageKeys, classicpagedependencies[DependencyKey] = selectedDep ) ) )", null)]
        [InlineData("classicpagedependencies", "Page depth", "IF ( COUNTROWS ( classicdependencypages ) > 0, VAR selectedDep = [Selected dependency key] RETURN IF ( NOT ISBLANK ( selectedDep ), VAR rowPageKeys = VALUES ( classicdependencypages[PageKey] ) RETURN CALCULATE ( MIN ( classicpagedependencies[Depth] ), REMOVEFILTERS ( classicpagedependencies ), classicpagedependencies[PageKey] IN rowPageKeys, classicpagedependencies[DependencyKey] = selectedDep ) ) )", "0")]
        [InlineData("classicdependencyreferences", "References", "IF ( COUNTROWS ( classicdependencyreferences ) > 0, COUNTROWS ( classicdependencyreferences ) )", "0")]
        [InlineData("classicdependencyreferences", "Selected references", "IF ( COUNTROWS ( classicdependencyreferences ) > 0, IF ( [One dependency selected], COUNTROWS ( classicdependencyreferences ) ) )", "0")]
        [InlineData("classicdependencyreferences", "References to selected", "VAR selectedDep = [Selected dependency key] RETURN IF ( NOT ISBLANK ( selectedDep ), FORMAT ( CALCULATE ( COUNTROWS ( classicdependencyreferences ), REMOVEFILTERS ( classicpagedependencies ), classicdependencyreferences[ToKey] = selectedDep ) + 0, \"#,0\" ), \"–\" )", null)]
        public void ClassicTemplate_PageDependencies_Measures(string tableName, string measureName, string expression, string expectedFormat)
        {
            using var document = ReadEmbeddedPageDependenciesTemplate();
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
            using var document = ReadEmbeddedPageDependenciesTemplate();
            var group = GetClassicTable(document, "classicdependencygroups")
                .GetProperty("columns")
                .EnumerateArray()
                .Single(value => value.GetProperty("name").GetString() == "DependencyGroup");

            group.GetProperty("sortByColumn").GetString().Should().Be("SortOrder");
        }

        /// <summary>
        /// The dedicated PageDependenciesReport.pbit opens on Page dependencies (preview), followed by Dependency
        /// details (preview) and the hidden Composition tooltip page.
        /// </summary>
        [Fact]
        public void ClassicTemplate_Layout_HasPageDependenciesTab()
        {
            using var layout = ReadEmbeddedPageDependenciesLayout();
            var sections = layout.RootElement.GetProperty("sections").EnumerateArray().ToArray();
            sections.Should().HaveCount(3);
            var tab1 = sections.Single(section => section.GetProperty("displayName").GetString() == PageDependenciesTab);
            var tab2 = sections.Single(section => section.GetProperty("displayName").GetString() == DependencyDetailsTab);
            tab1.GetProperty("ordinal").GetInt32().Should().Be(0);
            tab2.GetProperty("ordinal").GetInt32().Should().Be(1);
            sections.Select(section => section.GetProperty("ordinal").GetInt32())
                .Should()
                .OnlyHaveUniqueItems();

            // Tab 1: Page dependencies (preview) — single-page stepped SPOM + ASP.NET true-containment Matrix
            var visuals1 = ReadEmbeddedPageDependenciesTabVisuals(PageDependenciesTab, out _);
            visuals1.Select(visual => visual.GetProperty("visualType").GetString())
                .GroupBy(type => type)
                .ToDictionary(group => group.Key, group => group.Count())
                .Should()
                .BeEquivalentTo(new Dictionary<string, int>
                {
                    ["textbox"] = 1,
                    ["card"] = 6,
                    ["slicer"] = 5,
                    ["tableEx"] = 1,
                    ["pivotTable"] = 1,
                });

            var text1 = VisualsOfType(visuals1, "textbox").Single().GetRawText();
            text1.Should()
                .Contain(PageDependenciesTab)
                .And.Contain("See what a classic SharePoint page is built from and what it depends on.")
                .And.Contain("Hides built-in platform and background items by default; use slicers to show all.")
                .And.NotContain("1P")
                .And.NotContain("SPOM");

            VisualsOfType(visuals1, "card").SelectMany(card => Projections(card, "Values"))
                .Should()
                .Equal(
                    "classicdependencypages.Selected page type",
                    "classicdependencypages.Selected page read state",
                    "classicdependencypages.Inbound .aspx links",
                    "classicdependencies.Dependencies",
                    "classicdependencies.Shared dependencies",
                    "classicdependencies.Incomplete reads");

            var slicers1 = VisualsOfType(visuals1, "slicer");
            slicers1.Select(slicer => string.Join("|", Projections(slicer, "Values")))
                .Should()
                .Equal(
                    "classicdependencypages.PageDisplay",
                    "classicdependencygroups.DependencyGroup",
                    "classicdependencies.DependencyLocation",
                    "classicdependencies.SnapshotScope",
                    "classicdependencies.ReadStatusDisplay");
            var pageSel = slicers1[0].GetProperty("objects").GetProperty("selection")[0].GetProperty("properties");
            Literal(pageSel.GetProperty("singleSelect")).Should().Be("true");
            Literal(pageSel.GetProperty("strictSingleSelect")).Should().Be("true");
            Literal(slicers1[0].GetProperty("objects").GetProperty("general")[0].GetProperty("properties").GetProperty("selfFilterEnabled"))
                .Should()
                .Be("true");

            // Group slicer stays a Dropdown with no default exclusion (SnapshotScope now governs Container background)
            var groupObj = slicers1[1].GetProperty("objects");
            Literal(groupObj.GetProperty("data")[0].GetProperty("properties").GetProperty("mode"))
                .Should()
                .Be("'Dropdown'");
            groupObj.GetProperty("data")[0].GetProperty("properties").TryGetProperty("isInvertedSelectionMode", out _)
                .Should()
                .BeFalse();
            groupObj.TryGetProperty("general", out _).Should().BeFalse();

            // Dependency location slicer excludes SharePoint platform by default
            var locObj = slicers1[2].GetProperty("objects");
            Literal(locObj.GetProperty("data")[0].GetProperty("properties").GetProperty("isInvertedSelectionMode"))
                .Should()
                .Be("true");
            var excludedLocs = locObj.GetProperty("general")[0].GetProperty("properties").GetProperty("filter")
                .GetProperty("filter").GetProperty("Where")[0].GetProperty("Condition").GetProperty("Not")
                .GetProperty("Expression").GetProperty("In");
            excludedLocs.GetProperty("Expressions")[0].GetProperty("Column").GetProperty("Property").GetString()
                .Should()
                .Be("DependencyLocation");
            excludedLocs.GetProperty("Values").EnumerateArray()
                .Select(value => value[0].GetProperty("Literal").GetProperty("Value").GetString())
                .Should()
                .Equal("'SharePoint platform'");

            // Snapshot scope slicer excludes Container background (Features + uncustomized OOB Content types / List views) by default
            var scopeObj = slicers1[3].GetProperty("objects");
            Literal(scopeObj.GetProperty("data")[0].GetProperty("properties").GetProperty("isInvertedSelectionMode"))
                .Should()
                .Be("true");
            var excludedScopes = scopeObj.GetProperty("general")[0].GetProperty("properties").GetProperty("filter")
                .GetProperty("filter").GetProperty("Where")[0].GetProperty("Condition").GetProperty("Not")
                .GetProperty("Expression").GetProperty("In");
            excludedScopes.GetProperty("Expressions")[0].GetProperty("Column").GetProperty("Property").GetString()
                .Should()
                .Be("SnapshotScope");
            excludedScopes.GetProperty("Values").EnumerateArray()
                .Select(value => value[0].GetProperty("Literal").GetProperty("Value").GetString())
                .Should()
                .Equal("'Container background'");

            var openPageTable = VisualsOfType(visuals1, "tableEx").Single();
            Projections(openPageTable, "Values").Should().Equal("classicdependencypages.PageWebUrl");
            Literal(openPageTable.GetProperty("objects").GetProperty("values")[0].GetProperty("properties").GetProperty("urlIcon"))
                .Should()
                .Be("true");

            var treeMatrix = VisualsOfType(visuals1, "pivotTable").Single();
            Title(treeMatrix).Should().Be("'Page composition'");
            Literal(treeMatrix.GetProperty("vcObjects").GetProperty("subTitle")[0].GetProperty("properties").GetProperty("text"))
                .Should()
                .Contain("Click +/- to expand components")
                .And.NotContain("SPOM")
                .And.NotContain("true-containment");
            Projections(treeMatrix, "Rows")
                .Should()
                .Equal(Enumerable.Range(1, 13).Select(i => $"classicpagedependencies.L{i}"));
            Projections(treeMatrix, "Values")
                .Should()
                .Equal(
                    "classicpagedependencies.Matrix role",
                    "classicpagedependencies.Matrix read status",
                    "classicpagedependencies.Matrix pages using",
                    "classicpagedependencies.Matrix URL",
                    "classicpagedependencies.Matrix dependency ID");
            Literal(treeMatrix.GetProperty("objects").GetProperty("values")[0].GetProperty("properties").GetProperty("urlIcon"))
                .Should()
                .Be("true");
            treeMatrix.GetProperty("columnProperties")
                .GetProperty("classicpagedependencies.Matrix URL")
                .GetProperty("displayName")
                .GetString()
                .Should()
                .Be("URL");
            var rowHeaders = treeMatrix.GetProperty("objects").GetProperty("rowHeaders")[0].GetProperty("properties");
            Literal(rowHeaders.GetProperty("stepped")).Should().Be("true");
            Literal(rowHeaders.GetProperty("expandCollapseIcons")).Should().Be("true");
            Literal(treeMatrix.GetProperty("objects").GetProperty("subTotals")[0].GetProperty("properties").GetProperty("rowSubtotals"))
                .Should()
                .Be("true");
            var treeTooltip = treeMatrix.GetProperty("vcObjects").GetProperty("visualTooltip")[0].GetProperty("properties");
            Literal(treeTooltip.GetProperty("show")).Should().Be("true");
            Literal(treeTooltip.GetProperty("type")).Should().Be("'Canvas'");
            Literal(treeTooltip.GetProperty("section")).Should().Be("'ReportSectionCompositionTooltip'");

            // Verify SQLBI ragged-hierarchy guard (BrowseDepth <= MaxNodeDepth) on all 5 Matrix measures and valid XML in docProps/custom.xml
            using (var modelDoc = ReadEmbeddedPageDependenciesTemplate())
            {
                var pdMeasures = GetClassicTable(modelDoc, "classicpagedependencies")
                    .GetProperty("measures")
                    .EnumerateArray()
                    .ToDictionary(m => m.GetProperty("name").GetString(), m => m.GetProperty("expression").GetString());
                pdMeasures.Should().NotContainKey("Matrix order");

                foreach (var measureName in new[] { "Matrix role", "Matrix read status", "Matrix pages using", "Matrix URL", "Matrix dependency ID" })
                {
                    var expr = pdMeasures[measureName];
                    expr.Should()
                        .Contain("BrowseDepth <= MaxNodeDepth")
                        .And.Contain("ISINSCOPE ( classicpagedependencies[L1] )")
                        .And.Contain("ISINSCOPE ( classicpagedependencies[L13] )");
                    if (measureName == "Matrix role")
                    {
                        expr.Should()
                            .Contain("12, MIN ( classicpagedependencies[L12Role] )")
                            .And.Contain("13, MIN ( classicpagedependencies[L13Role] )");
                    }
                    else if (measureName == "Matrix URL")
                    {
                        expr.Should()
                            .Contain("classicdependencies[Url]")
                            .And.Contain("classicdependencies[DependencyKey] = exactKey")
                            .And.Contain("\"https://\"")
                            .And.Contain("\"http://\"")
                            .And.Contain("LEN ( cleanUrl ) > 8")
                            .And.Contain("LEN ( cleanUrl ) > 7");
                    }
                }

                foreach (var measureName in new[] { "Tooltip heading", "Tooltip badge", "Tooltip description", "Tooltip scope and group", "Tooltip footer" })
                {
                    var expr = pdMeasures[measureName];
                    expr.Should()
                        .Contain("BrowseDepth <= MaxNodeDepth")
                        .And.Contain("ISINSCOPE ( classicpagedependencies[L13] )")
                        .And.Contain("BrowseDepth = 0 && ( ISFILTERED ( classicdependencies[DependencyKey] )");
                    if (measureName is "Tooltip heading" or "Tooltip description")
                    {
                        expr.Should()
                            .Contain("12, SELECTEDVALUE ( classicpagedependencies[L12] )")
                            .And.Contain("13, SELECTEDVALUE ( classicpagedependencies[L13] )");
                    }
                }

                pdMeasures["Tooltip badge"].Should()
                    .Contain("Hover any tree level or dependency for its definition");
                pdMeasures["Tooltip description"].Should()
                    .Contain("\"Root SPWeb\"")
                    .And.Contain("\"Master Page Gallery\"")
                    .And.Contain("\"Data SPList\"")
                    .And.Contain("\"Hosting SPList\"")
                    .And.Contain("\"ASPX Page\"")
                    .And.Contain("\"SPFile\"")
                    .And.Contain("\"SPListItem\"")
                    .And.Contain("\"Rich Content\"")
                    .And.Contain("\"ASP.NET Runtime\"")
                    .And.Contain("Hover any group or dependency row for its SharePoint definition.")
                    .And.NotContain("\u00b7");
            }

            using (var stream = typeof(ReportManager).Assembly.GetManifestResourceStream("PnP.Scanning.Core.Scanners.Classic.PageDependenciesReport.pbit"))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                var customXml = archive.GetEntry("docProps/custom.xml");
                customXml.Should().NotBeNull();
                using var xmlStream = customXml.Open();
                var doc = new System.Xml.XmlDocument();
                doc.Load(xmlStream);
                doc.DocumentElement.Should().NotBeNull();
            }

            // Hidden Report Page Tooltip ("Composition tooltip") bound via Tooltip pod (type = 2)
            var tooltipSection = sections.Single(section => section.GetProperty("name").GetString() == "ReportSectionCompositionTooltip");
            tooltipSection.GetProperty("displayName").GetString().Should().Be("Composition tooltip");
            var tooltipCfg = JsonDocument.Parse(tooltipSection.GetProperty("config").GetString()).RootElement;
            tooltipCfg.GetProperty("type").GetInt32().Should().Be(1);
            tooltipCfg.GetProperty("visibility").GetInt32().Should().Be(1);
            var tooltipPods = layout.RootElement.GetProperty("pods").EnumerateArray().ToArray();
            tooltipPods.Should().ContainSingle(pod =>
                pod.GetProperty("boundSection").GetString() == "ReportSectionCompositionTooltip" &&
                pod.GetProperty("type").GetInt32() == 2);

            // Tab 2: Dependency details (preview) — single-dependency impact, clickable URL, references & native drillthrough
            var tab2SectionName = tab2.GetProperty("name").GetString();
            var pods = layout.RootElement.GetProperty("pods").EnumerateArray().ToArray();
            var dtPod = pods.Single(pod => pod.GetProperty("boundSection").GetString() == tab2SectionName);
            dtPod.GetProperty("type").GetInt32().Should().Be(1);
            JsonDocument.Parse(dtPod.GetProperty("config").GetString()).RootElement
                .GetProperty("acceptsFilterContext").GetInt32().Should().Be(1);
            var dtParams = JsonDocument.Parse(dtPod.GetProperty("parameters").GetString()).RootElement.EnumerateArray().ToArray();
            var expectedDtFilters = new[] { "FilterDrillthroughDependencyKey" }
                .Concat(Enumerable.Range(1, 13).Select(lvl => $"FilterDrillthroughL{lvl}"))
                .ToArray();
            var expectedDtProps = new[] { "DependencyKey" }
                .Concat(Enumerable.Range(1, 13).Select(lvl => $"L{lvl}"))
                .ToArray();
            dtParams.Select(p => p.GetProperty("boundFilter").GetString()).Should().Equal(expectedDtFilters);
            dtParams.Select(p => p.GetProperty("fieldExpr").GetProperty("Column").GetProperty("Property").GetString())
                .Should()
                .Equal(expectedDtProps);

            var tab2Cfg = JsonDocument.Parse(tab2.GetProperty("config").GetString()).RootElement;
            tab2Cfg.GetProperty("type").GetInt32().Should().Be(2);
            var tab2Rels = tab2Cfg.GetProperty("relationships").EnumerateArray().ToArray();
            tab2Rels.Should().ContainSingle(rel =>
                rel.GetProperty("source").GetString() == "bd48470f16ef5dfd8888" &&
                rel.GetProperty("target").GetString() == "aeaf8b7de66851428639" &&
                rel.GetProperty("type").GetInt32() == 3);
            foreach (var target in new[]
                     {
                         "2903983492f95fe5a32f",
                         "aeaf8b7de66851428639",
                         "f2c5c44914665614bdc2",
                         "bd48470f16ef5dfd8888",
                         "2903d7fc3ba05f26be42",
                     })
            {
                tab2Rels.Should().ContainSingle(rel =>
                    rel.GetProperty("source").GetString() == "c2535d2bfeb557a6a1cd" &&
                    rel.GetProperty("target").GetString() == target &&
                    rel.GetProperty("type").GetInt32() == 3);
            }
            var tab2Filters = JsonDocument.Parse(tab2.GetProperty("filters").GetString()).RootElement.EnumerateArray().ToArray();
            tab2Filters.Where(flt => flt.GetProperty("howCreated").GetInt32() == 5)
                .Select(flt => flt.GetProperty("name").GetString())
                .Should()
                .Equal(expectedDtFilters);

            var visuals2 = ReadEmbeddedPageDependenciesTabVisuals(DependencyDetailsTab, out _);
            visuals2.Select(visual => visual.GetProperty("visualType").GetString())
                .GroupBy(type => type)
                .ToDictionary(group => group.Key, group => group.Count())
                .Should()
                .BeEquivalentTo(new Dictionary<string, int> { ["textbox"] = 1, ["card"] = 4, ["slicer"] = 4, ["tableEx"] = 3 });

            var text2 = VisualsOfType(visuals2, "textbox").Single().GetRawText();
            text2.Should()
                .Contain(DependencyDetailsTab)
                .And.Contain("Browse below, search by name or Dependency ID, or drill through from Page dependencies.")
                .And.NotContain("search by #");

            VisualsOfType(visuals2, "card").SelectMany(card => Projections(card, "Values"))
                .Should()
                .Equal(
                    "classicdependencypages.Listed pages",
                    "classicdependencies.Dependencies",
                    "classicpagedependencies.Pages using selected",
                    "classicdependencyreferences.References to selected");

            var slicers2 = VisualsOfType(visuals2, "slicer");
            slicers2.Select(slicer => string.Join("|", Projections(slicer, "Values")))
                .Should()
                .Equal(
                    "classicdependencies.TreeItem",
                    "classicdependencies.DependencyKey",
                    "classicdependencygroups.DependencyGroup",
                    "classicdependencies.DependencyLocation");
            Literal(slicers2[0].GetProperty("objects").GetProperty("header")[0].GetProperty("properties").GetProperty("text"))
                .Should()
                .Be("'Name (search)'");
            Literal(slicers2[0].GetProperty("objects").GetProperty("general")[0].GetProperty("properties").GetProperty("selfFilterEnabled"))
                .Should()
                .Be("true");
            Literal(slicers2[1].GetProperty("objects").GetProperty("general")[0].GetProperty("properties").GetProperty("selfFilterEnabled"))
                .Should()
                .Be("true");

            var tables2 = VisualsOfType(visuals2, "tableEx");
            tables2.Select(Title).Should().Equal("'Dependency inventory'", "'Pages using this dependency'", "'References to this dependency'");
            Projections(tables2[0], "Values")
                .Should()
                .Equal(
                    "classicdependencies.TreeItem",
                    "classicpagedependencies.Used by",
                    "classicdependencies.TypeDisplay",
                    "classicdependencies.DependencyLocation",
                    "classicdependencies.ReadStatusDisplay",
                    "classicdependencies.FileCustomizationDisplay",
                    "classicdependencies.LocationPathDisplay",
                    "classicdependencies.DependencyUrl",
                    "classicdependencies.DependencyKey");
            var orderBy = tables2[0].GetProperty("prototypeQuery").GetProperty("OrderBy").EnumerateArray().ToArray();
            orderBy[0].GetProperty("Direction").GetInt32().Should().Be(1);
            orderBy[0].GetProperty("Expression").GetProperty("Column").GetProperty("Property").GetString()
                .Should()
                .Be("DependencyLocation");
            orderBy[1].GetProperty("Direction").GetInt32().Should().Be(2);
            orderBy[1].GetProperty("Expression").GetProperty("Measure").GetProperty("Property").GetString()
                .Should()
                .Be("Used by");
            Literal(tables2[0].GetProperty("objects").GetProperty("values")[0].GetProperty("properties").GetProperty("urlIcon"))
                .Should()
                .Be("true");
            Projections(tables2[1], "Values")
                .Should()
                .Equal(
                    "classicdependencypages.PageDisplay",
                    "classicdependencypages.PageType",
                    "classicpagedependencies.Page applies through",
                    "classicpagedependencies.Page depth");
            Literal(tables2[1].GetProperty("objects").GetProperty("values")[0].GetProperty("properties").GetProperty("wordWrap"))
                .Should()
                .Be("true");
            Projections(tables2[2], "Values")
                .Should()
                .Equal(
                    "classicdependencyreferences.FromName",
                    "classicdependencyreferences.FoundIn",
                    "classicdependencyreferences.Attribute",
                    "classicdependencyreferences.Selected references",
                    "classicdependencyreferences.Line",
                    "classicdependencyreferences.ReferenceAsWritten");
            Literal(tables2[2].GetProperty("objects").GetProperty("values")[0].GetProperty("properties").GetProperty("wordWrap"))
                .Should()
                .Be("true");
        }

        /// <summary>
        /// Every measure in a table or matrix on both Page dependencies tabs is blank for rows the slicers leave out.
        /// </summary>
        [Fact]
        public void ClassicTemplate_Layout_PageDependenciesTableMeasuresAreBlankForRowsTheSlicersLeaveOut()
        {
            using var document = ReadEmbeddedPageDependenciesTemplate();
            var tab1Visuals = ReadEmbeddedPageDependenciesTabVisuals(PageDependenciesTab, out _);
            var tab2Visuals = ReadEmbeddedPageDependenciesTabVisuals(DependencyDetailsTab, out _);
            var measures = new List<string>();
            foreach (var visual in VisualsOfType(tab1Visuals, "pivotTable")
                         .Concat(VisualsOfType(tab1Visuals, "tableEx"))
                         .Concat(VisualsOfType(tab2Visuals, "tableEx")))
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

                    if (rowTables.Length == 0)
                    {
                        var ownerTable = SourceEntity(query, field);
                        expression.Should().StartWith("IF ( COUNTROWS ( " + ownerTable + " ) > 0, ")
                            .And.EndWith(" )");
                    }
                    else
                    {
                        rowTables.Should().Contain(table =>
                            expression.StartsWith("IF ( COUNTROWS ( " + table + " ) > 0, ", StringComparison.Ordinal) &&
                            expression.EndsWith(" )", StringComparison.Ordinal));
                    }
                    measures.Add(name);
                }
            }

            measures.Should().Equal(
                "Matrix role",
                "Matrix read status",
                "Matrix pages using",
                "Matrix URL",
                "Matrix dependency ID",
                "Used by",
                "Page applies through",
                "Page depth",
                "Selected references");
        }

        /// <summary>Both tabs and their hover tooltip state facts only: no title, label, text or tooltip measure gives a verdict.</summary>
        [Fact]
        public void ClassicTemplate_Layout_PageDependenciesTabStatesFactsOnly()
        {
            ReadEmbeddedPageDependenciesTabVisuals(PageDependenciesTab, out var configs1);
            ReadEmbeddedPageDependenciesTabVisuals(DependencyDetailsTab, out var configs2);
            ReadEmbeddedPageDependenciesTabVisuals("Composition tooltip", out var configsTip);
            using var model = ReadEmbeddedPageDependenciesTemplate();
            var tooltipMeasures = string.Join(
                "\n",
                GetClassicTable(model, "classicpagedependencies")
                    .GetProperty("measures")
                    .EnumerateArray()
                    .Where(m => m.GetProperty("name").GetString().StartsWith("Tooltip ", StringComparison.Ordinal))
                    .Select(m => m.GetProperty("expression").GetString()));

            tooltipMeasures.Should().Contain("Microsoft Learn");
            (configs1 + "\n" + configs2 + "\n" + configsTip + "\n" + tooltipMeasures).Should()
                .NotMatchRegex(@"(?i)\b(blocked|unsupported|supported|risky|risk|deprecated|ready|verdict|finding)\b")
                .And.NotMatchRegex(@"(?i)\b(SPOM|1P)\b|true-containment");
        }

        /// <summary>Both authoring copies (Classic and PageDependencies) match their embedded shipped templates byte for byte.</summary>
        [Fact]
        public void ClassicTemplates_AreTheSameFile()
        {
            foreach (var (resourceName, fixtureName) in new[]
                     {
                         ("PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit", "ClassicAssessmentReport.pbit"),
                         ("PnP.Scanning.Core.Scanners.Classic.PageDependenciesReport.pbit", "PageDependenciesReport.pbit"),
                     })
            {
                using var embedded = typeof(ReportManager).Assembly.GetManifestResourceStream(resourceName);
                embedded.Should().NotBeNull();
                using var bytes = new MemoryStream();
                embedded.CopyTo(bytes);
                var authoringCopy = Path.Combine(AppContext.BaseDirectory, "Fixtures", fixtureName);

                File.ReadAllBytes(authoringCopy).Should().Equal(bytes.ToArray());
            }
        }

        /// <summary>
        /// The model, the layout with each visual and the diagram of both shipped templates are UTF-16 JSON, and the
        /// templates carry no document properties.
        /// </summary>
        [Fact]
        public void ClassicTemplate_EveryJsonPartParses()
        {
            foreach (var resourceName in new[]
                     {
                         "PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit",
                         "PnP.Scanning.Core.Scanners.Classic.PageDependenciesReport.pbit",
                     })
            {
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
        /// The rewrite of the dedicated PageDependenciesReport template points every Page dependencies table at the
        /// export folder with the export delimiter, and leaves the model valid JSON.
        /// </summary>
        [Fact]
        public void RewriteDataLocationsInPbit_ClassicTemplate_PageDependencyTablesReadTheExport()
        {
            var dir = NewTempDir();
            try
            {
                var pbit = ReportManager.CreatePageDependenciesPowerBiReport(dir, ";");
                Path.GetFileName(pbit).Should().Be("PageDependenciesReport.pbit");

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

        private static JsonDocument ReadEmbeddedClassicTemplate() =>
            ReadEmbeddedTemplate("PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit");

        private static JsonDocument ReadEmbeddedPageDependenciesTemplate() =>
            ReadEmbeddedTemplate("PnP.Scanning.Core.Scanners.Classic.PageDependenciesReport.pbit");

        private static JsonDocument ReadEmbeddedTemplate(string resourceName)
        {
            using var pbit = typeof(ReportManager).Assembly.GetManifestResourceStream(resourceName);
            pbit.Should().NotBeNull();
            return JsonDocument.Parse(ReadDataModelSchema(pbit));
        }

        private const string PageDependenciesTab = "Page dependencies (preview)";
        private const string DependencyDetailsTab = "Dependency details (preview)";

        private static JsonDocument ReadEmbeddedPageDependenciesLayout() =>
            ReadEmbeddedLayout("PnP.Scanning.Core.Scanners.Classic.PageDependenciesReport.pbit");

        private static JsonDocument ReadEmbeddedLayout(string resourceName)
        {
            using var pbit = typeof(ReportManager).Assembly.GetManifestResourceStream(resourceName);
            pbit.Should().NotBeNull();
            using var archive = new ZipArchive(pbit, ZipArchiveMode.Read);
            var entry = archive.GetEntry("Report/Layout");
            entry.Should().NotBeNull();
            using var reader = new StreamReader(entry.Open(), Encoding.Unicode);
            return JsonDocument.Parse(reader.ReadToEnd());
        }

        // Returns the visuals of one report tab in their order on the tab, and their configurations as one text.
        private static JsonElement[] ReadEmbeddedPageDependenciesTabVisuals(string displayName, out string configs)
        {
            configs = ReadEmbeddedTabVisuals("PnP.Scanning.Core.Scanners.Classic.PageDependenciesReport.pbit", displayName);
            using var layout = ReadEmbeddedPageDependenciesLayout();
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
        private static string ReadEmbeddedClassicTabVisuals(string displayName) =>
            ReadEmbeddedTabVisuals("PnP.Scanning.Core.Scanners.Classic.ClassicAssessmentReport.pbit", displayName);

        private static string ReadEmbeddedTabVisuals(string resourceName, string displayName)
        {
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