// Linked into tests/EpiInfo.CheckCode.Tests as well, so this file names every namespace it uses and relies on
// no implicit using, no xunit type and no other file of either test project.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

namespace EpiInfo.Domain.Tests.Architecture;

/// <summary>The kind of reference a <see cref="ReferenceViolation"/> reports.</summary>
internal enum ReferenceViolationKind
{
    /// <summary>A referenced assembly outside the <c>Microsoft.NETCore.App</c> runtime and the allowed extras.</summary>
    Assembly,

    /// <summary>A referenced type whose namespace is outside the allowlist.</summary>
    Namespace,
}

/// <summary>One forbidden reference found in a compiled assembly.</summary>
/// <param name="Kind">Whether an assembly or a type reference is reported.</param>
/// <param name="Name">The referenced assembly name, or the namespace of the referenced type.</param>
/// <param name="Detail">
/// For an assembly, its version and the reason; for a type, its full name with nested types joined by <c>+</c>.
/// </param>
internal sealed record ReferenceViolation(ReferenceViolationKind Kind, string Name, string Detail)
{
    public override string ToString() => Kind == ReferenceViolationKind.Assembly
        ? $"assembly reference '{Name}' ({Detail})"
        : $"type reference '{Detail}' in namespace '{Name}'";
}

/// <summary>
/// Reads compiled assembly metadata and reports assembly references outside the <c>Microsoft.NETCore.App</c>
/// runtime unless their names are passed to <see cref="Scan"/> in <c>extraAllowedAssemblies</c> (compared ignoring case).
/// It also reports type references whose namespaces are outside <see cref="AllowedNamespaces"/> unless
/// <c>extraAllowedNamespacePrefixes</c> includes their namespace or one of its parents.
/// The <see cref="BarredNamespaceFamilies"/> (database, web, UI, XML, file-system and <c>Microsoft.*</c>) are always
/// rejected, even if an extra prefix matches.
/// </summary>
internal static class ReferenceScanner
{
    private const string AssemblyReason = "not in Microsoft.NETCore.App";

    private static readonly Lazy<IReadOnlyCollection<string>> RuntimeAssemblies =
        new(() => LoadRuntimeAssemblyNames(RuntimeEnvironment.GetRuntimeDirectory()));

    /// <summary>Namespaces a scanned assembly may reference types from, matched exactly and ordinally.</summary>
    public static IReadOnlyList<string> AllowedNamespaces { get; } =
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

