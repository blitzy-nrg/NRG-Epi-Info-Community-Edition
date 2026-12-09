using System;
using System.Linq;
using Xunit;

namespace EpiInfo.Domain.Tests.Architecture;

/// <summary>
/// Compiled-reference guard for <c>EpiInfo.Domain</c>, the counterpart of the project-file guard in
/// <see cref="ProjectReferenceTests"/>. The domain assembly may reference only assemblies of the
/// <c>Microsoft.NETCore.App</c> runtime and only types of the allowlisted <c>System</c> namespaces, so a package,
/// ASP.NET Core, <c>Microsoft.Extensions</c>, the GOLD parser engine, <c>CalithaLib</c>, a legacy Epi Info assembly,
/// or a database, web, UI, XML or file-system type fails it. The negative cases show the scanner reports a forbidden
/// framework namespace and a foreign assembly, so a passing guard is never the result of a scanner that reports
/// nothing.
/// </summary>
public sealed class AssemblyReferenceTests
{
    private static readonly string[] NamespacesThatMustBeBarred =
    [
        "System.Data.SqlClient",
        "System.Net.Http",
        "System.Web",
        "System.Windows.Forms",
        "System.Drawing",
        "System.Xml.Linq",
        "System.IO",
        "Microsoft.Extensions.Logging",
    ];

