using System.Collections;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Microsoft.Win32.SafeHandles;

namespace EpiInfo.Api.Hosting;

/// <summary>
/// Serves the built Data Entry client (<c>npm run build</c> writes <c>web/dist</c>) from the API's own
/// origin, so the browser calls relative <c>/api/...</c> URLs and no CORS policy exists. One
/// <see cref="PhysicalFileProvider"/> over the dist directory backs the default-file, static-file and
/// single-page-application fallback registrations through a shared confinement check. Client file lookups
/// reject links and reparse points within the dist tree and paths that
/// <see cref="SpaFallbackConstraint.IsReserved"/> assigns to the server (<c>api</c>, <c>openapi</c>,
/// <c>health</c>).
/// </summary>
public static class ClientAssets
{
    /// <summary>The configuration key of the dist directory (environment variable <c>Client__DistPath</c>).</summary>
    public const string DistPathKey = "Client:DistPath";

    /// <summary>
    /// The dist directory used when <see cref="DistPathKey"/> is unset or blank. It is relative to the
    /// content root <c>src/EpiInfo.Api</c>, which <c>dotnet run --project src/EpiInfo.Api/EpiInfo.Api.csproj</c>
    /// sets, so it resolves to <c>&lt;repository&gt;/web/dist</c>; <c>appsettings.json</c> sets the same
    /// value. An absolute value such as <c>/app/web/dist</c> in the container image is used as given.
    /// </summary>
    public const string DefaultDistPath = "../../web/dist";

    private const string LogCategory = "EpiInfo.Api.Hosting";

