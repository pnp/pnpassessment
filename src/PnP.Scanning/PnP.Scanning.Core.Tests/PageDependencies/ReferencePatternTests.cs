#nullable enable
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.RegularExpressions;
using PnP.Scanning.Core.PageDependencies;
using Xunit;

namespace PnP.Scanning.Core.Tests.PageDependencies;

/// <summary>Proves the shipped patterns and type table use only the customer words the Page dependencies tab shows.</summary>
public sealed class ReferencePatternTests
{
    private static readonly Regex PrototypeWords = new(
        @"\b(ingredient|famil(y|ies)|node|edge|kind|place)s?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The embedded pattern file loads, has a version, and every pattern names a known 'found in' value and type.</summary>
    [Fact]
    public void Embedded_patterns_load_with_a_version_and_known_values()
    {
        ReferencePatterns patterns = ReferencePatterns.Embedded;

        Assert.Equal(1, patterns.Version);
        Assert.Equal(130, patterns.All.Count);
        Assert.All(patterns.All, pattern =>
        {
            Assert.Contains(pattern.FoundIn, FoundInValues.Matched);
            Assert.True(DependencyTypeTable.Contains(pattern.Yields), pattern.Yields);
            Assert.False(string.IsNullOrWhiteSpace(pattern.On));
            Assert.False(string.IsNullOrWhiteSpace(pattern.Attribute));
        });
        Assert.Equal(
            patterns.All.Count,
            patterns.All.Select(pattern => (pattern.FoundIn, pattern.On.ToLowerInvariant(), pattern.Attribute.ToLowerInvariant(), pattern.Yields, pattern.Only))
                .Distinct().Count());
        Assert.All(FoundInValues.Matched, value => Assert.Contains(patterns.All, pattern => pattern.FoundIn == value));
    }

    /// <summary>Only the Content Editor content link reads a file's text, and other pages are linked, not read.</summary>
    [Fact]
    public void Only_the_content_editor_link_reads_text_and_page_links_are_recorded()
    {
        ReferencePattern reads = Assert.Single(ReferencePatterns.Embedded.All, pattern => pattern.ReadsText);
        Assert.Equal(("Web part property", "ContentEditorWebPart", "ContentLink"), (reads.FoundIn, reads.On, reads.Attribute));

        ReferencePattern link = Assert.Single(
            ReferencePatterns.Embedded.All,
            pattern => pattern.Yields == DependencyTypes.Link && pattern.FoundIn == FoundInValues.HtmlAttribute);
        Assert.Equal(("HTML attribute", "a", "href", ".aspx"), (link.FoundIn, link.On, link.Attribute, link.Only));
        Assert.True(link.Accepts("Other.aspx?x=1"));
        Assert.True(link.Accepts("<% $SPUrl:~site/Pages/Target.aspx?id=2#top %>"));
        Assert.False(link.Accepts("Guide.pdf"));
        Assert.False(link.Accepts("<% $SPUrl:~site/docs/Guide.pdf %>"));
    }

    /// <summary>The pattern file and the vocabulary carry no word of the prototype the patterns came from.</summary>
    [Fact]
    public void Pattern_file_and_vocabulary_use_customer_words_only()
    {
        using Stream stream = typeof(ReferencePatterns).Assembly.GetManifestResourceStream(ReferencePatterns.ResourceName)!;
        using StreamReader reader = new(stream, Encoding.UTF8);
        string text = reader.ReadToEnd();
        Assert.DoesNotMatch(PrototypeWords, text);

        IEnumerable<string> words = DependencyGroups.All
            .Concat(DependencyTypeTable.All.Select(entry => entry.Type))
            .Concat(FoundInValues.All)
            .Concat(Enum.GetNames<Origin>())
            .Concat(Enum.GetNames<ReadState>());
        Assert.All(words, word => Assert.DoesNotMatch(PrototypeWords, word));
    }

    /// <summary>
    /// Only a JSLink value names several files, separated by a bar. A bar in any other value, such as the query of a
    /// font address, separates nothing. A value with spaces around it is still accepted by the extension it ends in.
    /// </summary>
    [Fact]
    public void Only_JSLink_values_name_several_files()
    {
        ReferencePattern[] several = ReferencePatterns.Embedded.All.Where(pattern => pattern.Separator is not null).ToArray();
        Assert.Equal(new[] { "JSLink", "JSLink", "JSLink", "JSLink" }, several.Select(pattern => pattern.Attribute).ToArray());
        Assert.All(several, pattern => Assert.Equal("|", pattern.Separator));

        const string fonts = "https://fonts.contoso-cdn.example/css?fonts=Open+Sans|Roboto";
        ReferencePattern link = Assert.Single(
            ReferencePatterns.Embedded.All,
            pattern => pattern.FoundIn == FoundInValues.HtmlAttribute && pattern.On == "link");
        FoundReference font = Assert.Single(ReferenceValues.Expand(link, fonts, fonts, 3));
        Assert.Equal(fonts, font.Value);

        ReferencePattern jsLink = several[0];
        Assert.Equal(
            new[] { "~site/a.js", "~site/b.js" },
            ReferenceValues.Expand(jsLink, "~site/a.js | ~site/b.js", "~site/a.js | ~site/b.js", 0).Select(found => found.Value).ToArray());

        ReferencePattern file = Assert.Single(
            ReferencePatterns.Embedded.All,
            pattern => pattern.On == "a" && pattern.Yields == DependencyTypes.File);
        Assert.True(file.Accepts(" Guide.pdf "));
        Assert.False(file.Accepts(" Guide.aspx "));
    }

    /// <summary>
    /// Only the master page settings of a web are paths as SharePoint gives them, decoded. Every other value is a path
    /// as markup or a setting writes it.
    /// </summary>
    [Fact]
    public void Only_master_page_settings_are_paths_as_SharePoint_gives_them()
    {
        ReferencePattern[] decoded = ReferencePatterns.Embedded.All.Where(pattern => pattern.Decoded).ToArray();

        Assert.Equal(new[] { "MasterUrl", "CustomMasterUrl" }, decoded.Select(pattern => pattern.Attribute).ToArray());
        Assert.All(decoded, pattern => Assert.Equal(FoundInValues.WebSetting, pattern.FoundIn));
    }

    /// <summary>
    /// A value that names no path wherever it is written, such as an image written inline as a data: URL, a script or
    /// a mail address, is no reference: the scan lets it go at once and holds none of its text.
    /// </summary>
    [Theory]
    [InlineData("data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==")]
    [InlineData(" DATA:image/svg+xml;utf8,<svg/>")]
    [InlineData("javascript:void(0)")]
    [InlineData("mailto:team@contoso.com")]
    public void A_value_that_names_no_path_is_no_reference(string value)
    {
        ReferencePattern image = Assert.Single(
            ReferencePatterns.Embedded.All,
            pattern => pattern.FoundIn == FoundInValues.HtmlAttribute && pattern.On == "img");

        Assert.Empty(ReferenceValues.Expand(image, value, value, 1));
        Assert.Empty(MarkupScanner.Scan("<img src=\"" + value + "\" />", ReferencePatterns.Embedded));
    }

    /// <summary>The type table holds the types of the plan, each in a known group, in precedence order.</summary>
    [Fact]
    public void Type_table_holds_every_type_in_a_known_group()
    {
        string[] expected =
        [
            "Page", "Master page", "Page layout", "User control", "Page handler", "Assembly", "Web part zone",
            "Web part", "HTML content", "File", "Link", "List or library", "List view", "Content type", "Column",
            "Web", "Site collection", "Web setting", "Navigation menu", "Feature", "Custom action"
        ];
        Assert.Equal(expected, DependencyTypeTable.All.Select(entry => entry.Type).ToArray());
        Assert.All(DependencyTypeTable.All, entry => Assert.Contains(entry.Group, DependencyGroups.All));
        Assert.Equal(
            DependencyGroups.All.OrderBy(group => group, StringComparer.Ordinal).ToArray(),
            DependencyTypeTable.All.Select(entry => entry.Group).Distinct().OrderBy(group => group, StringComparer.Ordinal).ToArray());
        Assert.All(
            DependencyTypeTable.All.Where(entry => entry.Address == AddressForm.Inside),
            entry => Assert.False(string.IsNullOrEmpty(entry.Segment), entry.Type));
        Assert.Throws<ArgumentException>(() => DependencyTypeTable.Get("Unknown"));
    }

    /// <summary>A pattern that names a type outside the table is refused when the patterns load.</summary>
    [Fact]
    public void Pattern_file_with_an_unknown_type_is_refused()
    {
        using MemoryStream json = new(Encoding.UTF8.GetBytes(
            "{\"version\":1,\"patterns\":[{\"foundIn\":\"HTML attribute\",\"on\":\"img\",\"attribute\":\"src\",\"yields\":\"Picture\"}]}"));
        Assert.Throws<InvalidDataException>(() => ReferencePatterns.Parse(json));
    }

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => field.GetValue(null))
        .OfType<OpCode>()
        .DistinctBy(code => code.Value)
        .ToDictionary(code => code.Value);