        // Additions outside the barred families, each with the reason it is needed.
        // ConcurrentDictionary for the optional cache from program text to its immutable syntax tree.
        "System.Collections.Concurrent",
        // Immutable collections for the immutable check-code syntax nodes.
        "System.Collections.Immutable",
        // Frozen lookup tables for keywords and field indexes.
        "System.Collections.Frozen",
        // [GeneratedCode], which the [GeneratedRegex] source generator emits.
        "System.CodeDom.Compiler",
        // [EditorBrowsable], which source generators emit.
        "System.ComponentModel",
        // BitOperations and generic-math helpers that generated regex code may call.
        "System.Numerics",
    ];

    /// <summary>
    /// Namespace families that are never allowed: a namespace starting with one of these fails even when an
    /// extra prefix passed to <see cref="Scan"/> would otherwise admit it.
    /// </summary>
    public static IReadOnlyList<string> BarredNamespaceFamilies { get; } =
    [
        "System.Data",
        "System.Net",
        "System.Web",
        "System.Windows",
        "System.Drawing",
        "System.Xml",
        "System.IO",
        "Microsoft",
    ];

    /// <summary>
    /// File names, without extension, of the DLLs in the directory returned by
    /// <see cref="RuntimeEnvironment.GetRuntimeDirectory"/>, compared ignoring case.
    /// </summary>
    /// <exception cref="InvalidOperationException">The runtime directory has no usable assembly inventory.</exception>
    public static IReadOnlyCollection<string> RuntimeAssemblyNames => RuntimeAssemblies.Value;

    /// <summary>True when <paramref name="ns"/> starts, ordinally, with a barred namespace family.</summary>
    public static bool IsBarredNamespace(string ns)
    {
        ArgumentNullException.ThrowIfNull(ns);
        return BarredNamespaceFamilies.Any(family => ns.StartsWith(family, StringComparison.Ordinal));
    }

    /// <summary>
    /// Scans the assembly at <paramref name="assemblyPath"/> and returns its violations, distinct and ordered by
    /// kind, name and detail.
    /// </summary>
    /// <param name="assemblyPath">Path of the compiled assembly to read.</param>
    /// <param name="extraAllowedAssemblies">Further assembly names to allow, compared ignoring case.</param>
    /// <param name="extraAllowedNamespacePrefixes">
    /// Further namespaces to allow together with their sub-namespaces; a barred family is never admitted.
    /// </param>
    public static IReadOnlyList<ReferenceViolation> Scan(
        string assemblyPath,
        IReadOnlyCollection<string>? extraAllowedAssemblies = null,
        IReadOnlyCollection<string>? extraAllowedNamespacePrefixes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);

        var allowedAssemblies = new HashSet<string>(RuntimeAssemblyNames, StringComparer.OrdinalIgnoreCase);
        if (extraAllowedAssemblies is not null)
        {
            allowedAssemblies.UnionWith(extraAllowedAssemblies);
        }

        IReadOnlyCollection<string> namespacePrefixes = extraAllowedNamespacePrefixes ?? [];

        using FileStream stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        MetadataReader reader = ReadMetadata(peReader, assemblyPath);
        string? trackerName = FindCoverletTracker(reader);
        if (trackerName is null)
        {
            return ScanReferences(reader, allowedAssemblies, namespacePrefixes);
        }

        // Coverlet rewrites the test output in place. Its backup preserves project references without the injected ones.
        string backupPath = Path.Combine(Path.GetTempPath(), trackerName + ".dll");
        try
        {
            using FileStream backupStream = File.OpenRead(backupPath);
            using var backupReader = new PEReader(backupStream);
            MetadataReader original = ReadMetadata(backupReader, backupPath);
            Guid moduleId = reader.GetGuid(reader.GetModuleDefinition().Mvid);
            if (moduleId == Guid.Empty || moduleId != original.GetGuid(original.GetModuleDefinition().Mvid)
                || FindCoverletTracker(original) is not null)
            {
                throw new InvalidOperationException("The backup is not the uninstrumented original module.");
            }

            return ScanReferences(original, allowedAssemblies, namespacePrefixes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or BadImageFormatException)
        {
            throw new InvalidOperationException(
                $"Instrumented module '{assemblyPath}' cannot be judged using backup '{backupPath}': {exception.Message}",
                exception);
        }
    }

    private static MetadataReader ReadMetadata(PEReader peReader, string assemblyPath)
    {
        try
        {
            if (!peReader.HasMetadata)
            {
                throw new InvalidOperationException($"'{assemblyPath}' has no .NET metadata, so it cannot be scanned.");
            }

            return peReader.GetMetadataReader();
        }
        catch (BadImageFormatException exception)
        {
            // PEReader's own message names no file, so a guard failure would not say which assembly is broken.
            throw new InvalidOperationException(
                $"'{assemblyPath}' is not a readable .NET assembly: {exception.Message}", exception);
        }
    }

    private static string? FindCoverletTracker(MetadataReader reader)
    {
        string moduleName = reader.GetString(reader.GetModuleDefinition().Name);
        string prefix = Path.GetFileNameWithoutExtension(moduleName) + "_";
        foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
        {
            TypeDefinition type = reader.GetTypeDefinition(handle);
            if (!reader.StringComparer.Equals(type.Namespace, "Coverlet.Core.Instrumentation.Tracker"))
            {
                continue;
            }

            string name = reader.GetString(type.Name);
            if (name.StartsWith(prefix, StringComparison.Ordinal)
                && Guid.TryParseExact(name.AsSpan(prefix.Length), "D", out _))
            {
                return name;
            }
        }

        return null;
    }

    private static IReadOnlyList<ReferenceViolation> ScanReferences(
        MetadataReader reader,
        IReadOnlySet<string> allowedAssemblies,
        IReadOnlyCollection<string> namespacePrefixes)
    {
        var violations = new HashSet<ReferenceViolation>();

        foreach (AssemblyReferenceHandle handle in reader.AssemblyReferences)
        {
            AssemblyReference reference = reader.GetAssemblyReference(handle);
            string name = reader.GetString(reference.Name);
            if (!allowedAssemblies.Contains(name))
            {
                violations.Add(new ReferenceViolation(
                    ReferenceViolationKind.Assembly, name, $"Version={reference.Version}; {AssemblyReason}"));
            }
        }

        // Only type references are judged. Type definitions are the assembly's own types, including attributes
        // such as NullableAttribute and Microsoft.CodeAnalysis.EmbeddedAttribute that the compiler embeds.
        foreach (TypeReferenceHandle handle in reader.TypeReferences)
        {
            (string ns, string fullName) = DescribeTypeReference(reader, handle);
            if (!IsAllowedNamespace(ns, namespacePrefixes))
            {
                violations.Add(new ReferenceViolation(ReferenceViolationKind.Namespace, ns, fullName));
            }
        }

        return violations
            .OrderBy(violation => violation.Kind)
            .ThenBy(violation => violation.Name, StringComparer.Ordinal)
            .ThenBy(violation => violation.Detail, StringComparer.Ordinal)
            .ToList()
            .AsReadOnly();
    }

    private static bool IsAllowedNamespace(string ns, IReadOnlyCollection<string> extraPrefixes)
    {
        // The barred check comes first and decides alone, so no extra prefix can admit a barred family.
        if (ns.Length == 0 || IsBarredNamespace(ns))
        {
            return false;
        }

        if (AllowedNamespaces.Contains(ns, StringComparer.Ordinal))
        {
            return true;
        }

        return extraPrefixes.Any(prefix =>
            prefix.Length > 0
            && (string.Equals(ns, prefix, StringComparison.Ordinal)
                || ns.StartsWith(prefix + ".", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Returns the namespace and full name of a type reference. A nested type is resolved through its enclosing
    /// references and takes the namespace of the outermost one, for example
    /// <c>System.Diagnostics.DebuggableAttribute+DebuggingModes</c>.
    /// </summary>
    private static (string Namespace, string FullName) DescribeTypeReference(
        MetadataReader reader,
        TypeReferenceHandle handle)
    {
        TypeReference reference = reader.GetTypeReference(handle);
        string fullName = reader.GetString(reference.Name);

        // Valid metadata never nests a reference inside itself; the bound stops a malformed file from looping.
        int remaining = reader.TypeReferences.Count;
        while (reference.ResolutionScope.Kind == HandleKind.TypeReference)
        {
            if (--remaining < 0)
            {
                throw new BadImageFormatException(
                    $"The enclosing-type chain of type reference '{fullName}' does not terminate.");
            }

            reference = reader.GetTypeReference((TypeReferenceHandle)reference.ResolutionScope);
            fullName = reader.GetString(reference.Name) + "+" + fullName;
        }

        string ns = reader.GetString(reference.Namespace);
        return (ns, ns.Length == 0 ? fullName : ns + "." + fullName);
    }

    /// <summary>Loads assembly names only from the top-level DLLs in the specified runtime directory.</summary>
    /// <exception cref="InvalidOperationException">The directory cannot supply a runtime assembly inventory.</exception>
    internal static IReadOnlyCollection<string> LoadRuntimeAssemblyNames(string? runtimeDirectory)
    {
        string message = "No Microsoft.NETCore.App assembly inventory containing System.Private.CoreLib.dll "
            + $"was found in '{runtimeDirectory ?? "<null>"}'; assembly references cannot be judged.";
        if (string.IsNullOrWhiteSpace(runtimeDirectory))
        {
            throw new InvalidOperationException(message);
        }

        HashSet<string> assemblyNames;
        try
        {
            assemblyNames = Directory.EnumerateFiles(runtimeDirectory, "*.dll", SearchOption.TopDirectoryOnly)
                .Select(path => Path.GetFileNameWithoutExtension(path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new InvalidOperationException(message, exception);
        }

        if (!assemblyNames.Contains("System.Private.CoreLib"))
        {
            throw new InvalidOperationException(message);
        }

        return new ReadOnlySet<string>(assemblyNames);
    }
}
