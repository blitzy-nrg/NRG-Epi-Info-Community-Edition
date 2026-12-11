using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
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

/// <summary>
/// The references a project must declare with unconditional <c>Include</c> items,
/// except packages in <see cref="OptionalPackages"/>.
/// </summary>
/// <param name="RelativePath">The project file, repository-relative with <c>/</c> separators.</param>
/// <param name="Sdk">The only MSBuild SDK the project may use.</param>
/// <param name="ProjectReferences">Required projects, repository-relative with <c>/</c> separators.</param>
/// <param name="Packages">Required and optional package IDs; versions come from Directory.Packages.props.</param>
/// <param name="FrameworkReferences">Required shared frameworks.</param>
internal sealed record ProjectRule(
    string RelativePath,
    string Sdk,
    IReadOnlyList<string> ProjectReferences,
    IReadOnlyList<string> Packages,
    IReadOnlyList<string> FrameworkReferences)
{
    public string Name => Path.GetFileNameWithoutExtension(RelativePath);

    /// <summary>Package IDs in <see cref="Packages"/> that are allowed but not required.</summary>
    public IReadOnlyList<string> OptionalPackages { get; init; } = [];
}

/// <summary>
/// One row per solution project: each nonoptional reference is required, and none outside the row is allowed.
/// </summary>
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
        new("tests/EpiInfo.Domain.Tests/EpiInfo.Domain.Tests.csproj", Sdk, [Domain], [.. TestPackages, Coverage], [])
            { OptionalPackages = [Coverage] },
        new("tests/EpiInfo.CheckCode.Tests/EpiInfo.CheckCode.Tests.csproj", Sdk, [CheckCode], [.. TestPackages, Coverage], [])
            { OptionalPackages = [Coverage] },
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
    private static readonly string[] GuardedProperties =
        ["TargetFramework", "Nullable", "WarningsAsErrors", "ImplicitUsings", "WarningsNotAsErrors", "NoWarn", "WarningLevel"];

    // The C# compiler's nullable warning group for the pinned SDK.
    private static readonly HashSet<int> NullableWarningIds =
    [
        8597, 8600, 8601, 8602, 8603, 8604, 8605, 8607, 8608, 8609, 8610, 8611, 8612, 8613,
        8614, 8615, 8616, 8617, 8618, 8619, 8620, 8621, 8622, 8624, 8625, 8629, 8631, 8633,
        8634, 8643, 8644, 8645, 8655, 8667, 8670, 8714, 8762, 8763, 8764, 8765, 8766, 8767,
        8768, 8769, 8770, 8774, 8775, 8776, 8777, 8819, 8824, 8825, 8847, 9158, 9159, 9264,
    ];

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
        var allowedProjects = rule.ProjectReferences.Select(allowed => Resolve(repositoryRoot, allowed)).ToHashSet(StringComparer.Ordinal);
        var effective = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["ProjectReference"] = new(StringComparer.Ordinal),
            ["PackageReference"] = new(StringComparer.OrdinalIgnoreCase),
            ["FrameworkReference"] = new(StringComparer.OrdinalIgnoreCase),
        };

        foreach (var item in root.Descendants().Where(element => element.Parent is { } parent && Is(parent, "ItemGroup")))
        {
            var itemType = item.Name.LocalName;
            effective.TryGetValue(itemType, out var references);
            var includes = references is null
                ? SplitList(item.Attribute("Include")?.Value)
                : ReadStaticReferenceValues(item, "Include", descriptions);

            // Update can name a forbidden reference but cannot establish a required edge.
            var values = includes.Concat(SplitList(item.Attribute("Update")?.Value));
            foreach (var value in values)
            {
                if (Is(item, "ProjectReference"))
                {
                    if (value.Contains("$(", StringComparison.Ordinal))
                    {
                        descriptions.Add($"ProjectReference '{value}' cannot be resolved (it uses an MSBuild property)");
                    }
                    else if (!allowedProjects.Contains(Resolve(projectDirectory, value)))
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

            if (references is not null)
            {
                var excludes = ReadStaticReferenceValues(item, "Exclude", descriptions);
                var removes = ReadStaticReferenceValues(item, "Remove", descriptions);
                if (Is(item, "ProjectReference"))
                {
                    includes = ResolveProjectReferences(projectDirectory, includes);
                    excludes = ResolveProjectReferences(projectDirectory, excludes);
                    removes = ResolveProjectReferences(projectDirectory, removes);
                }

                // MSBuild matches paths ignoring case on Windows and macOS, so subtract ignoring case on every host.
                if (!HasConditionalScope(item))
                {
                    // Exclude applies only to this Include, not to references added by earlier items.
                    var excludedReferences = excludes.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    references.UnionWith(includes.Where(reference => !excludedReferences.Contains(reference)));
                }

                // A later Remove can drop the edge even if it only runs under a condition.
                var removedReferences = removes.ToHashSet(StringComparer.OrdinalIgnoreCase);
                references.RemoveWhere(removedReferences.Contains);
            }
        }

        ReportMissingReferences("ProjectReference", rule.ProjectReferences.Where(reference =>
            !effective["ProjectReference"].Contains(Resolve(repositoryRoot, reference))), descriptions);
        ReportMissingReferences("PackageReference", rule.Packages.Except(rule.OptionalPackages, StringComparer.OrdinalIgnoreCase)
            .Where(package => !effective["PackageReference"].Contains(package)), descriptions);
        ReportMissingReferences("FrameworkReference", rule.FrameworkReferences.Except(effective["FrameworkReference"],
            StringComparer.OrdinalIgnoreCase), descriptions);
    }

    private static IEnumerable<string> ReadStaticReferenceValues(XElement item, string operation, List<string> descriptions)
    {
        var values = new List<string>();
        foreach (var value in SplitList(item.Attribute(operation)?.Value))
        {
            var usesProperty = value.Contains("$(", StringComparison.Ordinal);
            if (usesProperty && operation == "Include" && Is(item, "ProjectReference"))
            {
                descriptions.Add($"ProjectReference '{value}' cannot be resolved (it uses an MSBuild property)");
            }
            else if (usesProperty || value.Contains("@(", StringComparison.Ordinal) || value.Contains("%(", StringComparison.Ordinal)
                || value.Contains('*') || value.Contains('?'))
            {
                descriptions.Add($"{item.Name.LocalName} {operation} '{value}' cannot be resolved (it uses a wildcard or MSBuild expansion)");
            }
            else
            {
                values.Add(value);
            }
        }

        return values;
    }

    private static IEnumerable<string> ResolveProjectReferences(string directory, IEnumerable<string> references) =>
        references.Select(reference => Resolve(directory, reference));

    private static void ReportMissingReferences(string itemType, IEnumerable<string> missing, List<string> descriptions)
    {
        foreach (var reference in missing)
        {
            descriptions.Add($"declares no {itemType} to '{reference}' (required by its row)");
        }
    }

    private static void CheckProperties(XElement root, List<string> descriptions)
    {
        var effective = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in root.Descendants())
        {
            if (Is(element, "Import"))
            {
                // SDK declarations on Project are allowed; explicit imports can add unchecked properties and items.
                var project = element.Attribute("Project")?.Value;
                var sdk = element.Attribute("Sdk")?.Value;
                if (sdk is null)
                {
                    descriptions.Add($"Import '{project}' is not an SDK import; its properties cannot be checked");
                }
                else
                {
                    descriptions.Add($"Import '{project}' from SDK '{sdk}' is an explicit SDK import; "
                        + "its properties and items cannot be checked (declare the SDK on the Project element)");
                }

                continue;
            }

            if (element.Parent is not { } parent || !Is(parent, "PropertyGroup"))
            {
                continue;
            }

            var name = element.Name.LocalName;
            var value = element.Value.Trim();
            if (Is(element, "UseWindowsForms") || Is(element, "UseWPF"))
            {
                descriptions.Add($"{name} is declared ('{value}'); Windows desktop UI frameworks are not allowed");
            }
            else if (Is(element, "TargetFrameworks"))
            {
                descriptions.Add($"TargetFrameworks '{value}' is not allowed (set TargetFramework to {AllowedTargetFramework})");
            }
            else if (GuardedProperties.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                if (HasConditionalScope(element))
                {
                    descriptions.Add($"{name} is set under a condition or in a Target; set it unconditionally");
                    continue;
                }

                // Assignments replace the previous value unless they explicitly refer to it.
                var previous = effective.GetValueOrDefault(name) ?? string.Empty;
                var expanded = value.Replace($"$({name})", previous, StringComparison.OrdinalIgnoreCase).Trim();
                if (expanded.Contains("$(", StringComparison.Ordinal))
                {
                    descriptions.Add($"{name} '{value}' cannot be resolved (it uses another MSBuild property or expression)");
                    continue;
                }

                effective[name] = expanded;
            }
        }

        CheckPropertyValue(effective, "TargetFramework", AllowedTargetFramework, descriptions);
        CheckPropertyValue(effective, "Nullable", "enable", descriptions);
        CheckPropertyValue(effective, "ImplicitUsings", "enable", descriptions);

        if (!effective.TryGetValue("WarningsAsErrors", out var warningsAsErrors))
        {
            descriptions.Add("declares no WarningsAsErrors that includes nullable");
        }
        else if (!SplitWarningList(warningsAsErrors).Any(IsNullableWarningGroup))
        {
            descriptions.Add($"WarningsAsErrors '{warningsAsErrors}' does not include nullable");
        }

        CheckWarningOverrides(effective, "WarningsNotAsErrors", "demotes", descriptions);
        CheckWarningOverrides(effective, "NoWarn", "suppresses", descriptions);

        if (effective.TryGetValue("WarningLevel", out var warningLevel)
            && int.TryParse(warningLevel, NumberStyles.Integer, CultureInfo.InvariantCulture, out var level)
            && level == 0)
        {
            descriptions.Add($"WarningLevel '{warningLevel}' disables compiler warnings; nullable warnings must be errors");
        }
    }

    private static bool HasConditionalScope(XElement element) =>
        element.AncestorsAndSelf().Any(ancestor => ancestor.Attribute("Condition") is not null
            || Is(ancestor, "Choose") || Is(ancestor, "When") || Is(ancestor, "Otherwise") || Is(ancestor, "Target"));

    private static void CheckPropertyValue(
        IReadOnlyDictionary<string, string> effective, string name, string expected, List<string> descriptions)
    {
        if (!effective.TryGetValue(name, out var value))
        {
            descriptions.Add($"declares no {name} (expected {expected})");
        }
        else if (!string.Equals(value, expected, StringComparison.OrdinalIgnoreCase))
        {
            descriptions.Add($"{name} '{value}' is not allowed (expected {expected})");
        }
    }

    private static void CheckWarningOverrides(
        IReadOnlyDictionary<string, string> effective, string name, string action, List<string> descriptions)
    {
        if (!effective.TryGetValue(name, out var value))
        {
            return;
        }

        foreach (var token in SplitWarningList(value))
        {
            if (IsNullableWarningGroup(token))
            {
                descriptions.Add($"{name} '{value}' includes {token}; nullable warnings must be errors");
                continue;
            }

            var hasPrefix = token.StartsWith("CS", StringComparison.OrdinalIgnoreCase);
            var digits = token.AsSpan(hasPrefix ? 2 : 0);
            var numberStyle = hasPrefix ? NumberStyles.None : NumberStyles.AllowLeadingSign;
            if (int.TryParse(digits, numberStyle, CultureInfo.InvariantCulture, out var id) && NullableWarningIds.Contains(id))
            {
                var code = "CS" + id.ToString(CultureInfo.InvariantCulture);
                var warning = string.Equals(token, code, StringComparison.Ordinal) ? code : $"{code} (token '{token}')";
                descriptions.Add($"{name} '{value}' {action} nullable warning {warning}; nullable warnings must be errors");
            }
        }
    }

    private static string[] SplitWarningList(string value) =>
        value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool IsNullableWarningGroup(string token) =>
        string.Equals(token, "nullable", StringComparison.OrdinalIgnoreCase);

    private static string? FindBarredComponent(string value)
    {
        // A grammar filename may contain commas; check the path before parsing an assembly display name.
        value = value.Trim();
        if (value.EndsWith(".cgt", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        var grammarSegment = value.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(segment => segment.EndsWith(".cgt", StringComparison.OrdinalIgnoreCase));
        if (grammarSegment is not null)
        {
            return grammarSegment;
        }

        // The assembly name is the text before the first ',' of "CalithaLib, Version=1.13..., PublicKeyToken=...".
        var assemblyName = value.Split(',', 2)[0];
        foreach (var segment in assemblyName.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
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

/// <summary>Checks the project declarations of a solution against its expected project paths.</summary>
internal static class SolutionChecker
{
    private const string FolderType = "{2150E333-8FDC-42A3-9474-1A3956D46DE8}";
    private const string GuidPattern = @"\{[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}\}";

    // The quoted fields may contain commas; only commas outside the quotes separate fields.
    private static readonly Regex ProjectDeclaration = new(
        $$"""\AProject\("(?<type>{{GuidPattern}})"\)\s*=\s*"(?<name>[^"]+)"\s*,\s*"(?<path>[^"]+)"\s*,\s*"{{GuidPattern}}"\s*\z""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>Returns every invalid, unexpected, duplicate or missing declaration, or an empty list.</summary>
    /// <param name="solutionLines">The lines of the solution, supplied without reading a file.</param>
    /// <param name="expectedPaths">The expected project paths, repository-relative with <c>/</c> separators.</param>
    public static IReadOnlyList<string> Check(IEnumerable<string> solutionLines, IReadOnlyList<string> expectedPaths)
    {
        var expected = expectedPaths.ToHashSet(StringComparer.Ordinal);
        var listed = new Dictionary<string, int>(StringComparer.Ordinal);
        var messages = new List<string>();
        foreach (var line in solutionLines)
        {
            var declaration = line.TrimStart();
            if (!declaration.StartsWith("Project(", StringComparison.Ordinal))
            {
                continue;
            }

            var match = ProjectDeclaration.Match(declaration);
            if (!match.Success)
            {
                messages.Add($"Malformed project declaration: {declaration}");
                continue;
            }

            var type = match.Groups["type"].Value;
            if (string.Equals(type, FolderType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = match.Groups["path"].Value.Replace('\\', '/');
            listed.TryGetValue(path, out var count);
            listed[path] = count + 1;
            if (!expected.Contains(path))
            {
                var name = match.Groups["name"].Value;
                messages.Add($"Unexpected project '{name}' at '{path}' (type {type}).");
            }
        }

        foreach (var (path, count) in listed)
        {
            if (count > 1)
            {
                messages.Add($"Project '{path}' is listed more than once.");
            }
        }

        foreach (var path in expectedPaths)
        {
            if (!listed.ContainsKey(path))
            {
                messages.Add($"Missing project '{path}'.");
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
    private const string DataProject = "src/EpiInfo.Data/EpiInfo.Data.csproj";
    private const string DomainTestsProject = "tests/EpiInfo.Domain.Tests/EpiInfo.Domain.Tests.csproj";
    private const string CheckCodeTestsProject = "tests/EpiInfo.CheckCode.Tests/EpiInfo.CheckCode.Tests.csproj";
    private const string ApiTestsProject = "tests/EpiInfo.Api.Tests/EpiInfo.Api.Tests.csproj";
    private const string DomainReference = """<ProjectReference Include="..\EpiInfo.Domain\EpiInfo.Domain.csproj" />""";
    private const string DomainRemoval = """<ProjectReference Remove="../EpiInfo.Domain/./EpiInfo.Domain.csproj" />""";
    private const string ExcludedDomainReference =
        """<ProjectReference Include="..\EpiInfo.Domain\EpiInfo.Domain.csproj" Exclude="..\EpiInfo.Domain\EpiInfo.Domain.csproj" />""";
    private const string SqlClientReference = """<PackageReference Include="Microsoft.Data.SqlClient" />""";
    private const string DapperReference = """<PackageReference Include="Dapper" />""";
    private const string TestPackageReferences = """
        <PackageReference Include="microsoft.net.test.sdk" />
        <PackageReference Include="xunit" />
        <PackageReference Include="xunit.runner.visualstudio" />
        """;
    private const string CoverageReference = """<PackageReference Include="coverlet.collector" />""";
    private const string DomainTestsReferences = TestPackageReferences
        + """<ProjectReference Include="..\..\src\EpiInfo.Domain\EpiInfo.Domain.csproj" />""";
    private const string CheckCodeTestsReferences = TestPackageReferences
        + """<ProjectReference Include="..\..\src\EpiInfo.CheckCode\EpiInfo.CheckCode.csproj" />""";
    private const string ApiTestsReferences = TestPackageReferences + SqlClientReference + DapperReference
        + """<ProjectReference Include="..\..\src\EpiInfo.Api\EpiInfo.Api.csproj" />""";
    private const string CleanProperties =
        "<TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable>"
        + "<WarningsAsErrors>nullable</WarningsAsErrors><ImplicitUsings>enable</ImplicitUsings>";
    private const string SdkAttribute = " Sdk=\"Microsoft.NET.Sdk\"";

    // The inline projects are checked against this root in memory only; nothing is read or written there.
    private static readonly string DetachedRoot = Path.Combine(Path.GetTempPath(), "guard-root");

    private const string DomainSolutionEntry = """
        Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "EpiInfo.Domain", "src\EpiInfo.Domain\EpiInfo.Domain.csproj", "{00000000-0000-0000-0000-000000000002}"
        """;
    private const string InstallerSolutionEntry = """
        Project("{54435603-DBB4-11D2-8724-00A0C9A8B90C}") = "Legacy Installer", "LegacyInstaller\LegacyInstaller.vdproj", "{00000000-0000-0000-0000-000000000011}"
        """;
    private const string LegacyCSharpSolutionEntry = """
        Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Epi.Core", "Epi.Core\Epi.Core.csproj", "{00000000-0000-0000-0000-000000000012}"
        """;
    private const string CleanSolution = $$"""
        Microsoft Visual Studio Solution File, Format Version 12.00
        Project("{2150e333-8fdc-42a3-9474-1a3956d46de8}") = "src", "src", "{00000000-0000-0000-0000-000000000001}"
        EndProject
        {{DomainSolutionEntry}}
        EndProject
        Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "EpiInfo.CheckCode", "src\EpiInfo.CheckCode\EpiInfo.CheckCode.csproj", "{00000000-0000-0000-0000-000000000003}"
        EndProject
        Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "EpiInfo.Data", "src\EpiInfo.Data\EpiInfo.Data.csproj", "{00000000-0000-0000-0000-000000000004}"
        EndProject
        Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "EpiInfo.Api", "src/EpiInfo.Api/EpiInfo.Api.csproj", "{00000000-0000-0000-0000-000000000005}"
        EndProject
        Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "tests", "tests", "{00000000-0000-0000-0000-000000000006}"
        EndProject
        Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "EpiInfo.Domain.Tests", "tests\EpiInfo.Domain.Tests\EpiInfo.Domain.Tests.csproj", "{00000000-0000-0000-0000-000000000007}"
        EndProject
        Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "EpiInfo.CheckCode.Tests", "tests\EpiInfo.CheckCode.Tests\EpiInfo.CheckCode.Tests.csproj", "{00000000-0000-0000-0000-000000000008}"
        EndProject
        Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "EpiInfo.Data.Tests", "tests\EpiInfo.Data.Tests\EpiInfo.Data.Tests.csproj", "{00000000-0000-0000-0000-000000000009}"
        EndProject
        Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "EpiInfo.Api.Tests", "tests\EpiInfo.Api.Tests\EpiInfo.Api.Tests.csproj", "{00000000-0000-0000-0000-000000000010}"
        EndProject
        """;

    private static readonly string[] ExpectedSolutionPaths = ProjectRules.All.Select(rule => rule.RelativePath).ToArray();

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
        var messages = SolutionChecker.Check(File.ReadLines(solution), ExpectedSolutionPaths);

        Assert.True(messages.Count == 0, string.Join(Environment.NewLine, messages));
    }

    [Fact]
    public void CleanSolutionReportsNothing()
    {
        Assert.Empty(SolutionChecker.Check(InlineSolutionLines(), ExpectedSolutionPaths));
    }

    [Theory]
    [InlineData(null, InstallerSolutionEntry,
        "Unexpected project 'Legacy Installer' at 'LegacyInstaller/LegacyInstaller.vdproj' (type {54435603-DBB4-11D2-8724-00A0C9A8B90C}).")]
    [InlineData(null, DomainSolutionEntry, "Project 'src/EpiInfo.Domain/EpiInfo.Domain.csproj' is listed more than once.")]
    [InlineData(DomainSolutionEntry, null, "Missing project 'src/EpiInfo.Domain/EpiInfo.Domain.csproj'.")]
    [InlineData(null, LegacyCSharpSolutionEntry,
        "Unexpected project 'Epi.Core' at 'Epi.Core/Epi.Core.csproj' (type {FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}).")]
    [InlineData(null, "  Project(incomplete", "Malformed project declaration: Project(incomplete")]
    public void SolutionViolationIsReported(string? removedEntry, string? addedEntry, string expectedMessage)
    {
        var messages = SolutionChecker.Check(InlineSolutionLines(removedEntry, addedEntry), ExpectedSolutionPaths);

        Assert.Equal(expectedMessage, Assert.Single(messages));
    }

    private static string[] InlineSolutionLines(string? removedEntry = null, string? addedEntry = null)
    {
        var solution = CleanSolution.ReplaceLineEndings("\n");
        if (removedEntry is not null)
        {
            solution = solution.Replace($"{removedEntry}\nEndProject\n", string.Empty, StringComparison.Ordinal);
        }

        if (addedEntry is not null)
        {
            solution += $"\n{addedEntry}\nEndProject";
        }

        return solution.Split('\n');
    }

    [Fact]
    public void RepositoryRootHoldsTheSolution()
    {
        Assert.True(File.Exists(Path.Combine(RepositoryRoot.Find(), RepositoryRoot.SolutionFileName)));
    }

    [Theory]
    [InlineData("FrameworkReference", "Microsoft.AspNetCore.App")]
    [InlineData("UseWindowsForms", "UseWindowsForms")]
    [InlineData("UseWindowsFormsDisabled", "UseWindowsForms is declared ('false')")]
    [InlineData("WebSdk", "Microsoft.NET.Sdk.Web")]
    [InlineData("GrammarTables", ".cgt")]
    [InlineData("GrammarTablesWithComma", ".cgt")]
    [InlineData("GrammarPathSegmentWithComma", ".cgt")]
    [InlineData("GrammarHintPathWithComma", "HintPath 'grammar\\EpiInfo,Enter.Grammar.cgt' names a barred component")]
    [InlineData("UnlistedPackage", "Newtonsoft.Json")]
    [InlineData("NetFrameworkTarget", "TargetFramework")]
    [InlineData("NullableRemoved", "Nullable")]
    [InlineData("WarningsAsErrorsWithoutNullable", "WarningsAsErrors")]
    [InlineData("WarningsAsErrorsOverwritten", "WarningsAsErrors 'CS0168' does not include nullable")]
    [InlineData("WarningsAsErrorsConditional", "WarningsAsErrors is set under a condition")]
    [InlineData("WarningsAsErrorsInConditionalGroup", "WarningsAsErrors is set under a condition")]
    [InlineData("WarningsAsErrorsInOtherwise", "WarningsAsErrors is set under a condition")]
    [InlineData("WarningsAsErrorsInTarget", "WarningsAsErrors is set under a condition or in a Target")]
    [InlineData("WarningsAsErrorsUnresolved", "WarningsAsErrors '$(OtherWarnings);nullable' cannot be resolved")]
    [InlineData("ImplicitUsingsRemoved", "declares no ImplicitUsings")]
    [InlineData("ImplicitUsingsDisabled", "ImplicitUsings 'disable' is not allowed")]
    [InlineData("WarningsNotAsErrorsNullable", "WarningsNotAsErrors 'nullable' includes nullable")]
    [InlineData("WarningsNotAsErrorsId", "WarningsNotAsErrors 'CS8603' demotes nullable warning CS8603")]
    [InlineData("WarningsNotAsErrorsLowerCaseId", "WarningsNotAsErrors 'cs8618' demotes nullable warning CS8618 (token 'cs8618')")]
    [InlineData("NoWarnSelfReference", "NoWarn 'CS1591;CS8603' suppresses nullable warning CS8603")]
    [InlineData("NoWarnNumericId", "NoWarn '8602' suppresses nullable warning CS8602 (token '8602')")]
    [InlineData("NoWarnNullable", "NoWarn 'nullable' includes nullable")]
    [InlineData("NoWarnDelimitedIds", "NoWarn 'CS1591; CS9264 , CS0168' suppresses nullable warning CS9264")]
    [InlineData("NoWarnUnresolved", "NoWarn '$(OtherWarnings)' cannot be resolved")]
    [InlineData("NoWarnInConditionalGroup", "NoWarn is set under a condition or in a Target")]
    [InlineData("WarningLevelZero", "WarningLevel '0' disables compiler warnings")]
    [InlineData("WarningLevelInTarget", "WarningLevel is set under a condition or in a Target")]
    [InlineData("NonSdkImport", "Import 'shared.props' is not an SDK import")]
    [InlineData("UseWpf", "UseWPF")]
    [InlineData("UseWpfDisabled", "UseWPF is declared ('false')")]
    [InlineData("OldStyleProject", "SDK")]
    public void DomainLikeProjectViolationIsReported(string variant, string expectedFragment)
    {
        var messages = ProjectFileChecker.Check(
            DomainProject, XDocument.Parse(Variant(variant)), ProjectRules.For(DomainProject), DetachedRoot);

        Assert.True(
            messages.Any(message => message.Contains(expectedFragment, StringComparison.OrdinalIgnoreCase)),
            $"No message names '{expectedFragment}'. Reported: [{string.Join(" | ", messages)}]");
    }

    [Theory]
    [InlineData("WindowsFormsReference",
        "Reference 'System.Windows.Forms': Reference items are not allowed",
        "Reference 'System.Windows.Forms' names a barred component (System.Windows.Forms)")]
    [InlineData("GoldParserReference",
        "Reference 'GoldParserEngine, Version=1.13.2403.14266': Reference items are not allowed",
        "Reference 'GoldParserEngine, Version=1.13.2403.14266' names a barred component (GoldParserEngine)",
        "Reference HintPath '..\\Epi.Core\\GoldParserEngine.dll' names a barred component (Epi.Core)")]
    [InlineData("NeutralReference", "Reference 'Contoso.Utilities': Reference items are not allowed")]
    [InlineData("WindowsFormsNone", "None 'lib\\System.Windows.Forms.dll' names a barred component (System.Windows.Forms)")]
    [InlineData("LegacyProjectReference",
        "ProjectReference '..\\..\\Epi.Core\\Epi.Core.csproj' is outside the allowed row",
        "ProjectReference '..\\..\\Epi.Core\\Epi.Core.csproj' names a barred component (Epi.Core)")]
    public void DomainLikeItemViolationsAreReportedByEachBranch(string variant, params string[] expectedDescriptions)
    {
        var messages = ProjectFileChecker.Check(
            DomainProject, XDocument.Parse(Variant(variant)), ProjectRules.For(DomainProject), DetachedRoot);

        Assert.Equal(expectedDescriptions.Select(description => $"{DomainProject}: {description}"), messages);
    }

    [Theory]
    [InlineData("SdkImportsOnly",
        "Import 'Sdk.props' from SDK 'Microsoft.NET.Sdk' is an explicit SDK import; its properties and items cannot be checked (declare the SDK on the Project element)",
        "Import 'Sdk.targets' from SDK 'Microsoft.NET.Sdk' is an explicit SDK import; its properties and items cannot be checked (declare the SDK on the Project element)")]
    [InlineData("SdkOtherImport",
        "Import 'Other.props' from SDK 'Microsoft.NET.Sdk' is an explicit SDK import; its properties and items cannot be checked (declare the SDK on the Project element)")]
    [InlineData("DisallowedSdkImport",
        "SDK 'Microsoft.NET.Sdk.Web' is not allowed (expected Microsoft.NET.Sdk)",
        "Import 'Sdk.props' from SDK 'Microsoft.NET.Sdk.Web' is an explicit SDK import; its properties and items cannot be checked (declare the SDK on the Project element)")]
    [InlineData("SdkElement")]
    public void DomainLikeSdkDeclarationsReportExpectedViolations(string variant, params string[] expectedDescriptions)
    {
        var messages = ProjectFileChecker.Check(
            DomainProject, XDocument.Parse(Variant(variant)), ProjectRules.For(DomainProject), DetachedRoot);

        Assert.Equal(expectedDescriptions.Select(description => $"{DomainProject}: {description}"), messages);
    }

    [Theory]
    [InlineData("..\\epiinfo.domain\\EpiInfo.Domain.csproj")]
    [InlineData("..\\EpiInfo.Domain\\epiinfo.domain.csproj")]
    public void ProjectReferenceWithWrongCaseIsReported(string reference)
    {
        var messages = ProjectFileChecker.Check(
            CheckCodeProject,
            XDocument.Parse(InlineProject(items: $"<ProjectReference Include=\"{reference}\" />")),
            ProjectRules.For(CheckCodeProject),
            DetachedRoot);

        Assert.Equal(new[]
        {
            $"{CheckCodeProject}: ProjectReference '{reference}' is outside the allowed row",
            $"{CheckCodeProject}: declares no ProjectReference to '{DomainProject}' (required by its row)",
        }, messages);
    }

    [Theory]
    [InlineData(CheckCodeProject, "", "", "ProjectReference", DomainProject)]
    [InlineData(CheckCodeProject, """<ProjectReference Update="..\EpiInfo.Domain\EpiInfo.Domain.csproj" />""",
        "", "ProjectReference", DomainProject)]
    [InlineData(CheckCodeProject,
        """<ProjectReference Include="..\EpiInfo.Domain\EpiInfo.Domain.csproj" Condition="'$(Configuration)' == 'Debug'" />""",
        "", "ProjectReference", DomainProject)]
    [InlineData(CheckCodeProject, "",
        """<ItemGroup Condition="'$(Configuration)' == 'Debug'">""" + DomainReference + "</ItemGroup>",
        "ProjectReference", DomainProject)]
    [InlineData(CheckCodeProject, "",
        """<Choose><When Condition="'$(Configuration)' == 'Debug'" /><Otherwise><ItemGroup>"""
        + DomainReference + "</ItemGroup></Otherwise></Choose>", "ProjectReference", DomainProject)]
    [InlineData(CheckCodeProject, "", """<Target Name="AddDomain"><ItemGroup>""" + DomainReference + "</ItemGroup></Target>",
        "ProjectReference", DomainProject)]
    [InlineData(CheckCodeProject, DomainReference + DomainRemoval, "", "ProjectReference", DomainProject)]
    [InlineData(CheckCodeProject, DomainReference + """<ProjectReference Remove="..\epiinfo.domain\EpiInfo.Domain.csproj" />""",
        "", "ProjectReference", DomainProject)]
    [InlineData(CheckCodeProject, ExcludedDomainReference, "", "ProjectReference", DomainProject)]
    [InlineData(CheckCodeProject,
        """<ProjectReference Include="..\EpiInfo.Domain\EpiInfo.Domain.csproj" Exclude="..\epiinfo.domain\EpiInfo.Domain.csproj" />""",
        "", "ProjectReference", DomainProject)]
    [InlineData(CheckCodeProject,
        """<ProjectReference Include="..\EpiInfo.Domain\EpiInfo.Domain.csproj" Exclude="../Other.csproj; ../EpiInfo.Domain/./EpiInfo.Domain.csproj" />""",
        "", "ProjectReference", DomainProject)]
    [InlineData(DataProject, DomainReference + SqlClientReference, "", "PackageReference", "Dapper")]
    [InlineData(DataProject, DomainReference + SqlClientReference + """<PackageReference Update="Dapper" />""",
        "", "PackageReference", "Dapper")]
    [InlineData(DataProject, DomainReference + SqlClientReference + DapperReference
        + """<PackageReference Remove="dapper" Condition="'$(Configuration)' == 'Debug'" />""", "", "PackageReference", "Dapper")]
    [InlineData(DataProject, DomainReference + """<PackageReference Include="Microsoft.Data.SqlClient; Dapper" Exclude="dapper" />""",
        "", "PackageReference", "Dapper")]
    [InlineData(ApiTestsProject, ApiTestsReferences, "", "FrameworkReference", "Microsoft.AspNetCore.App")]
    [InlineData(ApiTestsProject, ApiTestsReferences
        + """<FrameworkReference Include="Microsoft.AspNetCore.App" Exclude="microsoft.aspnetcore.app" />""",
        "", "FrameworkReference", "Microsoft.AspNetCore.App")]
    public void RequiredReferenceWithoutEffectiveIncludeIsReported(
        string project, string items, string projectChildren, string itemType, string reference)
    {
        var messages = ProjectFileChecker.Check(
            project, XDocument.Parse(InlineProject(items: items, projectChildren: projectChildren)), ProjectRules.For(project), DetachedRoot);

        Assert.Equal($"{project}: declares no {itemType} to '{reference}' (required by its row)", Assert.Single(messages));
    }

    [Theory]
    [InlineData(CheckCodeProject, DomainReference + """<ProjectReference Remove="..\EpiInfo.Domain\*.csproj" />""",
        """ProjectReference Remove '..\EpiInfo.Domain\*.csproj' cannot be resolved (it uses a wildcard or MSBuild expansion)""")]
    [InlineData(CheckCodeProject,
        """<ProjectReference Include="..\EpiInfo.Domain\EpiInfo.Domain.csproj" Exclude="..\EpiInfo.Domain\*.csproj" />""",
        """ProjectReference Exclude '..\EpiInfo.Domain\*.csproj' cannot be resolved (it uses a wildcard or MSBuild expansion)""")]
    [InlineData(CheckCodeProject, DomainReference + """<ProjectReference Remove="@(ProjectReference)" />""",
        "ProjectReference Remove '@(ProjectReference)' cannot be resolved (it uses a wildcard or MSBuild expansion)")]
    [InlineData(CheckCodeProject, """<ProjectReference Include="$(DomainPath)" />""",
        "ProjectReference '$(DomainPath)' cannot be resolved (it uses an MSBuild property)",
        "declares no ProjectReference to '" + DomainProject + "' (required by its row)")]
    [InlineData(DataProject, DomainReference + SqlClientReference + DapperReference + """<PackageReference Include="Dappe?" />""",
        "PackageReference Include 'Dappe?' cannot be resolved (it uses a wildcard or MSBuild expansion)")]
    [InlineData(DataProject, DomainReference + SqlClientReference + """<PackageReference Include="Dapper" Exclude="$(OptionalPackages)" />""",
        "PackageReference Exclude '$(OptionalPackages)' cannot be resolved (it uses a wildcard or MSBuild expansion)")]
    [InlineData(ApiTestsProject, ApiTestsReferences + """<FrameworkReference Include="Microsoft.AspNetCore.App" />"""
        + """<FrameworkReference Remove="%(Identity)" />""",
        "FrameworkReference Remove '%(Identity)' cannot be resolved (it uses a wildcard or MSBuild expansion)")]
    public void UnresolvableReferenceOperationIsReported(string project, string items, params string[] expectedDescriptions)
    {
        var messages = ProjectFileChecker.Check(
            project, XDocument.Parse(InlineProject(items: items)), ProjectRules.For(project), DetachedRoot);

        Assert.Equal(expectedDescriptions.Select(description => $"{project}: {description}"), messages);
    }

    [Theory]
    [InlineData(DomainTestsProject, DomainTestsReferences)]
    [InlineData(DomainTestsProject, DomainTestsReferences + CoverageReference)]
    [InlineData(CheckCodeTestsProject, CheckCodeTestsReferences)]
    [InlineData(CheckCodeTestsProject, CheckCodeTestsReferences + CoverageReference)]
    [InlineData(CheckCodeProject, DomainReference + DomainRemoval + DomainReference)]
    [InlineData(CheckCodeProject, DomainReference + ExcludedDomainReference)]
    [InlineData(CheckCodeProject,
        """<ProjectReference Include="..\EpiInfo.Domain\EpiInfo.Domain.csproj" Exclude="..\EpiInfo.Domain\Other.csproj" />""")]
    [InlineData(ApiTestsProject, ApiTestsReferences + """<FrameworkReference Include="microsoft.aspnetcore.app" />""")]
    public void CompleteProjectRowReportsNothing(string project, string items)
    {
        var messages = ProjectFileChecker.Check(
            project, XDocument.Parse(InlineProject(items: items)), ProjectRules.For(project), DetachedRoot);

        Assert.Empty(messages);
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

    [Theory]
    [InlineData("$(WarningsAsErrors);nullable", "")]
    [InlineData("CS0168,nullable", "")]
    [InlineData("nullable", "<WarningsAsErrors>$(WarningsAsErrors);CS0168</WarningsAsErrors>")]
    [InlineData("nullable", "<WarningsNotAsErrors>nullable</WarningsNotAsErrors><WarningsNotAsErrors>CS0168</WarningsNotAsErrors>")]
    [InlineData("nullable", "<NoWarn>$(NoWarn);CS1591</NoWarn>")]
    [InlineData("nullable", "<WarningsNotAsErrors>CS0168</WarningsNotAsErrors>")]
    [InlineData("nullable", "<WarningLevel>4</WarningLevel>")]
    public void CleanWarningSettingsReportNothing(string warningsAsErrors, string appendedProperties)
    {
        var properties = CleanProperties.Replace(">nullable<", $">{warningsAsErrors}<", StringComparison.Ordinal)
            + appendedProperties;
        var messages = ProjectFileChecker.Check(
            DomainProject, XDocument.Parse(InlineProject(properties)), ProjectRules.For(DomainProject), DetachedRoot);

        Assert.Empty(messages);
    }

    [Theory]
    [InlineData("Microsoft.EntityFrameworkCore/9.0.0", "Microsoft.EntityFrameworkCore")]
    [InlineData("EntityFramework/6.5.1", "EntityFramework")]
    [InlineData("NHibernate/5.5.2", "NHibernate")]
    [InlineData("linq2db/5.4.1", "linq2db")]
    [InlineData("ServiceStack.OrmLite/8.5.0", "ServiceStack.OrmLite")]
    [InlineData("RepoDb/1.13.1", "RepoDb")]
    [InlineData("PetaPoco/6.0.677", "PetaPoco")]
    [InlineData("Dapper.Contrib/2.0.78", "Dapper.Contrib")]
    [InlineData("NHIBERNATE/5.5.2", "NHibernate")]
    [InlineData("ServiceStack.OrmLite.SqlServer/8.5.0", "ServiceStack.OrmLite")]
    public void AssetsWithAnOrmReportOnlyTheOrmEntry(string libraryKey, string expectedPrefix)
    {
        using var assets = JsonDocument.Parse(
            $$"""
            {
                "version": 3,
                "libraries": {
                    "{{libraryKey}}": {"type": "package"},
                    "Dapper/2.1.100": {"type": "package"}
                }
            }
            """);

        var message = Assert.Single(AssetsChecker.Check("EpiInfo.Data", assets));
        Assert.Equal($"EpiInfo.Data: restored library '{libraryKey}' is a barred ORM package ({expectedPrefix}*)", message);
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
        "UseWindowsFormsDisabled" => InlineProject(CleanProperties + "<UseWindowsForms>false</UseWindowsForms>"),
        "WebSdk" => InlineProject(sdkAttribute: " Sdk=\"Microsoft.NET.Sdk.Web\""),
        "GoldParserReference" => InlineProject(items:
            "<Reference Include=\"GoldParserEngine, Version=1.13.2403.14266\">"
            + "<HintPath>..\\Epi.Core\\GoldParserEngine.dll</HintPath></Reference>"),
        "NeutralReference" => InlineProject(items: "<Reference Include=\"Contoso.Utilities\" />"),
        "WindowsFormsNone" => InlineProject(items: "<None Include=\"lib\\System.Windows.Forms.dll\" />"),
        "GrammarTables" => InlineProject(items: "<None Include=\"grammar\\EpiInfo.Enter.Grammar.cgt\" />"),
        "GrammarTablesWithComma" => InlineProject(items: "<None Include=\"grammar\\EpiInfo,Enter.Grammar.cgt\" />"),
        "GrammarPathSegmentWithComma" => InlineProject(items:
            "<None Include=\"grammar/EpiInfo,Enter.Grammar.CGT\\readme.txt\" />"),
        "GrammarHintPathWithComma" => InlineProject(items:
            "<None Include=\"readme.txt\"><HintPath>grammar\\EpiInfo,Enter.Grammar.cgt</HintPath></None>"),
        "LegacyProjectReference" => InlineProject(items: "<ProjectReference Include=\"..\\..\\Epi.Core\\Epi.Core.csproj\" />"),
        "UnlistedPackage" => InlineProject(items: "<PackageReference Include=\"Newtonsoft.Json\" />"),
        "NetFrameworkTarget" => InlineProject(CleanProperties.Replace(">net10.0<", ">net48<", StringComparison.Ordinal)),
        "NullableRemoved" => InlineProject(CleanProperties.Replace("<Nullable>enable</Nullable>", string.Empty, StringComparison.Ordinal)),
        "WarningsAsErrorsWithoutNullable" => InlineProject(
            CleanProperties.Replace(">nullable<", ">CS0168<", StringComparison.Ordinal)),
        "WarningsAsErrorsOverwritten" => InlineProject(projectChildren:
            "<PropertyGroup><WarningsAsErrors>CS0168</WarningsAsErrors></PropertyGroup>"),
        "WarningsAsErrorsConditional" => InlineProject(CleanProperties.Replace(
            "<WarningsAsErrors>", "<WarningsAsErrors Condition=\"'$(Configuration)' == 'Debug'\">", StringComparison.Ordinal)),
        "WarningsAsErrorsInConditionalGroup" => InlineProject(projectChildren:
            "<PropertyGroup Condition=\"'$(Configuration)' == 'Debug'\">"
            + "<WarningsAsErrors>CS0168</WarningsAsErrors></PropertyGroup>"),
        "WarningsAsErrorsInOtherwise" => InlineProject(projectChildren:
            "<Choose><When Condition=\"'$(Configuration)' == 'Debug'\">"
            + "<PropertyGroup><GenerateDocumentationFile>true</GenerateDocumentationFile></PropertyGroup></When>"
            + "<Otherwise><PropertyGroup><WarningsAsErrors>CS0168</WarningsAsErrors></PropertyGroup></Otherwise></Choose>"),
        "WarningsAsErrorsInTarget" => InlineProject(projectChildren:
            "<Target Name=\"SetWarnings\"><PropertyGroup><WarningsAsErrors>CS0168</WarningsAsErrors></PropertyGroup></Target>"),
        "WarningsAsErrorsUnresolved" => InlineProject(
            CleanProperties.Replace(">nullable<", ">$(OtherWarnings);nullable<", StringComparison.Ordinal)),
        "ImplicitUsingsRemoved" => InlineProject(
            CleanProperties.Replace("<ImplicitUsings>enable</ImplicitUsings>", string.Empty, StringComparison.Ordinal)),
        "ImplicitUsingsDisabled" => InlineProject(CleanProperties.Replace(
            "<ImplicitUsings>enable</ImplicitUsings>", "<ImplicitUsings>disable</ImplicitUsings>", StringComparison.Ordinal)),
        "WarningsNotAsErrorsNullable" => InlineProject(CleanProperties + "<WarningsNotAsErrors>nullable</WarningsNotAsErrors>"),
        "WarningsNotAsErrorsId" => InlineProject(CleanProperties + "<WarningsNotAsErrors>CS8603</WarningsNotAsErrors>"),
        "WarningsNotAsErrorsLowerCaseId" => InlineProject(CleanProperties + "<WarningsNotAsErrors>cs8618</WarningsNotAsErrors>"),
        "NoWarnSelfReference" => InlineProject(CleanProperties
            + "<NoWarn>CS1591</NoWarn><NoWarn>$(NoWarn);CS8603</NoWarn>"),
        "NoWarnNumericId" => InlineProject(CleanProperties + "<NoWarn>8602</NoWarn>"),
        "NoWarnNullable" => InlineProject(CleanProperties + "<NoWarn>nullable</NoWarn>"),
        "NoWarnDelimitedIds" => InlineProject(CleanProperties + "<NoWarn>CS1591; CS9264 , CS0168</NoWarn>"),
        "NoWarnUnresolved" => InlineProject(CleanProperties + "<NoWarn>$(OtherWarnings)</NoWarn>"),
        "NoWarnInConditionalGroup" => InlineProject(projectChildren:
            "<PropertyGroup Condition=\"'$(Configuration)' == 'Debug'\"><NoWarn>CS8603</NoWarn></PropertyGroup>"),
        "WarningLevelZero" => InlineProject(CleanProperties + "<WarningLevel>0</WarningLevel>"),
        "WarningLevelInTarget" => InlineProject(projectChildren:
            "<Target Name=\"SetWarnings\"><PropertyGroup><WarningLevel>0</WarningLevel></PropertyGroup></Target>"),
        "NonSdkImport" => InlineProject(projectChildren: "<Import Project=\"shared.props\" />"),
        "SdkImportsOnly" => $$"""
            <Project>
                <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                <PropertyGroup>{{CleanProperties}}</PropertyGroup>
                <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
            </Project>
            """,
        "SdkOtherImport" => InlineProject(projectChildren: """<Import Project="Other.props" Sdk="Microsoft.NET.Sdk" />"""),
        "DisallowedSdkImport" => InlineProject(sdkAttribute: "",
            projectChildren: """<Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk.Web" />"""),
        "SdkElement" => InlineProject(sdkAttribute: "", projectChildren: """<Sdk Name="Microsoft.NET.Sdk" />"""),
        "UseWpf" => InlineProject(CleanProperties + "<UseWPF>true</UseWPF>"),
        "UseWpfDisabled" => InlineProject(CleanProperties + "<UseWPF>false</UseWPF>"),
        "OldStyleProject" => InlineProject(sdkAttribute: " xmlns=\"http://schemas.microsoft.com/developer/msbuild/2003\""),
        _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "Unknown inline project variant."),
    };

    // With the defaults this is the clean Domain-like template; each variant changes one part of it.
    private static string InlineProject(
        string properties = CleanProperties, string items = "", string sdkAttribute = SdkAttribute, string projectChildren = "") =>
        $"<Project{sdkAttribute}><PropertyGroup>{properties}</PropertyGroup>"
        + (items.Length == 0 ? string.Empty : $"<ItemGroup>{items}</ItemGroup>")
        + projectChildren + "</Project>";
}