    /// <summary>
    /// The walk's types and the analysis read nothing online and touch no storage, services or authentication: neither
    /// their signatures nor their code (what it calls, the types it names, its locals and the errors it catches) use a
    /// type of those. The collection side of page analysis, which does, is in the namespace PageDependencies.Collection
    /// and is not checked here.
    /// </summary>
    [Fact]
    public void Walk_library_has_no_online_storage_or_service_dependencies()
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                 BindingFlags.Static | BindingFlags.DeclaredOnly;
        Type[] types = typeof(DependencyWalk).Assembly.GetTypes()
            .Where(type =>
                type.Namespace is "PnP.Scanning.Core.PageDependencies" or "PnP.Scanning.Core.PageDependencies.Analysis")
            .ToArray();
        Assert.Contains(types, type => type == typeof(DependencyWalk));
        Assert.Contains(types, type => type.Namespace == "PnP.Scanning.Core.PageDependencies.Analysis");

        IEnumerable<Type> used = types.SelectMany(type =>
            type.GetFields(all).Select(field => field.FieldType)
                .Concat(type.GetProperties(all).Select(property => property.PropertyType))
                .Concat(type.GetMethods(all).SelectMany(method =>
                    method.GetParameters().Select(parameter => parameter.ParameterType).Append(method.ReturnType)))
                .Concat(type.GetConstructors(all).SelectMany(constructor =>
                    constructor.GetParameters().Select(parameter => parameter.ParameterType))))
            .Concat(types.SelectMany(type => Code(type, all)).SelectMany(method => UsedInBody(method)))
            .ToList();
        string[] forbidden =
        [
            "PnP.Core.", "Microsoft.SharePoint", "System.Net.Http", "PnP.Scanning.Core.Storage",
            "PnP.Scanning.Core.Services", "PnP.Scanning.Core.Authentication", "PnP.Scanning.Core.Pipeline.Collection",
            "PnP.Scanning.Core.ClassicPages.Collection", "PnP.Scanning.Core.ClassicPages.Compatibility",
            "Microsoft.EntityFrameworkCore", "Microsoft.Data.Sqlite"
        ];
        string[] offending = used.SelectMany(Unwrap)
            .Select(type => type.FullName ?? type.Name)
            .Distinct()
            .Where(name => forbidden.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(offending);
        Assert.Contains(typeof(MarkupScanner), used);
    }

