using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Xunit.Sdk;

namespace EpiInfo.Api.Tests.Infrastructure;

/// <summary>Replaces a provider failure at the direct-SQL boundary with a report-safe message.</summary>
public sealed class DirectSqlException : Exception
{
    internal DirectSqlException(string message) : base(message) { }
}

/// <summary>
/// The connection rule shared by every test that reaches SQL Server, and mirrored by
/// <c>web/e2e/support/env.js</c>: use and validate <c>ConnectionStrings__EpiInfo</c> when present, rejecting
/// empty or whitespace-only values. Only when it is absent, build a string in the <c>testdata/README.md</c>
/// form from <c>SQL_HOST</c> (default <see cref="DefaultSqlHost"/>) and <c>MSSQL_SA_PASSWORD</c>.
/// </summary>
/// <remarks>
/// No other file in this project builds a connection string. The direct-SQL boundary reports failures using a
/// fixed operation, a <see cref="HostLabel"/>, and the exception type and SQL error number, never provider text
/// or an inner exception. Assertions, cancellation, and already-sanitized failures pass through unchanged.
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
    /// disposes the returned connection. On failure the connection is disposed before the boundary reports the
    /// failure as <see cref="DirectSqlException"/> or propagates cancellation.
    /// </summary>
    public async Task<SqlConnection> OpenAsync(CancellationToken ct = default)
    {
        return await ExecuteGuardedAsync(DataSource, "open a connection", async () =>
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
        }, ct);
    }

    /// <summary>Runs direct SQL on a new connection and disposes it when the work finishes.</summary>
    /// <remarks>
    /// <paramref name="operation"/> is fixed text describing the step, never a value, identifier, ID, or marker.
    /// Deliberately thrown exceptions are reported by type only, unless they are assertions, cancellation, or
    /// already-sanitized failures, which pass through unchanged.
    /// </remarks>
    public Task<T> RunAsync<T>(string operation, Func<SqlConnection, Task<T>> work, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(work);
        return ExecuteGuardedAsync(DataSource, operation, async () =>
        {
            await using var connection = await OpenAsync(ct);
            return await work(connection);
        }, ct);
    }

    /// <inheritdoc cref="RunAsync{T}(string, Func{SqlConnection, Task{T}}, CancellationToken)"/>
    public Task RunAsync(string operation, Func<SqlConnection, Task> work, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(work);
        return ExecuteGuardedAsync(DataSource, operation, async () =>
        {
            await using var connection = await OpenAsync(ct);
            await work(connection);
        }, ct);
    }

    /// <summary>Runs direct SQL on a caller-owned connection without disposing it.</summary>
    /// <remarks>
    /// <paramref name="operation"/> is fixed text describing the step, never a value, identifier, ID, or marker.
    /// Deliberately thrown exceptions are reported by type only, unless they are assertions, cancellation, or
    /// already-sanitized failures, which pass through unchanged.
    /// </remarks>
    public static Task<T> GuardAsync<T>(SqlConnection connection, string operation, Func<Task<T>> work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(work);
        return ExecuteGuardedAsync(connection.DataSource, operation, work, ct);
    }

    /// <inheritdoc cref="GuardAsync{T}(SqlConnection, string, Func{Task{T}}, CancellationToken)"/>
    public static Task GuardAsync(SqlConnection connection, string operation, Func<Task> work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(work);
        return ExecuteGuardedAsync(connection.DataSource, operation, work, ct);
    }

    /// <inheritdoc cref="GuardAsync{T}(SqlConnection, string, Func{Task{T}}, CancellationToken)"/>
    public static T Guard<T>(SqlConnection connection, string operation, Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(work);
        var dataSource = connection.DataSource;
        try
        {
            return work();
        }
        catch (Exception e)
        {
            if (ReportSafeFailure(e, dataSource, operation, CancellationToken.None) is { } failure)
            {
                throw failure;
            }

            throw;
        }
    }

    private static async Task<T> ExecuteGuardedAsync<T>(string dataSource, string operation, Func<Task<T>> work, CancellationToken ct)
    {
        try
        {
            return await work();
        }
        catch (Exception e)
        {
            if (ReportSafeFailure(e, dataSource, operation, ct) is { } failure)
            {
                throw failure;
            }

            throw;
        }
    }

    private static async Task ExecuteGuardedAsync(string dataSource, string operation, Func<Task> work, CancellationToken ct)
    {
        try
        {
            await work();
        }
        catch (Exception e)
        {
            if (ReportSafeFailure(e, dataSource, operation, ct) is { } failure)
            {
                throw failure;
            }

            throw;
        }
    }

    private static Exception? ReportSafeFailure(Exception e, string dataSource, string operation, CancellationToken ct)
    {
        if (e is XunitException or OperationCanceledException or DirectSqlException)
        {
            return null;
        }

        return ct.IsCancellationRequested
            ? new OperationCanceledException($"Direct SQL canceled while attempting to {operation}", ct)
            : new DirectSqlException($"Direct SQL could not {operation} (SQL_HOST={HostLabel(dataSource)}; {DescribeFailure(e)})");
    }

    // SqlClient messages can quote object names or values; report only the type and the SQL Server error number.
    internal static string DescribeFailure(Exception e) =>
        e is SqlException sql ? $"{nameof(SqlException)} {sql.Number}" : e.GetType().Name;

    internal static TestDatabase ClosedPort(string marker) => new(ClosedPortConnectionString(marker), ClosedPortDataSource);

    /// <summary>
    /// Uses a fresh, unique login name supplied by the caller so SQL Server rejects it with 18456 without trying
    /// the configured principal's credentials, regardless of the original authentication mode.
    /// </summary>
    internal TestDatabase WithUnknownLogin(string marker)
    {
        ArgumentException.ThrowIfNullOrEmpty(marker);
        var builder = new SqlConnectionStringBuilder(ConnectionString);
        builder.IntegratedSecurity = false;
        builder.Authentication = SqlAuthenticationMethod.SqlPassword;
        builder.UserID = marker;
        builder.Password = marker;
        builder.Pooling = false;
        return new TestDatabase(builder.ConnectionString, builder.DataSource);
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

    /// <summary>
    /// Returns the TCP endpoint of the configured data source for the proxy used by
    /// <c>CommandTimeoutTests</c>, <c>HealthTests</c> and <c>TransactionalSaveTests</c>.
    /// </summary>
    /// <remarks>
    /// An explicit <c>host,port</c> is recommended and is required behind port mapping or NAT. Without a port,
    /// the default instance uses 1433; for a named instance, the configured login queries its own connection's
    /// local TCP port over forced TCP, with no additional server permissions. The socket host for <c>.</c>
    /// and <c>(local)</c> is <c>localhost</c>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// LocalDB, non-TCP data sources, or an unresolvable named instance fail with
    /// "The test proxy could not resolve a SQL Server TCP endpoint (SQL_HOST=&lt;host label&gt;)."
    /// </exception>
    internal (string Host, int Port) ProxyTarget()
    {
        if (!SqlEndpointPattern.IsMatch(DataSource))
        {
            throw MissingProxyEndpoint();
        }

        var address = DataSource.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) ? DataSource[4..] : DataSource;
        var separator = address.LastIndexOf(',');
        var host = separator < 0 ? address : address[..separator];
        var instance = host.IndexOf('\\');
        if (instance >= 0)
        {
            host = host[..instance];
        }

        if (host.Equals("(localdb)", StringComparison.OrdinalIgnoreCase))
        {
            throw MissingProxyEndpoint();
        }

        var port = separator >= 0
            ? int.Parse(address.AsSpan(separator + 1), CultureInfo.InvariantCulture)
            : instance >= 0 ? ResolveNamedInstancePort(address) : 1433;
        return (host is "." or "(local)" ? "localhost" : host.Trim('[', ']'), port);
    }

    private int ResolveNamedInstancePort(string address)
    {
        try
        {
            var builder = new SqlConnectionStringBuilder(ConnectionString) { DataSource = $"tcp:{address}" };
            using var connection = new SqlConnection(builder.ConnectionString);
            connection.Open();

            using var command = connection.CreateCommand();
            command.CommandText = "SELECT CONVERT(int, CONNECTIONPROPERTY('local_tcp_port'))";
            if (command.ExecuteScalar() is int port && port is > 0 and <= IPEndPoint.MaxPort)
            {
                return port;
            }
        }
        catch (Exception)
        {
            // Do not attach provider diagnostics: the test runner could print connection settings.
            throw MissingProxyEndpoint();
        }

        throw MissingProxyEndpoint();
    }

    private InvalidOperationException MissingProxyEndpoint() =>
        new($"The test proxy could not resolve a SQL Server TCP endpoint (SQL_HOST={HostLabel(DataSource)}).");

    /// <summary>
    /// Routes the configured test login through an ephemeral loopback proxy. The supplied connect timeout
    /// remains a pre-normalization value, and connection retries and explicit pool blocking are disabled.
    /// </summary>
    internal string ProxiedConnectionString(int proxyPort, int connectTimeoutSeconds, bool pooling = false)
    {
        var builder = new SqlConnectionStringBuilder(ConnectionString)
        {
            DataSource = $"tcp:127.0.0.1,{proxyPort.ToString(CultureInfo.InvariantCulture)}",
            ConnectTimeout = connectTimeoutSeconds,
            ConnectRetryCount = 0,
            Pooling = pooling,
            MinPoolSize = 0,
            MaxPoolSize = 1,
        };
        builder.Remove("Pool Blocking Period");
        if (!builder.TrustServerCertificate && builder.HostNameInCertificate.Length == 0)
        {
            builder.HostNameInCertificate = ProxyTarget().Host;
        }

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

/// <summary>
/// Transparently forwards one connection at a time. While frozen it drops bytes in both directions
/// without closing either socket, so SqlClient must time out instead of discovering a disconnected peer.
/// A one-shot hold instead keeps the next bytes read from the client until the test releases them.
/// A one-shot fault cuts a client write or discards its server reply, then disconnects both peers.
/// </summary>
internal sealed class SqlProxy : IAsyncDisposable
{
    private const int HoldUnarmed = 0;
    private const int HoldArmed = 1;
    private const int HoldConsumed = 2;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _clientWriteHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _releaseClientWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> _clientFaultApplied = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _forwarding;
    private volatile bool _frozen;
    private int _holdState = HoldUnarmed;
    private int _clientFault = (int)ClientFault.Unarmed;
    private int _acceptedConnectionCount;

    internal SqlProxy(TestDatabase database)
    {
        var (host, port) = database.ProxyTarget();
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _forwarding = ForwardConnectionsAsync(host, port, _shutdown.Token);
    }

    internal int Port { get; }

    internal void Freeze() => _frozen = true;

    internal void Resume() => _frozen = false;

    /// <summary>Arms a one-shot hold on the next client-to-server read.</summary>
    internal void HoldNextClientWrite()
    {
        if (Interlocked.CompareExchange(ref _holdState, HoldArmed, HoldUnarmed) != HoldUnarmed)
        {
            throw new InvalidOperationException("The proxy's client write hold was already armed.");
        }
    }

    /// <summary>Completes once bytes are held and have not yet been forwarded.</summary>
    internal Task ClientWriteHeld => _clientWriteHeld.Task;

    /// <summary>Allows the held bytes to be forwarded and normal relaying to resume.</summary>
    internal void ReleaseClientWrite() => _releaseClientWrite.TrySetResult();

    /// <summary>The number of client connections the listener has accepted, including the faulted one.</summary>
    internal int AcceptedConnectionCount => Volatile.Read(ref _acceptedConnectionCount);

    /// <summary>
    /// Forwards the next client write, then discards the first bytes SQL Server sends and closes both sockets.
    /// Arm only when the preceding command has finished, so the next reply belongs to the intended write.
    /// </summary>
    internal void LoseReplyToNextClientWrite() => ArmClientFault(ClientFault.LoseReply);

    /// <summary>Closes both sockets without forwarding any bytes of the next client write.</summary>
    internal void CutNextClientWrite() => ArmClientFault(ClientFault.CutWrite);

    /// <summary>Reports the accepted connection count when the write or reply is cut, before disconnecting.</summary>
    internal Task<int> ClientFaultApplied => _clientFaultApplied.Task;

    private void ArmClientFault(ClientFault fault)
    {
        if (Interlocked.CompareExchange(ref _clientFault, (int)fault, (int)ClientFault.Unarmed) != (int)ClientFault.Unarmed)
        {
            throw new InvalidOperationException("The proxy's client write fault was already armed.");
        }
    }

    /// <summary>
    /// Cancels the forwarding loop, including a pending accept or an active relay, and waits for it to finish, then
    /// stops the listener and disposes the shutdown cancellation source, even when that wait fails.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _shutdown.CancelAsync();
            await _forwarding;
        }
        finally
        {
            _listener.Stop();
            _shutdown.Dispose();
        }
    }

    private async Task ForwardConnectionsAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync(ct);
                Interlocked.Increment(ref _acceptedConnectionCount);
                using var server = new TcpClient();
                await server.ConnectAsync(host, port, ct);
                using var relay = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var reply = new ReplyGate();
                var clientToServer = ForwardAsync(client.GetStream(), server.GetStream(), relay.Token, reply, fromClient: true);
                var serverToClient = ForwardAsync(server.GetStream(), client.GetStream(), relay.Token, reply, fromClient: false);
                await Task.WhenAny(clientToServer, serverToClient);
                await relay.CancelAsync();
                await Task.WhenAll(clientToServer, serverToClient);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Proxy shutdown cancels the accept loop or an in-flight connection.
        }
    }

    private async Task ForwardAsync(
        NetworkStream source, NetworkStream destination, CancellationToken ct, ReplyGate reply, bool fromClient)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            int count;
            while ((count = await source.ReadAsync(buffer, ct)) != 0)
            {
                if (!_frozen)
                {
                    if (fromClient && Interlocked.CompareExchange(ref _holdState, HoldConsumed, HoldArmed) == HoldArmed)
                    {
                        _clientWriteHeld.SetResult();
                        await _releaseClientWrite.Task.WaitAsync(ct);
                    }

                    if (ShouldDisconnect(fromClient, reply))
                    {
                        _clientFaultApplied.SetResult(AcceptedConnectionCount);
                        return;
                    }

                    await destination.WriteAsync(buffer.AsMemory(0, count), ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The other direction closed, or the proxy is shutting down.
        }
        catch (IOException)
        {
            // SqlClient may reset its socket on timeout instead of sending an orderly EOF.
        }
    }

    private bool ShouldDisconnect(bool fromClient, ReplyGate reply)
    {
        if (!fromClient)
        {
            return reply.DropServerReply;
        }

        // Only one client pump consumes a fault at a time. In reply-loss mode mark this relay
        // before writing, so even a server reply that arrives before WriteAsync resumes is discarded.
        var fault = (ClientFault)Volatile.Read(ref _clientFault);
        if (fault is ClientFault.LoseReply or ClientFault.CutWrite)
        {
            reply.DropServerReply = fault == ClientFault.LoseReply;
            Volatile.Write(ref _clientFault, (int)ClientFault.Consumed);
        }

        return fault == ClientFault.CutWrite;
    }

    private enum ClientFault { Unarmed, LoseReply, CutWrite, Consumed }

    private sealed class ReplyGate
    {
        internal volatile bool DropServerReply;
    }
}
