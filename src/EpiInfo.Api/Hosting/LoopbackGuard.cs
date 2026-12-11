using System.Globalization;
using System.Net;
using System.Text;
using EpiInfo.Api.Endpoints;
using EpiInfo.Api.Errors;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace EpiInfo.Api.Hosting;

/// <summary>
/// Thrown when the listen configuration or the server's reported addresses do not establish a
/// plain-HTTP binding on <c>127.0.0.1</c> only, or the framework log floor is not registered.
/// </summary>
/// <remarks>
/// The messages chosen by <see cref="LoopbackGuard"/> may include a configuration key or counts,
/// but never a configured or reported value. They are safe to write to standard error or a log.
/// </remarks>
public sealed class LoopbackGuardException : InvalidOperationException
{
    /// <summary>Creates the exception with a diagnostic safe to emit.</summary>
    /// <param name="message">The diagnostic, without any configured or reported value.</param>
    public LoopbackGuardException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Enforces the API's loopback boundary: it listens on exactly one
/// <c>http://127.0.0.1:&lt;port&gt;</c> endpoint and accepts only the two local HTTP host names.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Validate"/> runs before the host is built, so a refused configuration binds nothing;
/// the caller then makes the returned port authoritative with an explicit
/// <c>Listen(IPAddress.Loopback, port)</c>. <see cref="VerifyListening(WebApplication)"/> runs after
/// start-up to verify the server's reported addresses and the <see cref="FrameworkLogFloor"/>
/// registration; stopping the host on failure is the caller's job.
/// </para>
/// <para>Stateless and thread-safe.</para>
/// </remarks>
public static class LoopbackGuard
{
    private const string LoopbackHost = "127.0.0.1";
    private const string HttpScheme = "http://";
    private const int MaxPortDigits = 5;
    private const string KestrelEndpointsKey = "Endpoints";
    private const string LoggerCategory = "EpiInfo.Api.Hosting";

    // WebApplication.CreateBuilder strips the ASPNETCORE_ and DOTNET_ prefixes into http_ports and
    // https_ports, while the unprefixed environment provider and in-memory sources expose the full
    // names as keys of their own. Checking every spelling keeps the rule independent of which
    // provider supplied the value.
    private static readonly string[] PortKeys =
    [
        WebHostDefaults.HttpPortsKey,
        WebHostDefaults.HttpsPortsKey,
        "ASPNETCORE_HTTP_PORTS",
        "ASPNETCORE_HTTPS_PORTS",
        "DOTNET_HTTP_PORTS",
        "DOTNET_HTTPS_PORTS",
    ];

