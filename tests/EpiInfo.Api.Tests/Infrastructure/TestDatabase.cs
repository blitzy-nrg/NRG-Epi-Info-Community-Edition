using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace EpiInfo.Api.Tests.Infrastructure;

/// <summary>
/// The connection rule shared by every test that reaches SQL Server, and mirrored by
/// <c>web/e2e/support/env.js</c>: use and validate <c>ConnectionStrings__EpiInfo</c> when present, rejecting
/// empty or whitespace-only values. Only when it is absent, build a string in the <c>testdata/README.md</c>
/// form from <c>SQL_HOST</c> (default <see cref="DefaultSqlHost"/>) and <c>MSSQL_SA_PASSWORD</c>.
/// </summary>
/// <remarks>
/// No other file in this project builds a connection string. Messages use <see cref="HostLabel"/> instead of
/// quoting raw host settings, secrets or connection strings.
/// </remarks>
public sealed class TestDatabase
{
    /// <summary>The data source used when <c>SQL_HOST</c> is unset or blank.</summary>
    public const string DefaultSqlHost = "localhost,1433";

    private const string ConnectionStringVariable = "ConnectionStrings__EpiInfo";
    private const string SqlHostVariable = "SQL_HOST";
    private const string SaSecretVariable = "MSSQL_SA_PASSWORD";
    private const string DatabaseName = "EpiRehearsal";
    private const string SaLogin = "sa";

    // Nothing listens on port 1, so a connection is refused at once; the short timeout bounds any retry.
    private const string ClosedPortDataSource = "127.0.0.1,1";
    private const int ClosedPortConnectTimeoutSeconds = 3;

    private TestDatabase(string connectionString, string dataSource)
    {
        ConnectionString = connectionString;
        DataSource = dataSource;
    }

    /// <summary>
    /// The raw <c>SQL_HOST</c> environment variable when it is not blank, otherwise <see cref="DefaultSqlHost"/>.
    /// Use <see cref="HostLabel"/> to display it in diagnostics.
    /// </summary>
    public static string SqlHost
    {
        get
        {
            var host = Environment.GetEnvironmentVariable(SqlHostVariable);
            return string.IsNullOrWhiteSpace(host) ? DefaultSqlHost : host;
        }
    }

    /// <summary>The effective connection string. It holds the secret, so it is never placed in a message.</summary>
    public string ConnectionString { get; }

    /// <summary>
    /// The raw data source of <see cref="ConnectionString"/>. Use <see cref="HostLabel"/> to display it in diagnostics.
    /// </summary>
    public string DataSource { get; }

