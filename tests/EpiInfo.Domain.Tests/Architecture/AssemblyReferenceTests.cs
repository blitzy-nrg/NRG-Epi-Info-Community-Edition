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
            name => name.StartsWith("System.Net", StringComparison.Ordinal),
            "a type reference in a System.Net namespace");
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
        // The allowlist may grow only with System namespaces outside the barred families.
        Assert.NotEmpty(ReferenceScanner.AllowedNamespaces);

        string[] misplacedAllowed = ReferenceScanner.AllowedNamespaces
            .Where(ns => !ns.StartsWith("System", StringComparison.Ordinal) || ReferenceScanner.IsBarredNamespace(ns))
            .ToArray();
        Assert.True(
            misplacedAllowed.Length == 0,
            "Allowed namespaces must start with System and lie outside the barred families ("
            + string.Join(", ", ReferenceScanner.BarredNamespaceFamilies) + "), but these do not: "
            + string.Join(", ", misplacedAllowed));

        string[] notBarred = NamespacesThatMustBeBarred
            .Where(ns => !ReferenceScanner.IsBarredNamespace(ns))
            .ToArray();
        Assert.True(
            notBarred.Length == 0,
            "These namespaces must be barred by the families ("
            + string.Join(", ", ReferenceScanner.BarredNamespaceFamilies) + "), but are not: "
            + string.Join(", ", notBarred));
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
