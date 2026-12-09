using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Xml.Linq;
using Xunit;

namespace EpiInfo.Domain.Tests.Architecture;

/// <summary>Locates the repository root: the nearest directory at or above the test output that holds the solution.</summary>
internal static class RepositoryRoot
{
    public const string SolutionFileName = "EpiInfo.Web.sln";

    private static readonly Lazy<string> Root = new(Locate, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Returns the full path of the directory holding <see cref="SolutionFileName"/>.</summary>
    /// <exception cref="InvalidOperationException">No directory at or above the test output holds the solution.</exception>
    public static string Find() => Root.Value;

    private static string Locate()
    {
        var start = AppContext.BaseDirectory;
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, SolutionFileName)))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"No directory at or above '{start}' contains {SolutionFileName}.");
    }
}

/// <summary>The references one project of the solution may declare.</summary>
/// <param name="RelativePath">The project file, repository-relative with <c>/</c> separators.</param>
/// <param name="Sdk">The only MSBuild SDK the project may use.</param>
/// <param name="ProjectReferences">The projects it may reference, repository-relative with <c>/</c> separators.</param>
/// <param name="Packages">The package ids it may reference; versions come from Directory.Packages.props.</param>
/// <param name="FrameworkReferences">The shared frameworks it may reference.</param>
internal sealed record ProjectRule(
    string RelativePath,
    string Sdk,
    IReadOnlyList<string> ProjectReferences,
    IReadOnlyList<string> Packages,
    IReadOnlyList<string> FrameworkReferences)
{
    public string Name => Path.GetFileNameWithoutExtension(RelativePath);
}

/// <summary>The project graph of the solution: one row per project, and nothing outside a row is allowed.</summary>
internal static class ProjectRules
{
    private const string Sdk = "Microsoft.NET.Sdk";
    private const string WebSdk = "Microsoft.NET.Sdk.Web";

    private const string Domain = "src/EpiInfo.Domain/EpiInfo.Domain.csproj";
    private const string CheckCode = "src/EpiInfo.CheckCode/EpiInfo.CheckCode.csproj";
    private const string Data = "src/EpiInfo.Data/EpiInfo.Data.csproj";
    private const string Api = "src/EpiInfo.Api/EpiInfo.Api.csproj";

    private const string SqlClient = "Microsoft.Data.SqlClient";
    private const string Dapper = "Dapper";
    private const string Coverage = "coverlet.collector";

    // Declared before All: static initializers run in text order.
    private static readonly string[] TestPackages = ["Microsoft.NET.Test.Sdk", "xunit", "xunit.runner.visualstudio"];

    /// <summary>The eight projects of the solution. No row allows a <c>Reference</c> item.</summary>
    public static IReadOnlyList<ProjectRule> All { get; } =
    [
        new(Domain, Sdk, [], [], []),
        new(CheckCode, Sdk, [Domain], [], []),
        new(Data, Sdk, [Domain], [SqlClient, Dapper], []),
        new(Api, WebSdk, [Domain, Data, CheckCode], ["Microsoft.AspNetCore.OpenApi"], []),
        new("tests/EpiInfo.Domain.Tests/EpiInfo.Domain.Tests.csproj", Sdk, [Domain], [.. TestPackages, Coverage], []),
        new("tests/EpiInfo.CheckCode.Tests/EpiInfo.CheckCode.Tests.csproj", Sdk, [CheckCode], [.. TestPackages, Coverage], []),
        new("tests/EpiInfo.Data.Tests/EpiInfo.Data.Tests.csproj", Sdk, [Data], [.. TestPackages], []),
        new("tests/EpiInfo.Api.Tests/EpiInfo.Api.Tests.csproj", Sdk, [Api], [.. TestPackages, SqlClient, Dapper], ["Microsoft.AspNetCore.App"]),
    ];

