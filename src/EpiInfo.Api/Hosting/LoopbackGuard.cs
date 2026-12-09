using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace EpiInfo.Api.Hosting;

/// <summary>
/// Thrown when the listen configuration, or the set of addresses the server actually bound, is not
/// exactly one plain-HTTP endpoint on <c>127.0.0.1</c>.
/// </summary>
/// <remarks>
/// Every message is a fixed sentence chosen by <see cref="LoopbackGuard"/>. It names at most the
/// offending URL, listening address or configuration key, never any other configuration value, so
/// it can be written to standard error or a log without carrying a connection string.
/// </remarks>
public sealed class LoopbackGuardException : InvalidOperationException
{
    /// <summary>Creates the exception with a fixed, value-free message.</summary>
    /// <param name="message">The sentence that names the refused URL, address or key.</param>
    public LoopbackGuardException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Enforces the loopback-only binding of the API: it listens on exactly one
/// <c>http://127.0.0.1:&lt;port&gt;</c> endpoint and nowhere else.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Validate"/> runs before the host is built, so a refused configuration binds nothing;
/// the caller then makes the returned port authoritative with an explicit
/// <c>Listen(IPAddress.Loopback, port)</c>. <see cref="VerifyListening(WebApplication)"/> runs after
/// start-up and only verifies what the server reports; stopping the host is the caller's job.
/// </para>
/// <para>Stateless and thread-safe.</para>
/// </remarks>
public static class LoopbackGuard
{
    private const string LoopbackHost = "127.0.0.1";
    private const string HttpScheme = "http://";
    private const int MaxPortDigits = 5;
    private const string KestrelEndpointsSection = "Kestrel:Endpoints";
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
    /// Refuses every listen configuration except exactly one <c>http://127.0.0.1:&lt;port&gt;</c>
    /// URL and returns that port.
    /// </summary>
    /// <remarks>
    /// The checks run in this order and the first failure throws:
    /// <list type="number">
    /// <item>the <c>Kestrel:Endpoints</c> section must be absent, because Kestrel binds the endpoints
    /// it declares in addition to the ones defined in code;</item>
    /// <item><c>http_ports</c>, <c>https_ports</c> and their <c>ASPNETCORE_</c> and <c>DOTNET_</c>
    /// spellings must be empty or unset (an empty value passes, which is how a container image
    /// clears the default port of its base image);</item>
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
    /// <exception cref="LoopbackGuardException">The configuration names any other listener.</exception>
    public static int Validate(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        if (configuration.GetSection(KestrelEndpointsSection).Exists())
        {
            throw new LoopbackGuardException(
                "The configuration section 'Kestrel:Endpoints' is not allowed; the API listens only on its Urls address.");
        }

        foreach (var key in PortKeys)
        {
            if (!string.IsNullOrWhiteSpace(configuration[key]))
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
                $"The listen URL '{url}' was refused; the API listens only on http://127.0.0.1:<port>.");
        }

        return port;
    }

    /// <summary>
    /// Verifies that every address the server reports listening on is a plain-HTTP address on
    /// <c>127.0.0.1</c>, by the same rules <see cref="Validate"/> applies to the configured URL.
    /// </summary>
    /// <param name="addresses">The listening addresses, as in <see cref="IServerAddressesFeature.Addresses"/>.</param>
    /// <exception cref="LoopbackGuardException">
    /// The list is empty, so nothing proves a loopback-only binding, or an address is not a
    /// <c>127.0.0.1</c> HTTP address.
    /// </exception>
    public static void VerifyListening(IEnumerable<string> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);

        var listening = addresses.ToList();
        if (listening.Count == 0)
        {
            throw new LoopbackGuardException(
                "The server reported no listening address; the host was stopped.");
        }

        foreach (var address in listening)
        {
            if (address is null || !TryParseLoopbackUrl(address, out _))
            {
                throw new LoopbackGuardException(
                    $"The server is listening on '{address}', which is not 127.0.0.1; the host was stopped.");
            }
        }
    }

    /// <summary>
    /// Verifies the addresses a started application's server reports, through
    /// <see cref="VerifyListening(IEnumerable{string})"/>. Call it after <c>StartAsync</c>, when the
    /// server reports the addresses it actually bound, including the port chosen for port 0.
    /// </summary>
    /// <remarks>
    /// A missing <see cref="IServerAddressesFeature"/> counts as no address. On failure the method
    /// writes one <see cref="LogLevel.Critical"/> entry in the category <c>EpiInfo.Api.Hosting</c>
    /// that holds the addresses only, and rethrows; it does not stop the host.
    /// </remarks>
    /// <param name="app">The started application.</param>
    /// <exception cref="LoopbackGuardException">The server listens anywhere but <c>127.0.0.1</c>.</exception>
    public static void VerifyListening(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var feature = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        string[] addresses = feature is null ? [] : [.. feature.Addresses];

        try
        {
            VerifyListening(addresses);
        }
        catch (LoopbackGuardException)
        {
            // A string, not the array: an array argument would be spread over the params parameter
            // and the JSON console formatter renders array state as its type name.
            var rendered = addresses.Length == 0 ? "(none)" : string.Join(", ", addresses);
            app.Services.GetRequiredService<ILoggerFactory>()
                .CreateLogger(LoggerCategory)
                .LogCritical("Refusing to run: listening addresses {Addresses} are not all 127.0.0.1.", rendered);
            throw;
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
