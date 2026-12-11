using EpiInfo.Domain.Tests.Architecture;
using Xunit;

namespace EpiInfo.CheckCode.Tests;

/// <summary>
/// Compiled-reference guard for <c>EpiInfo.CheckCode</c>. The interpreter may reference only assemblies of the
/// <c>Microsoft.NETCore.App</c> runtime and <c>EpiInfo.Domain</c>, and only types of the allowlisted <c>System</c>
/// namespaces and of <c>EpiInfo.Domain</c>. A package, ASP.NET Core, <c>Microsoft.Extensions</c>, the GOLD parser
/// engine, <c>CalithaLib</c>, a legacy Epi Info assembly, or a database, web, UI, XML or file-system type fails it.
/// The negative cases show the shared scanner reports a forbidden framework namespace and a foreign assembly, so a
/// passing guard is never the result of a scanner that reports nothing.
/// </summary>
public sealed class AssemblyReferenceTests
{
    private const string DomainName = "EpiInfo.Domain";

    private static readonly string[] AllowedExtraAssemblies = [DomainName];

    private static readonly string[] AllowedExtraNamespacePrefixes = [DomainName];

    [Fact]
    public void CheckCodeAssemblyReferencesOnlyTheRuntimeAndDomain()
    {
        string path = CheckCodeAssemblyPath();

        IReadOnlyList<ReferenceViolation> violations = ScanWithCheckCodeAllowances(path);

        Assert.True(
            violations.Count == 0,
            $"EpiInfo.CheckCode ('{path}') may reference only the Microsoft.NETCore.App runtime and {DomainName}, "
            + $"but it holds {violations.Count} forbidden reference(s):{Environment.NewLine}{Describe(violations)}");
    }

    [Fact]
    public void DomainAllowancesAreExercisedByTheCheckCodeAssembly()
    {
        // Without the two allowances the scanner must report EpiInfo.Domain, which shows the positive guard admits a
        // reference the assembly really holds instead of passing because nothing was referenced.
        IReadOnlyList<ReferenceViolation> violations = ReferenceScanner.Scan(CheckCodeAssemblyPath());

        AssertReports(
            violations,
            ReferenceViolationKind.Assembly,
            name => string.Equals(name, DomainName, StringComparison.OrdinalIgnoreCase),
            $"the assembly reference {DomainName}");
        AssertReports(
            violations,
            ReferenceViolationKind.Namespace,
            name => IsSameOrChildNamespace(name, DomainName),
            $"a type reference in {DomainName} or one of its sub-namespaces");
    }

    [Fact]
    public void ScannerReportsSystemNetForWebClientAssembly()
    {
        // WebClient is obsolete (SYSLIB0014); the type is named only to locate its assembly file.
#pragma warning disable SYSLIB0014
        string path = typeof(System.Net.WebClient).Assembly.Location;
#pragma warning restore SYSLIB0014
        AssertAssemblyFileExists(path, "System.Net.WebClient");

        IReadOnlyList<ReferenceViolation> violations = ScanWithCheckCodeAllowances(path);

        AssertReports(
            violations,
            ReferenceViolationKind.Namespace,
            name => string.Equals(name, "System.Net", StringComparison.Ordinal),
            "a type reference in the System.Net namespace");
    }

    [Fact]
    public void ScannerReportsXunitForThisTestAssembly()
    {
        string path = typeof(AssemblyReferenceTests).Assembly.Location;
        AssertAssemblyFileExists(path, "EpiInfo.CheckCode.Tests");

        IReadOnlyList<ReferenceViolation> violations = ScanWithCheckCodeAllowances(path);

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

    private static string CheckCodeAssemblyPath()
    {
        // ReferenceScanner uses Coverlet's MVID-verified original backup when this assembly is instrumented.
        string path = typeof(ICheckCodeInterpreter).Assembly.Location;
        AssertAssemblyFileExists(path, "EpiInfo.CheckCode");
        return path;
    }

    private static IReadOnlyList<ReferenceViolation> ScanWithCheckCodeAllowances(string path) =>
        ReferenceScanner.Scan(path, AllowedExtraAssemblies, AllowedExtraNamespacePrefixes);

    private static void AssertAssemblyFileExists(string path, string assemblyName) =>
        Assert.True(
            !string.IsNullOrEmpty(path) && File.Exists(path),
            $"The {assemblyName} assembly file was not found at '{path}', so its references cannot be scanned.");

    private static void AssertReports(
        IReadOnlyList<ReferenceViolation> violations,
        ReferenceViolationKind kind,
        Func<string, bool> nameMatches,
        string expected) =>
        Assert.True(
            violations.Any(violation => violation.Kind == kind && nameMatches(violation.Name)),
            $"Expected the scanner to report {expected}, but it reported {violations.Count} violation(s):"
            + $"{Environment.NewLine}{Describe(violations)}");

    private static bool IsSameOrChildNamespace(string name, string ns) =>
        string.Equals(name, ns, StringComparison.Ordinal) || name.StartsWith(ns + ".", StringComparison.Ordinal);

    private static string Describe(IReadOnlyList<ReferenceViolation> violations) =>
        violations.Count == 0 ? "(none)" : string.Join(Environment.NewLine, violations);
}