    [Fact]
    public void DomainReferencesOnlyTheCoreRuntimeAndAllowedNamespaces()
    {
        // global:: keeps the enclosing EpiInfo.Domain.Tests namespace from shadowing the domain assembly's type.
        // ReferenceScanner uses Coverlet's MVID-verified original backup when this assembly is instrumented.
        string path = typeof(global::EpiInfo.Domain.IDataStore).Assembly.Location;
        AssertAssemblyFileExists(path, "EpiInfo.Domain");

        var violations = ReferenceScanner.Scan(path);

        Assert.True(
            violations.Count == 0,
            "EpiInfo.Domain has forbidden references:" + Environment.NewLine
            + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void ScannerReportsAForbiddenFrameworkNamespace()
    {
        // WebClient is obsolete (SYSLIB0014); the type is named only to locate its assembly file.
#pragma warning disable SYSLIB0014
        string path = typeof(System.Net.WebClient).Assembly.Location;
#pragma warning restore SYSLIB0014
        AssertAssemblyFileExists(path, "System.Net.WebClient");

        var violations = ReferenceScanner.Scan(path);

        AssertReports(
            violations,
            ReferenceViolationKind.Namespace,
            name => string.Equals(name, "System.Net", StringComparison.Ordinal),
            "a type reference in the System.Net namespace");
    }

    [Fact]
    public void ScannerReportsTestFrameworkAssemblyAndNamespace()
    {
        string path = typeof(AssemblyReferenceTests).Assembly.Location;
        AssertAssemblyFileExists(path, "EpiInfo.Domain.Tests");

        var violations = ReferenceScanner.Scan(path);

        AssertReports(
            violations,
            ReferenceViolationKind.Assembly,
            name => name.StartsWith("xunit", StringComparison.OrdinalIgnoreCase),
            "an xunit assembly reference");
        AssertReports(
            violations,
            ReferenceViolationKind.Namespace,
            name => string.Equals(name, "Xunit", StringComparison.Ordinal),
            "a type reference in the Xunit namespace");
    }

    [Fact]
    public void AllowlistStaysOutsideBarredFamilies()
    {
        string[] baselineNamespaces =
        [
            "System",
            "System.Collections",
            "System.Collections.Generic",
            "System.Collections.ObjectModel",
            "System.Linq",
            "System.Text",
            "System.Text.RegularExpressions",
            "System.Globalization",
            "System.Threading",
            "System.Threading.Tasks",
            "System.Diagnostics",
            "System.Diagnostics.CodeAnalysis",
            "System.Runtime.CompilerServices",
            "System.Runtime.InteropServices",
            "System.Runtime.Versioning",
            "System.Reflection",
            "System.Buffers",
        ];

        var allowedNamespaces = ReferenceScanner.AllowedNamespaces;
        string[] missing = baselineNamespaces.Except(allowedNamespaces, StringComparer.Ordinal).ToArray();
        Assert.True(missing.Length == 0, "Missing baseline namespaces: " + string.Join(", ", missing));

        string[] misplacedAllowed = allowedNamespaces
            .Where(ns => (!string.Equals(ns, "System", StringComparison.Ordinal)
                    && !ns.StartsWith("System.", StringComparison.Ordinal))
                || ReferenceScanner.IsBarredNamespace(ns))
            .ToArray();
        Assert.True(
            misplacedAllowed.Length == 0,
            "Allowed namespaces must be System or start with System. and lie outside the barred families ("
            + string.Join(", ", ReferenceScanner.BarredNamespaceFamilies) + "), but these do not: "
            + string.Join(", ", misplacedAllowed));

        string[] duplicates = allowedNamespaces
            .GroupBy(ns => ns, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToArray();
        Assert.True(duplicates.Length == 0, "Duplicate allowed namespaces: " + string.Join(", ", duplicates));

        string[] notBarred = NamespacesThatMustBeBarred
            .Where(ns => !ReferenceScanner.IsBarredNamespace(ns))
            .ToArray();
        Assert.True(
            notBarred.Length == 0,
            "These namespaces must be barred by the families ("
            + string.Join(", ", ReferenceScanner.BarredNamespaceFamilies) + "), but are not: "
            + string.Join(", ", notBarred));
    }

    [Fact]
    public void RuntimeAssemblyNamesMatchTheRuntimeDirectory()
    {
        string runtimeDirectory = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        var expected = Directory.GetFiles(runtimeDirectory, "*.dll", SearchOption.TopDirectoryOnly)
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var runtimeAssemblyNames = ReferenceScanner.RuntimeAssemblyNames;

        Assert.Equal(expected, runtimeAssemblyNames.ToHashSet(StringComparer.OrdinalIgnoreCase));
        Assert.Contains("System.Private.CoreLib", runtimeAssemblyNames, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("System.Runtime", runtimeAssemblyNames, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void RuntimeAssemblyInventoriesAreReadOnlyAndCaseInsensitive()
    {
        string runtimeDirectory = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        AssertReadOnly(ReferenceScanner.RuntimeAssemblyNames);
        AssertReadOnly(ReferenceScanner.LoadRuntimeAssemblyNames(runtimeDirectory));

        static void AssertReadOnly(IReadOnlyCollection<string> assemblyNames)
        {
            const string coreLib = "system.private.corelib";
            const string newAssemblyName = "EpiInfo.TestAssembly";
            Assert.IsNotType<HashSet<string>>(assemblyNames, exactMatch: false);
            Assert.Contains(coreLib, Assert.IsAssignableFrom<IReadOnlySet<string>>(assemblyNames));
            string[] original = assemblyNames.Order(StringComparer.Ordinal).ToArray();

            if (assemblyNames is ICollection<string> collection)
            {
                Assert.True(collection.IsReadOnly);
                Assert.Throws<NotSupportedException>(() => collection.Add(newAssemblyName));
                Assert.Throws<NotSupportedException>(() => collection.Remove(coreLib));
                Assert.Throws<NotSupportedException>(() => collection.Clear());
            }

            if (assemblyNames is ISet<string> set)
            {
                Assert.Throws<NotSupportedException>(() => set.Add(newAssemblyName));
            }

            Assert.Equal(original, assemblyNames.Order(StringComparer.Ordinal).ToArray());
        }
    }

    public static TheoryData<string?> InvalidRuntimeDirectories => new()
    {
        null,
        "",
        " ",
        Path.Combine(AppContext.BaseDirectory, ".__missing_runtime_inventory__"),
        AppContext.BaseDirectory,
    };

    [Theory]
    [MemberData(nameof(InvalidRuntimeDirectories))]
    public void RuntimeInventoryCannotBeJudgedWithoutCoreLib(string? runtimeDirectory)
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => ReferenceScanner.LoadRuntimeAssemblyNames(runtimeDirectory));

        Assert.Contains($"'{runtimeDirectory ?? "<null>"}'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("assembly references cannot be judged", exception.Message, StringComparison.Ordinal);
    }

    private static void AssertAssemblyFileExists(string path, string assemblyName) =>
        Assert.True(
            !string.IsNullOrEmpty(path) && System.IO.File.Exists(path),
            $"The {assemblyName} assembly file was not found at '{path}', so its references cannot be scanned.");

    private static void AssertReports(
        IReadOnlyList<ReferenceViolation> violations,
        ReferenceViolationKind kind,
        Func<string, bool> nameMatches,
        string expected) =>
        Assert.True(
            violations.Any(violation => violation.Kind == kind && nameMatches(violation.Name)),
            $"Expected the scanner to report {expected}, but it reported {violations.Count} violation(s):"
            + Environment.NewLine
            + (violations.Count == 0 ? "(none)" : string.Join(Environment.NewLine, violations)));
}