    // Every method, constructor and type initializer a type declares.
    private static IEnumerable<MethodBase> Code(Type type, BindingFlags all)
    {
        foreach (MethodInfo method in type.GetMethods(all))
            yield return method;
        foreach (ConstructorInfo constructor in type.GetConstructors(all))
            yield return constructor;
        if (type.TypeInitializer is ConstructorInfo initializer)
            yield return initializer;
    }

    // The types the code of a method uses: what it calls, reads, writes or creates, the types it names, its locals and
    // the errors it catches.
    private static List<Type> UsedInBody(MethodBase method)
    {
        List<Type> used = [];
        MethodBody? body = method.GetMethodBody();
        if (body is null)
            return used;

        used.AddRange(body.LocalVariables.Select(local => local.LocalType));
        used.AddRange(body.ExceptionHandlingClauses
            .Where(clause => clause.Flags == ExceptionHandlingClauseOptions.Clause)
            .Select(clause => clause.CatchType)
            .OfType<Type>());

        byte[] il = body.GetILAsByteArray() ?? [];
        Type[] typeArguments = method.DeclaringType is { IsGenericType: true } declaring
            ? declaring.GetGenericArguments()
            : Type.EmptyTypes;
        Type[] methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : Type.EmptyTypes;
        int at = 0;
        while (at < il.Length)
        {
            bool twoBytes = il[at] == 0xFE;
            short value = twoBytes ? unchecked((short)(0xFE00 | il[at + 1])) : il[at];
            at += twoBytes ? 2 : 1;
            OpCode code = OpCodesByValue[value];
            if (code.OperandType is OperandType.InlineField or OperandType.InlineMethod or OperandType.InlineTok or
                OperandType.InlineType)
            {
                try
                {
                    MemberInfo? member = method.Module.ResolveMember(BitConverter.ToInt32(il, at), typeArguments, methodArguments);
                    if (member is Type named)
                        used.Add(named);
                    else if (member?.DeclaringType is Type declaringType)
                        used.Add(declaringType);
                    if (member is FieldInfo field)
                        used.Add(field.FieldType);
                }
                catch (ArgumentException)
                {
                    // A token this method's generic context cannot resolve names nothing this test checks.
                }
            }

            at += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, at),
                _ => 4
            };
        }

        return used;
    }

    private static IEnumerable<Type> Unwrap(Type type)
    {
        yield return type;
        if (type.HasElementType && type.GetElementType() is Type element)
        {
            foreach (Type inner in Unwrap(element))
                yield return inner;
        }

        if (type.IsGenericType)
        {
            foreach (Type argument in type.GetGenericArguments())
            {
                foreach (Type inner in Unwrap(argument))
                    yield return inner;
            }
        }
    }
}