    /// <summary>
    /// Whether the request authority names exactly <c>127.0.0.1</c> or <c>localhost</c>, ignoring the port and host casing.
    /// </summary>
    public static bool IsAllowedRequestAuthority(HostString authority)
    {
        var host = authority.Host;
        return string.Equals(host, LoopbackHost, StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Rejects non-local authorities on all requests and explicit non-local origins on unsafe requests that
    /// an application endpoint will handle, before serving content or reading a request body.
    /// </summary>
    /// <remarks>
    /// Runs after routing. The Origin check allows HTTP origins on <c>127.0.0.1</c>, <c>localhost</c>, or
    /// <c>[::1]</c>. It leaves unmatched paths and routing's 405 and 415 rejections to the status branch,
    /// and does not require an Origin from command-line clients.
    /// </remarks>
    internal static Task ValidateRequestAuthority(HttpContext context, RequestDelegate next)
    {
        // A browser may resolve a different hostname to loopback and treat the request as same-origin.
        // Compare the host as received; do not decode or normalize it into a different name.
        var request = context.Request;
        var authority = new HostString(request.Headers.Host.ToString());
        if (!IsAllowedRequestAuthority(authority))
        {
            if (HealthEndpoint.Serves(context))
            {
                return HealthEndpoint.WriteUnhealthyAsync(context);
            }

            throw ApiProblemException.BadRequest("Host", "The Host header must name 127.0.0.1 or localhost.");
        }

        var method = request.Method;
        if (context.GetEndpoint() is RouteEndpoint
            && !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method)
            && !HttpMethods.IsOptions(method) && !HttpMethods.IsTrace(method)
            && request.Headers.TryGetValue(HeaderNames.Origin, out var origins)
            && (origins.Count != 1 || !IsAllowedRequestOrigin(origins[0])))
        {
            throw ApiProblemException.BadRequest(
                HeaderNames.Origin, "Requests that change data must come from a page served by 127.0.0.1, ::1 or localhost.");
        }

        return next(context);
    }

    private static bool IsAllowedRequestOrigin(string? origin)
    {
        // Compare the raw host spelling rather than using Uri, which can normalize other IP spellings.
        var text = origin.AsSpan();
        if (!text.StartsWith(HttpScheme, StringComparison.Ordinal))
        {
            return false;
        }

        var authority = text[HttpScheme.Length..];
        int hostEnd;
        if (!authority.IsEmpty && authority[0] == '[')
        {
            var closingBracket = authority.IndexOf(']');
            if (closingBracket < 0 || !authority[..(closingBracket + 1)].SequenceEqual("[::1]"))
            {
                return false;
            }

            hostEnd = closingBracket + 1;
        }
        else
        {
            var colon = authority.IndexOf(':');
            hostEnd = colon < 0 ? authority.Length : colon;
            var host = authority[..hostEnd];
            if (!host.SequenceEqual(LoopbackHost) && !Ascii.EqualsIgnoreCase(host, "localhost"))
            {
                return false;
            }
        }

        var suffix = authority[hostEnd..];
        if (suffix.IsEmpty)
        {
            return true;
        }

        if (suffix[0] != ':')
        {
            return false;
        }

        // Vite rewrites Host for the IPv4 API even when serving the client on ::1.
        // The browser's Origin port need not match the rewritten Host.
        var port = suffix[1..];
        return port.Length is > 0 and <= MaxPortDigits
            && !port.ContainsAnyExceptInRange('0', '9')
            && ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    /// <summary>
    /// Refuses every listen configuration except exactly one <c>http://127.0.0.1:&lt;port&gt;</c>
    /// URL and returns that port.
    /// </summary>
    /// <remarks>
    /// The checks run in this order and the first failure throws:
    /// <list type="number">
    /// <item>the <c>Kestrel:Endpoints</c> section must be absent, not merely empty, because Kestrel
    /// binds the endpoints it declares in addition to the ones defined in code;</item>
    /// <item><c>http_ports</c>, <c>https_ports</c> and their <c>ASPNETCORE_</c> and <c>DOTNET_</c>
    /// spellings must be unset or exactly empty. A whitespace-only value is refused; an empty
    /// string passes so a container image can clear the default port of its base image;</item>
    /// <item>the effective <c>urls</c> value, whichever source set it (<c>appsettings.json</c>, the
    /// <c>Urls</c> or <c>ASPNETCORE_URLS</c> variable, <c>--urls</c> or <c>UseUrls</c>), split on
    /// <c>;</c> with blank parts dropped, must hold exactly one URL with scheme <c>http</c>, host
    /// exactly <c>127.0.0.1</c>, an explicit port from 0 to 65535 and no path beyond a single
    /// trailing <c>/</c>.</item>
    /// </list>
    /// Port 0 is accepted and asks the server for a dynamic loopback port.
    /// </remarks>
    /// <param name="configuration">The host builder's configuration.</param>
    /// <returns>The validated port.</returns>
    /// <exception cref="LoopbackGuardException">
    /// The configuration failed a check. The diagnostic never includes configuration values.
    /// </exception>
    public static int Validate(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var kestrel = configuration.GetSection("Kestrel");
        // Empty objects can appear as child keys with null values, which Exists() does not detect.
        if (kestrel.GetSection(KestrelEndpointsKey).Exists()
            || kestrel.GetChildren().Any(section => string.Equals(section.Key, KestrelEndpointsKey, StringComparison.OrdinalIgnoreCase)))
        {
            throw new LoopbackGuardException(
                "The configuration section 'Kestrel:Endpoints' is not allowed; the API listens only on its Urls address.");
        }

        foreach (var key in PortKeys)
        {
            if (!string.IsNullOrEmpty(configuration[key]))
            {
                throw new LoopbackGuardException(
                    $"The setting '{key}' must be empty; the API listens only on its Urls address.");
            }
        }

        var urls = (configuration[WebHostDefaults.ServerUrlsKey] ?? string.Empty)
            .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        if (urls.Length == 0)
        {
            throw new LoopbackGuardException(
                "No listen URL is configured; set Urls to http://127.0.0.1:<port>.");
        }

        if (urls.Length > 1)
        {
            throw new LoopbackGuardException(string.Create(
                CultureInfo.InvariantCulture,
                $"Exactly one listen URL is allowed; {urls.Length} are configured."));
        }

        var url = urls[0];
        if (!TryParseLoopbackUrl(url, out var port))
        {
            throw new LoopbackGuardException(
                "The listen URL was refused; the API listens only on http://127.0.0.1:<port>.");
        }

        return port;
    }

    /// <summary>
    /// Verifies that every address the server reports listening on is a plain-HTTP address on
    /// <c>127.0.0.1</c>, by the same rules <see cref="Validate"/> applies to the configured URL.
    /// </summary>
    /// <param name="addresses">The listening addresses, as in <see cref="IServerAddressesFeature.Addresses"/>.</param>
    /// <exception cref="LoopbackGuardException">
    /// The list is empty or contains a null or invalid address. The diagnostic reports counts only,
    /// never the addresses themselves.
    /// </exception>
    public static void VerifyListening(IEnumerable<string> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);

        var (refusedCount, addressCount) = CountAddresses(addresses);
        VerifyAddressCounts(refusedCount, addressCount);
    }

    /// <summary>
    /// Applies the same checks as <see cref="VerifyListening(IEnumerable{string})"/> to a started
    /// application's reported addresses, then verifies that the <see cref="FrameworkLogFloor"/>
    /// is registered. Call it after <c>StartAsync</c>, when the server reports the addresses it
    /// actually bound, including the port chosen for port 0.
    /// </summary>
    /// <remarks>
    /// A missing <see cref="IServerAddressesFeature"/> counts as no address. On failure the method
    /// writes one <see cref="LogLevel.Critical"/> entry in the category <c>EpiInfo.Api.Hosting</c>.
    /// The message includes only the refused and total counts, or is fixed for a missing address
    /// or log floor. The caller is responsible for stopping the host.
    /// </remarks>
    /// <param name="app">The started application.</param>
    /// <exception cref="LoopbackGuardException">
    /// The server reports no addresses or at least one refused address, or the framework log floor
    /// is not registered. The diagnostic never includes addresses.
    /// </exception>
    public static void VerifyListening(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var feature = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        var (refusedCount, addressCount) = CountAddresses(feature?.Addresses ?? []);

        try
        {
            VerifyAddressCounts(refusedCount, addressCount);
        }
        catch (LoopbackGuardException)
        {
            var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
            if (addressCount == 0)
            {
                logger.LogCritical("Refusing to run: the server reported no listening address.");
            }
            else
            {
                logger.LogCritical(
                    "Refusing to run: the server reported invalid listening addresses (refused: {RefusedCount}, total: {AddressCount}).",
                    refusedCount,
                    addressCount);
            }

            throw;
        }

        if (!FrameworkLogFloor.IsApplied(app.Services))
        {
            var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(LoggerCategory);
            logger.LogCritical("Refusing to run: the framework log floor is not registered.");
            throw new LoopbackGuardException(
                "The framework log floor is not registered; call FrameworkLogFloor.Apply(builder.Logging) before builder.Build(); the host was stopped.");
        }
    }

    private static (int RefusedCount, int AddressCount) CountAddresses(IEnumerable<string> addresses)
    {
        var refusedCount = 0;
        var addressCount = 0;
        foreach (var address in addresses)
        {
            addressCount++;
            if (address is null || !TryParseLoopbackUrl(address, out _))
            {
                refusedCount++;
            }
        }

        return (refusedCount, addressCount);
    }

    private static void VerifyAddressCounts(int refusedCount, int addressCount)
    {
        if (addressCount == 0)
        {
            throw new LoopbackGuardException("The server reported no listening address; the host was stopped.");
        }

        if (refusedCount > 0)
        {
            throw new LoopbackGuardException(string.Create(
                CultureInfo.InvariantCulture,
                $"The server reported invalid listening addresses (refused: {refusedCount}, total: {addressCount}); the host was stopped."));
        }
    }

    // A hand-written parser rather than System.Uri: Uri throws on the "*" and "+" wildcard hosts that
    // ASP.NET Core accepts, and it normalises or tolerates user-info, paths and other host spellings
    // (localhost, 127.1, [::1]) that must all be refused here. Only the exact text
    // http://127.0.0.1:<1-5 digits>[/] passes, with the scheme compared ignoring case.
    private static bool TryParseLoopbackUrl(string text, out int port)
    {
        port = 0;
        ReadOnlySpan<char> rest = text;

        if (!rest.StartsWith(HttpScheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        rest = rest[HttpScheme.Length..];
        if (!rest.StartsWith(LoopbackHost, StringComparison.Ordinal))
        {
            return false;
        }

        rest = rest[LoopbackHost.Length..];
        if (rest.IsEmpty || rest[0] != ':')
        {
            return false;
        }

        rest = rest[1..];
        var digits = 0;
        while (digits < rest.Length && char.IsAsciiDigit(rest[digits]))
        {
            digits++;
        }

        if (digits is 0 or > MaxPortDigits)
        {
            return false;
        }

        var tail = rest[digits..];
        if (!tail.IsEmpty && !tail.SequenceEqual("/"))
        {
            return false;
        }

        if (!int.TryParse(rest[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            || parsed > IPEndPoint.MaxPort)
        {
            return false;
        }

        port = parsed;
        return true;
    }
}

/// <summary>
/// Prevents every logging provider from writing entries below <see cref="LogLevel.Warning"/> in
/// <c>Microsoft.AspNetCore</c> and its subcategories. These entries can contain raw request paths,
/// query strings, and bad-request details. Disables scope capture for every logging provider.
/// </summary>
/// <remarks>
/// <para>
/// Environment variables, command-line values, settings files and reloads, provider-specific rules,
/// more specific and wildcard category rules, code filters, <c>SetMinimumLevel</c>, and logging
/// settings from diagnostics listeners cannot lower this floor. Stricter levels such as
/// <see cref="LogLevel.Error"/> and <see cref="LogLevel.None"/> still apply, and every other category
/// remains configurable.
/// </para>
/// <para>
/// Logging scopes are neither captured nor projected from the current activity, even when a
/// provider or formatter is configured to include them. Call <c>FrameworkLogFloor.Apply(builder.Logging)</c>
/// in <c>ApiApplication.Build</c> after the configure callback and before <c>LoopbackGuard.Validate</c>
/// and <c>builder.Build()</c>.
/// <see cref="LoopbackGuard.VerifyListening(WebApplication)"/> refuses a host without the registration.
/// </para>
/// </remarks>
public static class FrameworkLogFloor
{
    /// <summary>The root category whose log level is protected, including its subcategories.</summary>
    public const string Category = "Microsoft.AspNetCore";

    /// <summary>The lowest enabled level for the protected categories.</summary>
    public const LogLevel MinimumLevel = LogLevel.Warning;

    /// <summary>
    /// Registers the logging option guards that run after configuration. Log filters are guarded
    /// again on reload.
    /// </summary>
    /// <param name="logging">The application's logging builder.</param>
    /// <returns>The same logging builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="logging"/> is null.</exception>
    public static ILoggingBuilder Apply(ILoggingBuilder logging)
    {
        ArgumentNullException.ThrowIfNull(logging);

        logging.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IPostConfigureOptions<LoggerFilterOptions>, GuardLoggerFilters>());
        logging.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IPostConfigureOptions<LoggerFactoryOptions>, GuardActivityScopes>());
        return logging;
    }

    /// <summary>Reports whether the host registered the logging options guard.</summary>
    internal static bool IsApplied(IServiceProvider services) =>
        services.GetServices<IPostConfigureOptions<LoggerFilterOptions>>().Any(guard => guard is GuardLoggerFilters);

    private static bool Allows(string? category, LogLevel level) =>
        level >= MinimumLevel || category is null ||
        (!category.Equals(Category, StringComparison.OrdinalIgnoreCase) &&
         !category.StartsWith(Category + ".", StringComparison.OrdinalIgnoreCase));

    private sealed class GuardLoggerFilters : IPostConfigureOptions<LoggerFilterOptions>
    {
        public void PostConfigure(string? name, LoggerFilterOptions options)
        {
            // Hosting request scopes contain the raw path independently of the log level.
            options.CaptureScopes = false;

            // Only the winning rule's filter runs, so guard every rule without changing its priority.
            for (var index = 0; index < options.Rules.Count; index++)
            {
                var rule = options.Rules[index];
                options.Rules[index] = new LoggerFilterRule(rule.ProviderName, rule.CategoryName, rule.LogLevel,
                    (provider, category, level) => Allows(category, level) &&
                        (rule.Filter?.Invoke(provider, category, level) ?? true));
            }

            // The fallback guards unmatched categories without taking precedence over a configured Default.
            options.Rules.Insert(0, new LoggerFilterRule(null, null, options.MinLevel,
                static (_, category, level) => Allows(category, level)));
        }
    }

    private sealed class GuardActivityScopes : IPostConfigureOptions<LoggerFactoryOptions>
    {
        // Ambient activity is projected into provider scopes even when scope capture is disabled.
        public void PostConfigure(string? name, LoggerFactoryOptions options) =>
            options.ActivityTrackingOptions = ActivityTrackingOptions.None;
    }
}
