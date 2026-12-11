namespace EpiInfo.Api.Tests.Infrastructure;

/// <summary>
/// Locates files of the repository checkout at run time, so tests read <c>testdata/**</c>,
/// <c>docs/parity-notes.md</c> and <c>src/EpiInfo.Api/appsettings*.json</c> where they are instead of carrying
/// copies of their contents.
/// </summary>
/// <remarks>
/// The root is the nearest directory at or above <see cref="AppContext.BaseDirectory"/> that holds
/// <c>EpiInfo.Web.sln</c>. The legacy <c>Epi Info 7.sln</c> sits in the same directory and is never the marker.
/// Every member only builds or lists paths; nothing here writes, moves or deletes a file.
/// </remarks>
public static class RepositoryPaths
{
    private const string SolutionFileName = "EpiInfo.Web.sln";

    // The test output directory never moves during a run, so the walk runs once and its result, or its failure,
    // is shared by every test thread.
    private static readonly Lazy<string> root = new(FindRoot, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The full path of the directory holding <c>EpiInfo.Web.sln</c>.</summary>
    /// <exception cref="InvalidOperationException">No directory at or above the test output holds the solution.</exception>
    public static string Root => root.Value;

    /// <summary><c>testdata/scenarios/check_code_scenarios.json</c>, the check-code scenario catalog.</summary>
    public static string ScenarioFile => Path.Combine(Root, "testdata", "scenarios", "check_code_scenarios.json");

    /// <summary><c>testdata/sql/06_sample_records.sql</c>, the seed script of the shipped sample records.</summary>
    public static string SampleRecordsSql => Path.Combine(Root, "testdata", "sql", "06_sample_records.sql");

    /// <summary><c>testdata/sql/07_synthetic_records.sql</c>, the seed script of the synthetic records.</summary>
    public static string SyntheticRecordsSql => Path.Combine(Root, "testdata", "sql", "07_synthetic_records.sql");

    /// <summary><c>docs/parity-notes.md</c>, the gap register.</summary>
    public static string ParityNotes => Path.Combine(Root, "docs", "parity-notes.md");

    /// <summary><c>src/EpiInfo.Api</c>, the API project directory and its content root.</summary>
    public static string ApiProjectDirectory => Path.Combine(Root, "src", "EpiInfo.Api");

    /// <summary>
    /// Every <c>appsettings*.json</c> directly in <see cref="ApiProjectDirectory"/>, as full paths in ordinal order.
    /// The directory is listed on each access, so a file added during the run is seen.
    /// </summary>
    /// <exception cref="DirectoryNotFoundException"><see cref="ApiProjectDirectory"/> does not exist.</exception>
    public static IReadOnlyList<string> ApiSettingsFiles =>
        Directory.EnumerateFiles(ApiProjectDirectory, "appsettings*.json", SearchOption.TopDirectoryOnly)
            .Order(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// Builds a path below <see cref="Root"/> using one safe directory or file name per segment and the platform's
    /// separator. Returns <see cref="Root"/> if no segments are supplied.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="segments"/> or one of its elements is null.</exception>
    /// <exception cref="ArgumentException">
    /// A segment is empty, <c>.</c>, <c>..</c>, rooted, or contains a forward slash, backslash, or invalid file name
    /// character.
    /// </exception>
    public static string Combine(params string[] segments)
    {
        ArgumentNullException.ThrowIfNull(segments);

        var invalidFileNameChars = Path.GetInvalidFileNameChars();
        foreach (var segment in segments)
        {
            ArgumentNullException.ThrowIfNull(segment, nameof(segments));

            if (segment is "" or "." or "..")
            {
                throw new ArgumentException(
                    $"Segment '{segment}' must name a directory or file and cannot be empty, '.' or '..'.",
                    nameof(segments));
            }

            if (Path.IsPathRooted(segment))
            {
                throw new ArgumentException(
                    $"Segment '{segment}' is rooted; segments are relative to the repository root.",
                    nameof(segments));
            }

            if (segment.Contains('/') || segment.Contains('\\'))
            {
                throw new ArgumentException($"Segment '{segment}' contains a directory separator.", nameof(segments));
            }

            if (segment.IndexOfAny(invalidFileNameChars) >= 0)
            {
                throw new ArgumentException($"Segment '{segment}' contains an invalid file name character.", nameof(segments));
            }
        }

        return Path.Combine([Root, .. segments]);
    }

    private static string FindRoot()
    {
        var start = AppContext.BaseDirectory;

        // BaseDirectory ends with a separator, and Directory.GetParent of such a path returns the same directory,
        // so the separator is trimmed before the walk. The file-system root keeps its separator and has no parent.
        for (var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(start));
             directory is not null;
             directory = Directory.GetParent(directory)?.FullName)
        {
            if (File.Exists(Path.Combine(directory, SolutionFileName)))
            {
                return directory;
            }
        }

        throw new InvalidOperationException($"{SolutionFileName} not found above {start}");
    }
}
