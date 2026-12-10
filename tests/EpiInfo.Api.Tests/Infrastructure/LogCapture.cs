using System.Collections.ObjectModel;
using Microsoft.Extensions.Logging;

namespace EpiInfo.Api.Tests.Infrastructure;

/// <summary>One log entry the application under test emitted, as its logger received it.</summary>
/// <param name="Category">The logger category, such as the full name of the emitting type.</param>
/// <param name="Level">The entry's level.</param>
/// <param name="EventId">The entry's event id.</param>
/// <param name="Message">The message the entry's formatter produced.</param>
/// <param name="State">
/// Every structured state value by name, as <see cref="object.ToString"/> renders it, including the
/// <c>{OriginalFormat}</c> template; empty when the state carries no name-value pairs.
/// </param>
/// <param name="ExceptionType">The full type name of the exception handed to the logger, or null.</param>
/// <param name="ExceptionText">
/// The <see cref="Exception.ToString"/> of that exception, which holds its message and stack trace, or null.
/// </param>
public sealed record CapturedLog(
    string Category,
    LogLevel Level,
    EventId EventId,
    string Message,
    IReadOnlyDictionary<string, string?> State,
    string? ExceptionType,
    string? ExceptionText);

/// <summary>
/// A logging provider that records every entry the application under test writes, so tests can assert on
/// audit entries and diagnostics and prove that no entry leaks a sentinel value.
/// </summary>
/// <remarks>
/// <para>
/// Register one instance with <c>builder.Logging.AddProvider(capture)</c> in the <c>ApiApplication.Build</c>
/// configure callback. The logger factory applies the application's configured filter rules to this provider as
/// to every other, so the capture holds exactly what the application emits under its configuration. For that
/// reason the provider has no alias and its loggers never filter, raise or lower a level themselves.
/// </para>
/// <para>
/// Requests run on server threads while test code reads, so every access to the store is synchronised.
/// </para>
/// </remarks>
public sealed class LogCapture : ILoggerProvider
{
    private readonly Lock gate = new();
    private readonly List<CapturedLog> entries = [];

    /// <summary>A snapshot of every captured entry, in the order the entries were written.</summary>
    public IReadOnlyList<CapturedLog> Entries
    {
        get
        {
            lock (gate)
            {
                return Array.AsReadOnly(entries.ToArray());
            }
        }
    }

    /// <summary>A snapshot of the write audit entries, category <see cref="ApiApplication.AuditCategory"/>.</summary>
    public IReadOnlyList<CapturedLog> AuditEntries => InCategory(ApiApplication.AuditCategory);

    /// <summary>A snapshot of the check-code diagnostic entries, category <see cref="ApiApplication.CheckCodeCategory"/>.</summary>
    public IReadOnlyList<CapturedLog> CheckCodeEntries => InCategory(ApiApplication.CheckCodeCategory);

    /// <summary>Returns a snapshot of the entries whose category equals <paramref name="category"/> ordinally.</summary>
    /// <param name="category">The exact category name.</param>
    /// <returns>The matching entries, in the order they were written.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="category"/> is null.</exception>
    public IReadOnlyList<CapturedLog> InCategory(string category)
    {
        ArgumentNullException.ThrowIfNull(category);
        lock (gate)
        {
            return Array.AsReadOnly(entries
                .Where(entry => string.Equals(entry.Category, category, StringComparison.Ordinal))
                .ToArray());
        }
    }

    /// <summary>
    /// Joins every entry's category, message, structured state keys and non-null values, and exception text with
    /// newlines so leak checks cover property names as well as values.
    /// </summary>
    /// <returns>The text of every captured entry; empty when nothing was captured.</returns>
    public string AllText()
    {
        var parts = new List<string>();
        foreach (var entry in Entries)
        {
            parts.Add(entry.Category);
            parts.Add(entry.Message);
            parts.AddRange(entry.State.Keys);
            parts.AddRange(entry.State.Values.OfType<string>());
            if (entry.ExceptionText is not null)
            {
                parts.Add(entry.ExceptionText);
            }
        }

        return string.Join('\n', parts);
    }

    /// <summary>Removes every captured entry.</summary>
    public void Clear()
    {
        lock (gate)
        {
            entries.Clear();
        }
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName)
    {
        ArgumentNullException.ThrowIfNull(categoryName);
        return new CaptureLogger(this, categoryName);
    }

    /// <summary>Releases nothing, so the entries stay readable after the host stops and disposes its providers.</summary>
    public void Dispose()
    {
        // The store is plain memory owned by the test; disposing the host must not discard what it captured.
    }

    private void Add(CapturedLog entry)
    {
        lock (gate)
        {
            entries.Add(entry);
        }
    }

    private sealed class CaptureLogger(LogCapture owner, string category) : ILogger
    {
        // Scopes are never captured (the application disables scope capture), so every scope is the same no-op.
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NoScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            if (!IsEnabled(logLevel))
            {
                return;
            }

            owner.Add(new CapturedLog(
                category,
                logLevel,
                eventId,
                formatter(state, exception),
                ReadState(state),
                exception?.GetType().FullName,
                exception?.ToString()));
        }

        private static ReadOnlyDictionary<string, string?> ReadState<TState>(TState state)
        {
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                // A template may name one placeholder twice; the last value wins rather than failing the write.
                foreach (var pair in pairs)
                {
                    values[pair.Key] = pair.Value?.ToString();
                }
            }

            return new ReadOnlyDictionary<string, string?>(values);
        }
    }

    private sealed class NoScope : IDisposable
    {
        public static readonly NoScope Instance = new();

        private NoScope()
        {
        }

        public void Dispose()
        {
            // Nothing was opened, so ending the scope has nothing to undo.
        }
    }
}