    /// <summary>Registers client compression and the routing policy that excludes reserved paths from the fallback.</summary>
    /// <param name="services">The application builder's services.</param>
    public static void AddServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<MatcherPolicy, SpaFallbackMatcherPolicy>());
        services.AddResponseCompression(options =>
        {
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
        });

        // Optimal cuts the bundle size compared with Fastest while taking only a few milliseconds to encode it.
        services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Optimal);
        services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Optimal);
    }

    /// <summary>
    /// Registers the client assets when the configured dist directory exists and is not a link or reparse point.
    /// Otherwise, the API and <c>/health</c> are served without the client.
    /// </summary>
    /// <remarks>
    /// Before <c>Build</c>, call <see cref="AddServices"/> on the builder's services and register the
    /// <see cref="SpaFallbackConstraint"/> parameter policy under <see cref="SpaFallbackConstraint.Name"/>.
    /// Call this method after <c>UseRouting</c>; the static-file middleware serves only requests for
    /// which routing selected no endpoint.
    /// </remarks>
    /// <param name="app">The application being composed.</param>
    /// <returns>
    /// <see langword="true"/> when client serving is registered; <see langword="false"/> when the configured
    /// path is missing, unreadable, a link or reparse point, or not a directory.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// The dist directory is usable but <see cref="AddServices"/> was not called.
    /// </exception>
    public static bool TryUse(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var configured = app.Configuration[DistPathKey];
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = DefaultDistPath;
        }

        var distPath = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, configured)));

        var attributes = ConfinedFileProvider.ReadAttributes(distPath).GetValueOrDefault();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            logger.LogWarning("Client assets directory is a link or reparse point; only the API is served.");
            return false;
        }

        if ((attributes & FileAttributes.Directory) == 0
            || ConfinedFileProvider.ResolveCanonicalRoot(distPath) is not { } canonicalRoot)
        {
            logger.LogInformation("Client assets directory not found; only the API is served.");
            return false;
        }

        if (!app.Services.GetServices<MatcherPolicy>().Any(policy => policy is SpaFallbackMatcherPolicy))
        {
            throw new InvalidOperationException("Call ClientAssets.AddServices on the builder's services before Build.");
        }

        // A single provider for all three registrations: UseStaticFiles without options would serve
        // wwwroot instead, and a second provider could disagree with the fallback about index.html.
        var provider = new ConfinedFileProvider(new PhysicalFileProvider(canonicalRoot));
        app.Lifetime.ApplicationStopped.Register(provider.Dispose);

        var assetPrefix = "assets" + Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fileOptions = new StaticFileOptions
        {
            FileProvider = provider,
            OnPrepareResponse = context =>
            {
                // A route such as /assets/route can still be served by index.html.
                var isAsset = context.File is ConfinedFileProvider.ConfinedFileInfo file
                    && file.RelativePath.StartsWith(assetPrefix, pathComparison);
                var headers = context.Context.Response.Headers;
                headers.CacheControl = isAsset ? "public, max-age=31536000, immutable" : "no-cache";
                // Identity responses must vary too, so caches distinguish them from compressed responses.
                headers.AppendCommaSeparatedValues(HeaderNames.Vary, HeaderNames.AcceptEncoding);

                // Different content codings share this tag, so it cannot be a strong validator.
                if (EntityTagHeaderValue.TryParse(headers.ETag.ToString(), out var tag) && IsStrongTag(tag))
                {
                    headers.ETag = new EntityTagHeaderValue(tag.Tag, isWeak: true).ToString();
                }
            },
        };

        // Reserved paths skip both compression and static files. The client branch rejoins before the fallback.
        app.UseWhen(
            context => !SpaFallbackConstraint.IsReserved(context.Request.Path),
            branch =>
            {
                branch.UseResponseCompression();
                branch.Use(ApplyClientTagPreconditions);
                branch.UseDefaultFiles(new DefaultFilesOptions { FileProvider = provider });
                branch.UseStaticFiles(fileOptions);
            });

        // The matcher policy removes this fallback from reserved paths before method selection, so a
        // wrong method gets a 405 with the server's Allow. The constraint still rejects file extensions
        // so a missing asset gets a 404 instead of index.html.
        app.MapFallbackToFile(
            "{*path:" + SpaFallbackConstraint.Name + "}",
            "index.html",
            fileOptions)
            .WithMetadata(new SpaFallbackMetadata());

        return true;
    }

    private static Task ApplyClientTagPreconditions(HttpContext context, RequestDelegate next)
    {
        var headers = context.Request.Headers;
        if (!headers.ContainsKey(HeaderNames.IfNoneMatch)
            && !headers.ContainsKey(HeaderNames.IfMatch)
            && !headers.ContainsKey(HeaderNames.IfRange))
        {
            return next(context);
        }

        // StaticFileMiddleware compares against its internal strong tag even for If-None-Match.
        // Adapt entity-tag conditions to the weak tag exposed to clients.
        var request = context.Request.GetTypedHeaders();
        var ifNoneMatch = request.IfNoneMatch;
        if (ifNoneMatch.Any(tag => tag.IsWeak))
        {
            request.IfNoneMatch = [.. ifNoneMatch.Select(tag => tag.IsWeak ? new EntityTagHeaderValue(tag.Tag) : tag)];
        }

        var ifMatch = request.IfMatch;
        if (ifMatch.Any(IsStrongTag))
        {
            request.IfMatch = [.. ifMatch.Select(tag => IsStrongTag(tag) ? new EntityTagHeaderValue(tag.Tag, isWeak: true) : tag)];
        }

        if (request.IfRange?.EntityTag is { } ifRange && IsStrongTag(ifRange))
        {
            request.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue(ifRange.Tag, isWeak: true));
        }

        return next(context);
    }

    private static bool IsStrongTag(EntityTagHeaderValue tag) => !tag.IsWeak && !tag.Equals(EntityTagHeaderValue.Any);
}

/// <summary>
/// Allows physical lookups only for unambiguous, non-reserved paths with no links or reparse points
/// from the dist root to the requested entry, inclusive.
/// </summary>
/// <remarks>
/// The root is canonicalized at startup. On Linux and Windows, both the metadata lookup and each read verify
/// the opened handle's path against the expected canonical path. Static file middleware gets no physical path
/// to reopen. On other platforms, verification rechecks the directory tree after opening rather than checking
/// the handle itself; a path changed during the open and restored before the recheck can go undetected.
/// </remarks>
internal sealed class ConfinedFileProvider(PhysicalFileProvider inner) : IFileProvider, IDisposable
{
    private const FileAttributes DirectoryOrLink = FileAttributes.Directory | FileAttributes.ReparsePoint;
    private readonly string root = Path.TrimEndingDirectorySeparator(inner.Root);