    /// <summary>Returns the row of a project, named repository-relative with <c>/</c> separators.</summary>
    /// <exception cref="ArgumentException">No row names the project.</exception>
    public static ProjectRule For(string relativePath) =>
        All.FirstOrDefault(rule => string.Equals(rule.RelativePath, relativePath, StringComparison.Ordinal))
        ?? throw new ArgumentException($"No project rule names '{relativePath}'.", nameof(relativePath));
}

/// <summary>
/// Checks one project file against its row. Pure: it reads only the given document and resolves paths in memory.
/// Elements are matched by local name, so old-style projects in the MSBuild 2003 XML namespace are read too.
/// </summary>
internal static class ProjectFileChecker
{
    private const string AllowedTargetFramework = "net10.0";

    private static readonly char[] PathSeparators = ['/', '\\'];
    private static readonly string[] BarredPrefixes = ["System.Windows.Forms", "System.Drawing", "Epi."];
    private static readonly string[] BarredNames = ["EpiInfo.Plugin", "GoldParserEngine", "CalithaLib"];
    private static readonly string[] StrippedExtensions = [".dll", ".exe", ".csproj", ".vbproj", ".nupkg"];

    /// <summary>Returns every violation as <c>"&lt;relativePath&gt;: &lt;description&gt;"</c>, or an empty list.</summary>
    public static IReadOnlyList<string> Check(string relativePath, XDocument project, ProjectRule rule, string repositoryRoot)
    {
        var fullPath = Path.GetFullPath(Path.Combine(repositoryRoot, relativePath));
        var projectDirectory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException($"'{relativePath}' names no file below '{repositoryRoot}'.", nameof(relativePath));

        var descriptions = new List<string>();
        if (project.Root is not { } root || !Is(root, "Project"))
        {
            descriptions.Add($"root element is '{project.Root?.Name.LocalName}', not Project");
        }
        else
        {
            CheckSdks(root, rule, descriptions);
            CheckItems(root, rule, repositoryRoot, projectDirectory, descriptions);
            CheckProperties(root, descriptions);
        }

        return descriptions.Distinct(StringComparer.Ordinal).Select(description => $"{relativePath}: {description}").ToList();
    }

    private static void CheckSdks(XElement root, ProjectRule rule, List<string> descriptions)
    {
        var declared = SplitList(root.Attribute("Sdk")?.Value).ToList();
        foreach (var element in root.Descendants())
        {
            if (Is(element, "Sdk"))
            {
                declared.AddRange(SplitList(element.Attribute("Name")?.Value));
            }
            else if (Is(element, "Import"))
            {
                declared.AddRange(SplitList(element.Attribute("Sdk")?.Value));
            }
        }

        // An SDK may carry a version after '/', as in Microsoft.NET.Sdk/10.0.100.
        var names = declared
            .Select(sdk => sdk.Split('/', 2)[0].Trim())
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (names.Count == 0)
        {
            descriptions.Add($"declares no SDK (expected {rule.Sdk})");
        }

        foreach (var name in names.Where(name => !string.Equals(name, rule.Sdk, StringComparison.OrdinalIgnoreCase)))
        {
            descriptions.Add($"SDK '{name}' is not allowed (expected {rule.Sdk})");
        }
    }