    // Mirrors web/e2e/support/env.js and web/e2e/support/sql-probe.cs; update all three together.
    private static readonly Regex SqlEndpointPattern = new(
        @"^(?:[Tt][Cc][Pp]:)?(?:(?![A-Za-z0-9_.-]{254})[A-Za-z0-9_](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?" +
        @"(?:\.[A-Za-z0-9_](?:[A-Za-z0-9_-]{0,61}[A-Za-z0-9_])?)*|\.|\(local\)|\(localdb\)|\[[0-9A-Fa-f:.]{2,45}\])" +
        @"(?:\\[A-Za-z0-9_$#-]{1,128})?(?:,(?:[1-9][0-9]{0,3}|[1-5][0-9]{4}|6[0-4][0-9]{3}|65[0-4][0-9]{2}|655[0-2][0-9]|6553[0-5]))?\z",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Returns a supported ASCII SQL Server endpoint verbatim for diagnostics, or a fixed redacted label otherwise.
    /// </summary>
    /// <remarks>
    /// Accepts a DNS name, IPv4 literal, bracketed IPv6 literal, <c>.</c>, <c>(local)</c>, or <c>(localdb)</c>.
    /// A case-insensitive <c>tcp:</c> prefix, a backslash and instance name, and a comma and port (1–65535,
    /// without leading zeroes) are optional.
    /// </remarks>
    /// <param name="value">The host setting or effective data source to label.</param>
    public static string HostLabel(string? value)
    {
        const string RedactedHostLabel = "(redacted: not a SQL host value)";
        return value is not null && SqlEndpointPattern.IsMatch(value) ? value : RedactedHostLabel;
    }

    /// <summary>
    /// Applies the connection rule to the current environment: a present <c>ConnectionStrings__EpiInfo</c> is used
    /// and validated without falling back, and only an absent one selects the fallback. Each call reads the
    /// environment again, so a configuration failure is never cached; callers keep the instance they need.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The explicit setting is empty, whitespace-only, or otherwise not a usable SQL Server connection string;
    /// or the explicit setting is absent and <c>MSSQL_SA_PASSWORD</c> is unset or empty.
    /// </exception>
    public static TestDatabase Resolve()
    {
        var host = SqlHost;

        var explicitString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        if (explicitString is not null)
        {
            return FromExplicitString(explicitString, host);
        }

        var saSecret = Environment.GetEnvironmentVariable(SaSecretVariable);
        if (string.IsNullOrEmpty(saSecret))
        {
            // IntegrationFixture rethrows this exception unchanged, so this text is what every Integration test
            // reports on an unconfigured machine.
            throw new InvalidOperationException(
                $"Integration database not configured: set ConnectionStrings__EpiInfo or MSSQL_SA_PASSWORD (SQL_HOST={HostLabel(host)})");
        }

        // Member assignments let the builder quote a secret holding ';', '\'' or '"', exactly as the README's
        // cs_quote helper does for the documented shell commands.
        var builder = new SqlConnectionStringBuilder();
        builder.DataSource = host;
        builder.InitialCatalog = DatabaseName;
        builder.UserID = SaLogin;
        builder.Password = saSecret;
        builder.TrustServerCertificate = true;

        return new TestDatabase(builder.ConnectionString, builder.DataSource);
    }

    /// <summary>
    /// Opens a new connection over <see cref="ConnectionString"/> for direct-SQL assertions. The caller owns and
    /// disposes the returned connection; a connection that fails to open is disposed before the exception propagates.
    /// </summary>
    public async Task<SqlConnection> OpenAsync(CancellationToken ct = default)
    {
        var connection = new SqlConnection(ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Builds a connection string to the closed loopback port <c>127.0.0.1,1</c> whose secret is
    /// <paramref name="marker"/>, so a test can prove that an unreachable server gives 503 and that the marker never
    /// reaches a response or a log entry. Pooling is off, so every attempt really connects.
    /// </summary>
    /// <param name="marker">A unique, non-empty value the caller searches for in responses and logs.</param>
    public static string ClosedPortConnectionString(string marker)
    {
        // An empty marker cannot serve as a credential sentinel: every response and log entry contains it,
        // so every leak assertion would fail whether or not a credential leaked.
        ArgumentException.ThrowIfNullOrEmpty(marker);

        var builder = new SqlConnectionStringBuilder();
        builder.DataSource = ClosedPortDataSource;
        builder.InitialCatalog = DatabaseName;
        builder.UserID = SaLogin;
        builder.Password = marker;
        builder.ConnectTimeout = ClosedPortConnectTimeoutSeconds;
        builder.ConnectRetryCount = 0;
        builder.TrustServerCertificate = true;
        builder.Pooling = false;

        return builder.ConnectionString;
    }

    private static TestDatabase FromExplicitString(string connectionString, string host)
    {
        string dataSource;
        try
        {
            dataSource = new SqlConnectionStringBuilder(connectionString).DataSource;
        }
        catch (Exception e) when (e is ArgumentException or FormatException)
        {
            // The parser's message can quote part of the string, so neither it nor the exception is passed on.
            throw InvalidExplicitString(host);
        }

        // The builder drops keywords with empty values, so a string such as "Server=" parses without a data
        // source; with no server to name, it is rejected like a string that does not parse.
        if (string.IsNullOrWhiteSpace(dataSource))
        {
            throw InvalidExplicitString(host);
        }

        return new TestDatabase(connectionString, dataSource);
    }

    private static InvalidOperationException InvalidExplicitString(string host) =>
        new($"ConnectionStrings__EpiInfo is not a valid connection string (SQL_HOST={HostLabel(host)})");
}