    /// <inheritdoc />
    public IFileInfo GetFileInfo(string subpath)
    {
        if (!TryGetAllowedRelativePath(subpath, out var relativePath))
        {
            return new NotFoundFileInfo(subpath);
        }

        var file = inner.GetFileInfo(subpath);
        if (!file.Exists)
        {
            return new NotFoundFileInfo(subpath);
        }

        try
        {
            using var stream = OpenVerifiedFile(relativePath);
            if (stream is null)
            {
                return new NotFoundFileInfo(subpath);
            }

            var handle = stream.SafeFileHandle;
            return new ConfinedFileInfo(this, file.Name, relativePath,
                RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle));
        }
        catch (Exception failure) when (IsFileSystemFailure(failure))
        {
            return new NotFoundFileInfo(subpath);
        }
    }

    /// <inheritdoc />
    public IDirectoryContents GetDirectoryContents(string subpath)
    {
        if (!TryGetAllowedRelativePath(subpath, out _))
        {
            return NotFoundDirectoryContents.Singleton;
        }

        var contents = inner.GetDirectoryContents(subpath);
        return contents.Exists ? new ConfinedDirectoryContents(this, contents, subpath) : NotFoundDirectoryContents.Singleton;
    }

    /// <inheritdoc />
    public IChangeToken Watch(string filter) => inner.Watch(filter);

    /// <inheritdoc />
    public void Dispose() => inner.Dispose();

    /// <summary>Resolves startup ancestor links, returning null when the real root cannot be determined.</summary>
    internal static string? ResolveCanonicalRoot(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return WindowsPath.GetDirectoryPath(path);
            }

            var linkBudget = 40;
            return ResolveUnixDirectory(path, Path.DirectorySeparatorChar.ToString(), ref linkBudget);
        }
        catch (Exception failure) when (IsFileSystemFailure(failure))
        {
            return null;
        }
    }

    private static string? ResolveUnixDirectory(string path, string resolved, ref int linkBudget)
    {
        if (Path.IsPathRooted(path))
        {
            resolved = Path.DirectorySeparatorChar.ToString();
        }

        var segments = path.AsSpan();
        foreach (var range in segments.Split(Path.DirectorySeparatorChar))
        {
            var segment = segments[range];
            if (segment.IsEmpty || segment.SequenceEqual("."))
            {
                continue;
            }

            if (segment.SequenceEqual(".."))
            {
                resolved = Path.GetDirectoryName(resolved) ?? resolved;
                continue;
            }

            var candidate = Path.Join(resolved.AsSpan(), segment);
            var target = new DirectoryInfo(candidate).LinkTarget;
            if (target is not null)
            {
                if (linkBudget-- == 0 || ResolveUnixDirectory(target, resolved, ref linkBudget) is not { } directory)
                {
                    return null;
                }

                resolved = directory;
            }
            else if (ReadAttributes(candidate) is { } attributes && (attributes & DirectoryOrLink) == FileAttributes.Directory)
            {
                resolved = candidate;
            }
            else
            {
                return null;
            }
        }

        return resolved;
    }

    /// <summary>Reads fresh filesystem attributes, returning null for missing or unreadable entries.</summary>
    internal static FileAttributes? ReadAttributes(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return attributes == (FileAttributes)(-1) ? null : attributes;
        }
        catch (Exception failure) when (IsFileSystemFailure(failure))
        {
            return null;
        }
    }

    private static bool IsFileSystemFailure(Exception failure) =>
        failure is ArgumentException or IOException or NotSupportedException
            or UnauthorizedAccessException or System.Security.SecurityException;

    private bool TryGetAllowedRelativePath(string subpath, out string relativePath)
    {
        relativePath = string.Empty;
        if (HasAmbiguousSyntax(subpath))
        {
            return false;
        }

        try
        {
            // Resolve the same slash-trimmed subpath as the inner provider before applying the reserved rule.
            var fullPath = Path.GetFullPath(Path.Combine(root, subpath.TrimStart('/')));
            relativePath = Path.GetRelativePath(root, fullPath);
        }
        catch (Exception failure) when (failure is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }

        return !Path.IsPathRooted(relativePath)
            && SpaFallbackConstraint.ClassifyFirstSegment(new PathString("/" + relativePath)) == ReservedPathSegment.None
            && HasUnlinkedPath(relativePath);
    }

    private bool HasUnlinkedPath(string relativePath)
    {
        if (ReadAttributes(root) is not { } attributes
            || (attributes & DirectoryOrLink) != FileAttributes.Directory)
        {
            return false;
        }

        if (relativePath == ".")
        {
            return true;
        }

        // Check parents before their children, without a trailing separator that could dereference a link.
        var path = root;
        var segments = relativePath.AsSpan().TrimEnd(Path.DirectorySeparatorChar);
        foreach (var range in segments.Split(Path.DirectorySeparatorChar))
        {
            var segment = segments[range];
            if (segment.SequenceEqual(".."))
            {
                return false;
            }

            path = Path.Join(path.AsSpan(), segment);
            if (ReadAttributes(path) is not { } component || (component & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
        }

        return true;
    }

    private FileStream? OpenVerifiedFile(string relativePath)
    {
        var expectedPath = Path.Join(root, relativePath);
        FileStream? stream = null;
        try
        {
            stream = new FileStream(expectedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (!stream.CanSeek || !HasExpectedPath(stream.SafeFileHandle, expectedPath, relativePath))
            {
                return null;
            }

            var verified = stream;
            stream = null;
            return verified;
        }
        catch (Exception failure) when (IsFileSystemFailure(failure))
        {
            return null;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private bool HasExpectedPath(SafeFileHandle handle, string expectedPath, string relativePath)
    {
        if (OperatingSystem.IsLinux())
        {
            var addRef = false;
            try
            {
                handle.DangerousAddRef(ref addRef);
                var descriptor = handle.DangerousGetHandle().ToInt64();
                var actualPath = File.ResolveLinkTarget($"/proc/self/fd/{descriptor}", returnFinalTarget: false)?.FullName;
                return string.Equals(expectedPath, actualPath, StringComparison.Ordinal);
            }
            finally
            {
                if (addRef)
                {
                    handle.DangerousRelease();
                }
            }
        }

        if (OperatingSystem.IsWindows())
        {
            return string.Equals(expectedPath, WindowsPath.GetFilePath(handle), StringComparison.OrdinalIgnoreCase);
        }

        return HasUnlinkedPath(relativePath)
            && string.Equals(root, ResolveCanonicalRoot(root), StringComparison.Ordinal);
    }

    private static bool HasAmbiguousSyntax(string subpath)
    {
        // Windows uses '\' to separate segments, ':' for streams (e.g. ::$INDEX_ALLOCATION), and '~' in 8.3 aliases.
        // It trims trailing '.' or ' ' too. These can hide reserved segments, so reject them on every OS for consistent lookups.
        foreach (var character in subpath)
        {
            if (character is '\\' or ':' or '~' || char.IsControl(character))
            {
                return true;
            }
        }

        var path = subpath.AsSpan();
        foreach (var range in path.Split('/'))
        {
            var segment = path[range];
            // This also rejects the dot and dot-dot segments.
            if (!segment.IsEmpty && segment[^1] is '.' or ' ')
            {
                return true;
            }
        }

        return false;
    }

    private sealed class ConfinedDirectoryContents(
        ConfinedFileProvider provider, IDirectoryContents contents, string subpath) : IDirectoryContents
    {
        public bool Exists => contents.Exists;

        public IEnumerator<IFileInfo> GetEnumerator()
        {
            var prefix = subpath.TrimEnd('/') + "/";
            foreach (var entry in contents)
            {
                if (entry.IsDirectory)
                {
                    yield return entry;
                    continue;
                }

                var file = provider.GetFileInfo(prefix + entry.Name);
                if (file.Exists)
                {
                    yield return file;
                }
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    internal sealed class ConfinedFileInfo(
        ConfinedFileProvider provider, string name, string relativePath, long length, DateTimeOffset lastModified) : IFileInfo
    {
        public bool Exists => true;
        public string Name { get; } = name;
        public string RelativePath { get; } = relativePath;
        public long Length { get; } = length;
        public DateTimeOffset LastModified { get; } = lastModified;
        public bool IsDirectory => false;
        public string? PhysicalPath => null;

        public Stream CreateReadStream()
        {
            if (provider.HasUnlinkedPath(RelativePath) && provider.OpenVerifiedFile(RelativePath) is { } stream)
            {
                return stream;
            }

            throw new FileNotFoundException("Client asset is no longer available.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static class WindowsPath
    {
        private const uint FileReadAttributes = 0x0080;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileNameNormalized = 0;
        private const uint VolumeNameDos = 0;
        private const string ExtendedPrefix = @"\\?\";
        private const string ExtendedUncPrefix = @"\\?\UNC\";

        internal static string? GetDirectoryPath(string path)
        {
            using var handle = CreateFileW(path, FileReadAttributes, FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
            return handle.IsInvalid ? null : GetFilePath(handle);
        }

        internal static string? GetFilePath(SafeFileHandle handle)
        {
            var buffer = new StringBuilder(260);
            while (true)
            {
                var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, FileNameNormalized | VolumeNameDos);
                if (length == 0)
                {
                    return null;
                }

                if (length < buffer.Capacity)
                {
                    var path = buffer.ToString();
                    if (path.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        return @"\\" + path[ExtendedUncPrefix.Length..];
                    }

                    return path.StartsWith(ExtendedPrefix, StringComparison.Ordinal) ? path[ExtendedPrefix.Length..] : path;
                }

                buffer.Capacity = checked((int)length + 1);
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, FileShare shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] StringBuilder filePath,
            uint filePathLength, uint flags);
    }
}

/// <summary>Marks the client fallback endpoint for routing's reserved-path policy.</summary>
internal sealed class SpaFallbackMetadata;

/// <summary>Builds reserved-path routing branches without the client fallback's HTTP methods.</summary>
internal sealed class SpaFallbackMatcherPolicy : MatcherPolicy, INodeBuilderPolicy
{
    // Split the candidate set before HttpMethodMatcherPolicy (order -1000) builds its method edges.
    public override int Order => -1001;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) => endpoints.Any(IsFallback);

    public IReadOnlyList<PolicyNodeEdge> GetEdges(IReadOnlyList<Endpoint> endpoints) =>
    [
        new(true, endpoints.Where(endpoint => !IsFallback(endpoint)).ToArray()),
        new(false, endpoints),
    ];

    public PolicyJumpTable BuildJumpTable(int exitDestination, IReadOnlyList<PolicyJumpTableEdge> edges)
    {
        var reservedDestination = exitDestination;
        var otherDestination = exitDestination;
        foreach (var edge in edges)
        {
            if (edge.State is true)
            {
                reservedDestination = edge.Destination;
            }
            else if (edge.State is false)
            {
                otherDestination = edge.Destination;
            }
        }

        return new ReservedPathJumpTable(reservedDestination, otherDestination);
    }

    private static bool IsFallback(Endpoint endpoint) => endpoint.Metadata.GetMetadata<SpaFallbackMetadata>() is not null;

    private sealed class ReservedPathJumpTable(int reservedDestination, int otherDestination) : PolicyJumpTable
    {
        public override int GetDestination(HttpContext httpContext) =>
            SpaFallbackConstraint.IsReserved(httpContext.Request.Path) ? reservedDestination : otherDestination;
    }
}