    private static void CheckItems(
        XElement root, ProjectRule rule, string repositoryRoot, string projectDirectory, List<string> descriptions)
    {
        var allowedProjects = rule.ProjectReferences.Select(allowed => Resolve(repositoryRoot, allowed)).ToList();

        foreach (var item in root.Descendants().Where(element => element.Parent is { } parent && Is(parent, "ItemGroup")))
        {
            var itemType = item.Name.LocalName;

            // Remove names what an item drops, never what it adds, so only Include and Update are read.
            var values = SplitList(item.Attribute("Include")?.Value).Concat(SplitList(item.Attribute("Update")?.Value));
            foreach (var value in values)
            {
                if (Is(item, "ProjectReference"))
                {
                    if (value.Contains("$(", StringComparison.Ordinal))
                    {
                        descriptions.Add($"ProjectReference '{value}' cannot be resolved (it uses an MSBuild property)");
                    }
                    else if (!allowedProjects.Contains(Resolve(projectDirectory, value), StringComparer.OrdinalIgnoreCase))
                    {
                        descriptions.Add($"ProjectReference '{value}' is outside the allowed row");
                    }
                }
                else if (Is(item, "PackageReference") && !rule.Packages.Contains(value, StringComparer.OrdinalIgnoreCase))
                {
                    descriptions.Add($"PackageReference '{value}' is outside the allowed row");
                }
                else if (Is(item, "FrameworkReference")
                    && !rule.FrameworkReferences.Contains(value, StringComparer.OrdinalIgnoreCase))
                {
                    descriptions.Add($"FrameworkReference '{value}' is outside the allowed row");
                }
                else if (Is(item, "Reference"))
                {
                    descriptions.Add($"Reference '{value}': Reference items are not allowed");
                }

                if (FindBarredComponent(value) is { } barred)
                {
                    descriptions.Add($"{itemType} '{value}' names a barred component ({barred})");
                }
            }

            // A HintPath reaches a legacy binary (..\Epi.Core\GoldParserEngine.dll) whatever the item is named.
            var hintPaths = item.Elements()
                .Where(metadata => Is(metadata, "HintPath"))
                .Select(metadata => (string?)metadata.Value)
                .Append(item.Attribute("HintPath")?.Value)
                .SelectMany(SplitList);
            foreach (var hintPath in hintPaths)
            {
                if (FindBarredComponent(hintPath) is { } barred)
                {
                    descriptions.Add($"{itemType} HintPath '{hintPath}' names a barred component ({barred})");
                }
            }
        }
    }

    private static void CheckProperties(XElement root, List<string> descriptions)
    {
        var properties = root.Descendants()
            .Where(element => element.Parent is { } parent && Is(parent, "PropertyGroup"))
            .Select(element => (Element: element, Value: element.Value.Trim()))
            .ToList();

        foreach (var (element, value) in properties)
        {
            if ((Is(element, "UseWindowsForms") || Is(element, "UseWPF"))
                && !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
            {
                descriptions.Add($"{element.Name.LocalName} is '{value}' (Windows desktop UI frameworks are not allowed)");
            }
            else if (Is(element, "TargetFrameworks"))
            {
                descriptions.Add($"TargetFrameworks '{value}' is not allowed (set TargetFramework to {AllowedTargetFramework})");
            }
        }

        var targetFrameworks = ValuesOf(properties, "TargetFramework");
        if (targetFrameworks.Count == 0)
        {
            descriptions.Add($"declares no TargetFramework (expected {AllowedTargetFramework})");
        }

        foreach (var value in targetFrameworks.Where(
            value => !string.Equals(value, AllowedTargetFramework, StringComparison.OrdinalIgnoreCase)))
        {
            descriptions.Add($"TargetFramework '{value}' is not allowed (expected {AllowedTargetFramework})");
        }

        var nullable = ValuesOf(properties, "Nullable");
        if (nullable.Count == 0)
        {
            descriptions.Add("declares no Nullable (expected enable)");
        }

        foreach (var value in nullable.Where(value => !string.Equals(value, "enable", StringComparison.OrdinalIgnoreCase)))
        {
            descriptions.Add($"Nullable '{value}' is not allowed (expected enable)");
        }

        var nullableWarningsFail = ValuesOf(properties, "WarningsAsErrors")
            .SelectMany(SplitList)
            .Contains("nullable", StringComparer.OrdinalIgnoreCase);
        if (!nullableWarningsFail)
        {
            descriptions.Add("declares no WarningsAsErrors that includes nullable");
        }
    }

    private static List<string> ValuesOf(IEnumerable<(XElement Element, string Value)> properties, string name) =>
        properties.Where(property => Is(property.Element, name)).Select(property => property.Value).ToList();

    private static string? FindBarredComponent(string value)
    {
        // The assembly name is the text before the first ',' of "CalithaLib, Version=1.13..., PublicKeyToken=...".
        var assemblyName = value.Split(',', 2)[0];
        foreach (var segment in assemblyName.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (segment.EndsWith(".cgt", StringComparison.OrdinalIgnoreCase))
            {
                return segment;
            }

            var extension = StrippedExtensions.FirstOrDefault(
                candidate => segment.Length > candidate.Length && segment.EndsWith(candidate, StringComparison.OrdinalIgnoreCase));
            var stem = extension is null ? segment : segment[..^extension.Length];
            if (IsBarredName(segment) || IsBarredName(stem))
            {
                return stem;
            }
        }

        return null;
    }

    private static bool IsBarredName(string name) =>
        BarredPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        || BarredNames.Any(barred => string.Equals(name, barred, StringComparison.OrdinalIgnoreCase));

    private static string Resolve(string baseDirectory, string path)
    {
        var normalised = path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        return Path.GetFullPath(Path.Combine(baseDirectory, normalised));
    }

    private static IEnumerable<string> SplitList(string? value) =>
        (value ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool Is(XElement element, string localName) =>
        string.Equals(element.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Checks the restored package graph of one project, transitive packages included, for ORM packages.</summary>
internal static class AssetsChecker
{
    /// <summary>ORM package id prefixes. <c>Dapper</c> itself is allowed; only its ORM extension is barred.</summary>
    public static IReadOnlyList<string> BarredPackagePrefixes { get; } =
    [
        "Microsoft.EntityFrameworkCore",
        "EntityFramework",
        "NHibernate",
        "linq2db",
        "ServiceStack.OrmLite",
        "RepoDb",
        "PetaPoco",
        "Dapper.Contrib",
    ];

    /// <summary>Returns every barred library of an <c>obj/project.assets.json</c> document, or an empty list.</summary>
    public static IReadOnlyList<string> Check(string projectName, JsonDocument assets)
    {
        var root = assets.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("libraries", out var libraries)
            || libraries.ValueKind != JsonValueKind.Object)
        {
            return [$"{projectName}: project.assets.json holds no libraries object"];
        }

        var messages = new List<string>();
        foreach (var library in libraries.EnumerateObject())
        {
            // Keys are "<id>/<version>", for example Dapper/2.1.100.
            var id = library.Name.Split('/', 2)[0];
            var prefix = BarredPackagePrefixes.FirstOrDefault(
                barred => id.StartsWith(barred, StringComparison.OrdinalIgnoreCase));
            if (prefix is not null)
            {
                messages.Add($"{projectName}: restored library '{library.Name}' is a barred ORM package ({prefix}*)");
            }
        }

        return messages;
    }
}

/// <summary>
/// The project-file guard: every project of EpiInfo.Web.sln declares exactly the references of its row, targets
/// net10.0 with nullable warnings as errors, and restores no ORM package; legacy projects stay out of the solution.
/// </summary>
public sealed class ProjectReferenceTests
{
    private const string DomainProject = "src/EpiInfo.Domain/EpiInfo.Domain.csproj";
    private const string CheckCodeProject = "src/EpiInfo.CheckCode/EpiInfo.CheckCode.csproj";
    private const string CleanProperties =
        "<TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable>"
        + "<WarningsAsErrors>nullable</WarningsAsErrors><ImplicitUsings>enable</ImplicitUsings>";
    private const string SdkAttribute = " Sdk=\"Microsoft.NET.Sdk\"";

    // The inline projects are checked against this root in memory only; nothing is read or written there.
    private static readonly string DetachedRoot = Path.Combine(Path.GetTempPath(), "guard-root");

    public static IEnumerable<object[]> Projects => ProjectRules.All.Select(r => new object[] { r.RelativePath });

    [Theory, MemberData(nameof(Projects))]
    public void ProjectFileMatchesItsRow(string relativePath)
    {
        var root = RepositoryRoot.Find();
        var path = Path.Combine(root, relativePath);
        if (!File.Exists(path))
        {
            Assert.Fail($"{relativePath} is missing");
        }

        var document = XDocument.Load(path);
        var messages = ProjectFileChecker.Check(relativePath, document, ProjectRules.For(relativePath), root);

        Assert.True(messages.Count == 0, string.Join(Environment.NewLine, messages));
    }

    [Theory, MemberData(nameof(Projects))]
    public void RestoredGraphHoldsNoOrm(string relativePath)
    {
        var rule = ProjectRules.For(relativePath);
        var path = Path.Combine(
            RepositoryRoot.Find(), Path.GetDirectoryName(relativePath) ?? string.Empty, "obj", "project.assets.json");
        if (!File.Exists(path))
        {
            Assert.Fail($"{path} is missing; run dotnet restore EpiInfo.Web.sln");
        }

        using var assets = JsonDocument.Parse(File.ReadAllText(path));
        var messages = AssetsChecker.Check(rule.Name, assets);

        Assert.True(messages.Count == 0, string.Join(Environment.NewLine, messages));
    }

    [Fact]
    public void SolutionListsExactlyTheEightProjects()
    {
        var solution = Path.Combine(RepositoryRoot.Find(), RepositoryRoot.SolutionFileName);

        // A project line reads: Project("{type}") = "Name", "relative\path.csproj", "{guid}". Solution folders
        // (src, tests) repeat their name as the path and so never end in .csproj.
        var listed = File.ReadLines(solution)
            .Select(line => line.TrimStart())
            .Where(line => line.StartsWith("Project(", StringComparison.Ordinal))
            .Select(line => line[(line.IndexOf('=', StringComparison.Ordinal) + 1)..].Split('"'))
            .Where(parts => parts.Length > 3)
            .Select(parts => parts[3].Trim().Replace('\\', '/'))
            .Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var expected = ProjectRules.All.Select(rule => rule.RelativePath).ToList();

        var missing = expected.Except(listed, StringComparer.OrdinalIgnoreCase).ToList();
        var unexpected = listed.Except(expected, StringComparer.OrdinalIgnoreCase).ToList();
        Assert.True(
            missing.Count == 0 && unexpected.Count == 0,
            $"{RepositoryRoot.SolutionFileName} must list exactly the eight projects. "
            + $"Missing: [{string.Join(", ", missing)}]. Not allowed: [{string.Join(", ", unexpected)}].");
    }

    [Fact]
    public void RepositoryRootHoldsTheSolution()
    {
        Assert.True(File.Exists(Path.Combine(RepositoryRoot.Find(), RepositoryRoot.SolutionFileName)));
    }

    [Theory]
    [InlineData("FrameworkReference", "Microsoft.AspNetCore.App")]
    [InlineData("WindowsFormsReference", "System.Windows.Forms")]
    [InlineData("UseWindowsForms", "UseWindowsForms")]
    [InlineData("WebSdk", "Microsoft.NET.Sdk.Web")]
    [InlineData("GoldParserReference", "GoldParserEngine")]
    [InlineData("GrammarTables", ".cgt")]
    [InlineData("LegacyProjectReference", "Epi.Core")]
    [InlineData("UnlistedPackage", "Newtonsoft.Json")]
    [InlineData("NetFrameworkTarget", "TargetFramework")]
    [InlineData("NullableRemoved", "Nullable")]
    [InlineData("WarningsAsErrorsWithoutNullable", "WarningsAsErrors")]
    [InlineData("UseWpf", "UseWPF")]
    [InlineData("OldStyleProject", "SDK")]
    public void DomainLikeProjectViolationIsReported(string variant, string expectedFragment)
    {
        var messages = ProjectFileChecker.Check(
            DomainProject, XDocument.Parse(Variant(variant)), ProjectRules.For(DomainProject), DetachedRoot);

        Assert.True(
            messages.Any(message => message.Contains(expectedFragment, StringComparison.OrdinalIgnoreCase)),
            $"No message names '{expectedFragment}'. Reported: [{string.Join(" | ", messages)}]");
    }

    [Fact]
    public void CleanDomainLikeProjectReportsNothing()
    {
        var domain = ProjectFileChecker.Check(
            DomainProject, XDocument.Parse(InlineProject()), ProjectRules.For(DomainProject), DetachedRoot);
        Assert.Empty(domain);

        var checkCode = ProjectFileChecker.Check(
            CheckCodeProject,
            XDocument.Parse(InlineProject(items: "<ProjectReference Include=\"..\\EpiInfo.Domain\\EpiInfo.Domain.csproj\" />")),
            ProjectRules.For(CheckCodeProject),
            DetachedRoot);
        Assert.Empty(checkCode);
    }

    [Fact]
    public void AssetsWithAnOrmReportOnlyTheOrmEntry()
    {
        using var assets = JsonDocument.Parse(
            "{\"version\":3,\"libraries\":{\"Microsoft.EntityFrameworkCore/9.0.0\":{\"type\":\"package\"},"
            + "\"Dapper/2.1.100\":{\"type\":\"package\"}}}");

        var message = Assert.Single(AssetsChecker.Check("EpiInfo.Data", assets));
        Assert.Contains("Microsoft.EntityFrameworkCore/9.0.0", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AssetsWithoutLibrariesAreReported()
    {
        using var assets = JsonDocument.Parse("{\"version\":3}");

        var message = Assert.Single(AssetsChecker.Check("EpiInfo.Data", assets));
        Assert.Contains("libraries", message, StringComparison.Ordinal);
    }

    private static string Variant(string variant) => variant switch
    {
        "FrameworkReference" => InlineProject(items: "<FrameworkReference Include=\"Microsoft.AspNetCore.App\" />"),
        "WindowsFormsReference" => InlineProject(items: "<Reference Include=\"System.Windows.Forms\" />"),
        "UseWindowsForms" => InlineProject(CleanProperties + "<UseWindowsForms>true</UseWindowsForms>"),
        "WebSdk" => InlineProject(sdkAttribute: " Sdk=\"Microsoft.NET.Sdk.Web\""),
        "GoldParserReference" => InlineProject(items:
            "<Reference Include=\"GoldParserEngine, Version=1.13.2403.14266\">"
            + "<HintPath>..\\Epi.Core\\GoldParserEngine.dll</HintPath></Reference>"),
        "GrammarTables" => InlineProject(items: "<None Include=\"grammar\\EpiInfo.Enter.Grammar.cgt\" />"),
        "LegacyProjectReference" => InlineProject(items: "<ProjectReference Include=\"..\\..\\Epi.Core\\Epi.Core.csproj\" />"),
        "UnlistedPackage" => InlineProject(items: "<PackageReference Include=\"Newtonsoft.Json\" />"),
        "NetFrameworkTarget" => InlineProject(CleanProperties.Replace(">net10.0<", ">net48<", StringComparison.Ordinal)),
        "NullableRemoved" => InlineProject(CleanProperties.Replace("<Nullable>enable</Nullable>", string.Empty, StringComparison.Ordinal)),
        "WarningsAsErrorsWithoutNullable" => InlineProject(
            CleanProperties.Replace(">nullable<", ">CS0168<", StringComparison.Ordinal)),
        "UseWpf" => InlineProject(CleanProperties + "<UseWPF>true</UseWPF>"),
        "OldStyleProject" => InlineProject(sdkAttribute: " xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\""),
        _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "Unknown inline project variant."),
    };

    // With the defaults this is the clean Domain-like template; each variant changes one part of it.
    private static string InlineProject(string properties = CleanProperties, string items = "", string sdkAttribute = SdkAttribute) =>
        $"<Project{sdkAttribute}><PropertyGroup>{properties}</PropertyGroup>"
        + (items.Length == 0 ? string.Empty : $"<ItemGroup>{items}</ItemGroup>")
        + "</Project>";
}
