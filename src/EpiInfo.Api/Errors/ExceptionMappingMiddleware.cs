using System.Collections;
using System.Globalization;
using System.Text;
using EpiInfo.Api.Endpoints;
using EpiInfo.Api.Hosting;
using EpiInfo.Data.Sql;
using EpiInfo.Domain.Exceptions;

namespace EpiInfo.Api.Errors;

/// <summary>
/// The first middleware of the pipeline: it turns every exception, and every body-less error status that
/// routing produces, into the API's one problem body, built by <see cref="ApiProblem.Create"/> and written by
/// <see cref="ApiProblem.WriteAsync"/>.
/// </summary>
/// <remarks>
/// <para>Exceptions, matched in this order:</para>
/// <list type="table">
/// <listheader><term>Exception</term><description>Response and log entry</description></listheader>
/// <item>
/// <term><see cref="OperationCanceledException"/> or <see cref="IOException"/> of a request the client aborted</term>
/// <description>No response, because no one is listening; <c>Debug</c>.</description>
/// </item>
/// <item>
/// <term><see cref="ApiProblemException"/></term>
/// <description>Its own status, code and <c>errors</c>; <c>Debug</c>, without its <c>errors</c>.</description>
/// </item>
/// <item>
/// <term><see cref="FormNotFoundException"/></term>
/// <description>404 <c>form_not_found</c>; <c>Debug</c>.</description>
/// </item>
/// <item>
/// <term><see cref="RecordDeletedException"/></term>
/// <description>409 <c>record_deleted</c>; <c>Debug</c>.</description>
/// </item>
/// <item>
/// <term><see cref="DataStoreUnavailableException"/></term>
/// <description>
/// 503 <c>database_unavailable</c> with no <c>Retry-After</c>. When the commit was not confirmed
/// (<see cref="DataStoreUnavailableException.OutcomeUnknown"/>), the reload detail and the header
/// <c>Save-Outcome: unknown</c>; every other 503 carries neither. <c>Warning</c>.
/// </description>
/// </item>
/// <item>
/// <term><see cref="BadHttpRequestException"/> with status 413</term>
/// <description>413 <c>payload_too_large</c>; <c>Debug</c>.</description>
/// </item>
/// <item>
/// <term>Any other exception, a cancellation the client did not cause included</term>
/// <description>500 <c>internal_error</c>; <c>Error</c>.</description>
/// </item>
/// </list>
/// <para>
/// Body-less statuses, when the response has not started, its <c>Content-Length</c> is unset or zero,
/// it has no <c>Content-Type</c>, and routing did not select the <c>GET /health</c> endpoint:
/// </para>
/// <list type="table">
/// <listheader><term>Status</term><description>Response</description></listheader>
/// <item>
/// <term>404 on a path classified as <c>api</c> or <c>openapi</c> by the shared reserved-path rule</term>
/// <description>404 <c>not_found</c>; any other 404, such as a client route, is left untouched.</description>
/// </item>
/// <item>
/// <term>405</term>
/// <description>405 <c>method_not_allowed</c>, keeping routing's <c>Allow</c> header.</description>
/// </item>
/// <item>
/// <term>415</term>
/// <description>
/// 415 <c>unsupported_media_type</c>, the same bytes the request-body reader's rejection produces.
/// </description>
/// </item>
/// </list>
/// <para>
/// Failure-path logging is best-effort and never changes the response. The middleware contains secondary
/// failures: it writes a fixed 500 problem before the response starts, or aborts the connection if it has
/// started or the problem cannot be written. The Development exception page never renders. Log entries never
/// carry an exception message, SQL text, connection-string content, a request value or the raw path (which holds
/// record ids). They can include exception type names, stack frames, SQL Server's error number and class, the
/// request method and the matched route template. The answered-problem entry holds only the method, route
/// template, status and code. In problem bodies, <c>detail</c> is always fixed text; no body carries an exception
/// message, SQL text, connection-string content or a submitted field value. The only request text a body echoes
/// is an unresolved name in an <c>unknown_field</c> <c>errors</c> key, which the contract requires to match the
/// name exactly as supplied. Provider messages can quote statement text, object names and values, which is why
/// legacy, copying them into its own exception, leaked.
/// </para>
/// <para>
/// The health handler and the Host guard produce the plain JSON health responses themselves. A wrong method on
/// <c>/health</c> does not select the health endpoint and is handled by the status branch like any other 405.
/// </para>
/// </remarks>
/// <param name="next">The rest of the pipeline.</param>
/// <param name="logger">The logger of this middleware's category.</param>
public sealed partial class ExceptionMappingMiddleware(RequestDelegate next, ILogger<ExceptionMappingMiddleware> logger)
{
    private const string StackSeparator = " ---> ";

    private const string TypeSeparator = " > ";

    private enum FailureKind
    {
        /// <summary>An expected 4xx answer.</summary>
        Expected,

        /// <summary>The database could not serve the call (503).</summary>
        Unavailable,

        /// <summary>A defect or an unforeseen failure (500).</summary>
        Unexpected,
    }

    /// <summary>
    /// Runs the rest of the pipeline and maps what it leaves behind: an exception, or a body-less 404, 405 or
    /// 415 that routing produced.
    /// </summary>
    /// <param name="context">The current request.</param>
    /// <returns>A task that completes when the response has been answered or abandoned.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        try
        {
            try
            {
                await next(context);
            }
            catch (Exception failure)
            {
                await HandleExceptionAsync(context, failure);
                return;
            }

            await MapEmptyStatusAsync(context);
        }
        catch (Exception)
        {
            await HandleSecondaryFailureAsync(context);
        }
    }

    private async Task HandleSecondaryFailureAsync(HttpContext context)
    {
        try
        {
            if (context.Response.HasStarted)
            {
                AbortSafely(context);
                return;
            }

            await WriteProblemAsync(
                context,
                ApiProblem.Create(StatusCodes.Status500InternalServerError, ProblemCodes.InternalError),
                outcomeUnknown: false,
                clearFirst: true);
        }
        catch (Exception)
        {
            // The fallback itself could not be prepared. Never forward the failure to the host.
            AbortSafely(context);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception ex)
    {
        string method = MethodLabelOf(context.Request.Method);
        string? route = RouteTemplateOf(context);

        if (IsClientGone(context, ex))
        {
            TryLog(() => LogClientAborted(logger, method, route, TypeNameOf(ex)));
            return;
        }

        (ApiProblem problem, FailureKind kind, bool outcomeUnknown) = Map(ex);
        TryLog(() => LogFailure(method, route, ex, problem, kind, outcomeUnknown));

        if (context.Response.HasStarted)
        {
            // Status and headers are already on the wire, so no problem body can follow them.
            TryLog(() => LogResponseStarted(logger, method, route, problem.Status, problem.Code));
            AbortSafely(context);
            return;
        }

        // Cleared first, dropping whatever status and headers the failed handler had set, such as a partial
        // Save-Outcome.
        await WriteProblemAsync(context, problem, outcomeUnknown, clearFirst: true);
    }

    private async Task MapEmptyStatusAsync(HttpContext context)
    {
        HttpResponse response = context.Response;
        if (response.HasStarted
            || response.ContentLength > 0
            || !string.IsNullOrEmpty(response.ContentType)
            || HealthEndpoint.Serves(context))
        {
            return;
        }

        string? code = response.StatusCode switch
        {
            StatusCodes.Status404NotFound when HasProblemSegment(context.Request.Path) => ProblemCodes.NotFound,
            StatusCodes.Status405MethodNotAllowed => ProblemCodes.MethodNotAllowed,
            StatusCodes.Status415UnsupportedMediaType => ProblemCodes.UnsupportedMediaType,
            _ => null,
        };

        if (code is null)
        {
            return;
        }

        // Not cleared: routing's Allow header on a 405 must survive.
        await WriteProblemAsync(
            context,
            ApiProblem.Create(response.StatusCode, code),
            outcomeUnknown: false,
            clearFirst: false);
    }

    /// <summary>
    /// Writes <paramref name="problem"/>, or aborts the connection when that fails, so nothing escapes to the
    /// framework's own error handling.
    /// </summary>
    private async Task WriteProblemAsync(HttpContext context, ApiProblem problem, bool outcomeUnknown, bool clearFirst)
    {
        try
        {
            if (clearFirst)
            {
                context.Response.Clear();
            }

            await ApiProblem.WriteAsync(context, problem, outcomeUnknown);
        }
        catch (Exception writeFailure)
        {
            TryLog(() =>
            {
                // A client that left mid-write is routine; any other write failure is a defect worth an Error.
                LogLevel level = context.RequestAborted.IsCancellationRequested ? LogLevel.Debug : LogLevel.Error;
                LogWriteFailed(
                    logger,
                    level,
                    problem.Status,
                    MethodLabelOf(context.Request.Method),
                    RouteTemplateOf(context),
                    TypeNameOf(writeFailure));
            });
            AbortSafely(context);
        }
    }

    // HTTP method tokens are caller-controlled; logs use only these fixed labels.
    private static string MethodLabelOf(string method) => method switch
    {
        _ when HttpMethods.IsGet(method) => HttpMethods.Get,
        _ when HttpMethods.IsHead(method) => HttpMethods.Head,
        _ when HttpMethods.IsPost(method) => HttpMethods.Post,
        _ when HttpMethods.IsPut(method) => HttpMethods.Put,
        _ when HttpMethods.IsDelete(method) => HttpMethods.Delete,
        _ when HttpMethods.IsPatch(method) => HttpMethods.Patch,
        _ when HttpMethods.IsOptions(method) => HttpMethods.Options,
        _ when HttpMethods.IsTrace(method) => HttpMethods.Trace,
        _ when HttpMethods.IsConnect(method) => HttpMethods.Connect,
        _ => "OTHER",
    };

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch (Exception)
        {
            // Provider failures can contain request data and must not interfere with handling the original error.
            return;
        }
    }

    private static void AbortSafely(HttpContext context)
    {
        try
        {
            context.Abort();
        }
        catch (Exception)
        {
            // There is no response left to write, and a transport failure must not reach the host's logger.
            return;
        }
    }

    private static (ApiProblem Problem, FailureKind Kind, bool OutcomeUnknown) Map(Exception ex)
    {
        switch (ex)
        {
            case ApiProblemException p:
                try
                {
                    return (ApiProblem.Create(p.Status, p.Code, p.Errors), FailureKind.Expected, false);
                }
                catch (ArgumentException)
                {
                    // An errors list with a null key or message list is a defect of the thrower, not a 4xx.
                    return Unexpected();
                }

            case FormNotFoundException:
                return Expected(StatusCodes.Status404NotFound, ProblemCodes.FormNotFound);

            case RecordDeletedException:
                return Expected(StatusCodes.Status409Conflict, ProblemCodes.RecordDeleted);

            case DataStoreUnavailableException unavailable:
                return (
                    ApiProblem.Create(
                        StatusCodes.Status503ServiceUnavailable,
                        ProblemCodes.DatabaseUnavailable,
                        outcomeUnknown: unavailable.OutcomeUnknown),
                    FailureKind.Unavailable,
                    unavailable.OutcomeUnknown);

            // A safety net: the request-body reader maps a streamed body over the limit before this point.
            case BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }:
                return Expected(StatusCodes.Status413PayloadTooLarge, ProblemCodes.PayloadTooLarge);

            default:
                return Unexpected();
        }
    }

    private static (ApiProblem Problem, FailureKind Kind, bool OutcomeUnknown) Expected(int status, string code) =>
        (ApiProblem.Create(status, code), FailureKind.Expected, false);

    private static (ApiProblem Problem, FailureKind Kind, bool OutcomeUnknown) Unexpected() =>
        (
            ApiProblem.Create(StatusCodes.Status500InternalServerError, ProblemCodes.InternalError),
            FailureKind.Unexpected,
            false);

    // The exception object is never handed to the logger and no message is read: a console formatter would
    // print Message and ToString(), and provider messages can quote SQL text, object names and values.
    private void LogFailure(
        string method,
        string? route,
        Exception ex,
        ApiProblem problem,
        FailureKind kind,
        bool outcomeUnknown)
    {
        if (kind == FailureKind.Expected)
        {
            LogProblemAnswered(logger, method, route, problem.Status, problem.Code);
            return;
        }

        // The chain is walked only when the entry will be written.
        bool unavailable = kind == FailureKind.Unavailable;
        LogLevel level = unavailable ? LogLevel.Warning : LogLevel.Error;
        if (!logger.IsEnabled(level))
        {
            return;
        }

        SqlErrorFacts? sql = SqlErrorFacts.FromException(ex);
        var state = new FailureLogState(
            method, route, TypeNameOf(ex), InnerTypesOf(ex), sql?.Number, sql?.Class, StackTraceOf(ex),
            unavailable ? outcomeUnknown : null);
        logger.Log(
            level,
            unavailable ? new EventId(2, "LogDatabaseUnavailable") : new EventId(1, "LogUnexpectedFailure"),
            state,
            exception: null,
            static (entry, _) => entry.ToString());
    }

    /// <summary>
    /// True when the client abandoned the request: its connection is gone, and the failure is the
    /// cancellation or the transport error that departure caused. A cancellation the client did not cause,
    /// such as a provider timeout surfacing as <see cref="OperationCanceledException"/>, is a 500.
    /// </summary>
    private static bool IsClientGone(HttpContext context, Exception ex) =>
        context.RequestAborted.IsCancellationRequested && ex is OperationCanceledException or IOException;

    /// <summary>The matched route template, which holds parameter names and never their values.</summary>
    private static string? RouteTemplateOf(HttpContext context) =>
        (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;

    /// <summary>
    /// True when hosting classifies the first segment of <paramref name="path"/> as <c>api</c> or
    /// <c>openapi</c>. A <c>health</c> segment is reserved for hosting but is not a problem segment.
    /// </summary>
    private static bool HasProblemSegment(PathString path) =>
        SpaFallbackConstraint.ClassifyFirstSegment(path) is ReservedPathSegment.Api or ReservedPathSegment.OpenApi;

    private static string TypeNameOf(Exception ex)
    {
        Type type = ex.GetType();
        return type.FullName ?? type.Name;
    }

    /// <summary>The full type names along the inner-exception chain, outermost first; null when it is empty.</summary>
    private static string? InnerTypesOf(Exception ex)
    {
        if (ex.InnerException is null)
        {
            return null;
        }

        var builder = new StringBuilder();
        for (Exception? inner = ex.InnerException; inner is not null; inner = inner.InnerException)
        {
            if (builder.Length > 0)
            {
                builder.Append(TypeSeparator);
            }

            builder.Append(TypeNameOf(inner));
        }

        return builder.ToString();
    }

    /// <summary>
    /// The type name and stack frames of each exception in the chain, outermost first, in the runtime's own
    /// layout but with every message left out.
    /// </summary>
    private static string StackTraceOf(Exception ex)
    {
        var builder = new StringBuilder();
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (!ReferenceEquals(current, ex))
            {
                builder.AppendLine().Append(StackSeparator);
            }

            builder.Append(TypeNameOf(current));

            string? frames = current.StackTrace;
            if (!string.IsNullOrEmpty(frames))
            {
                builder.AppendLine().Append(frames);
            }
        }

        return builder.ToString();
    }

    // Format absent values for readers without replacing the nulls or numbers in structured log providers.
    private readonly record struct FailureLogState(
        string Method,
        string? Route,
        string ExceptionType,
        string? InnerTypes,
        int? SqlNumber,
        byte? SqlClass,
        string StackTrace,
        bool? OutcomeUnknown) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private const string UnexpectedFormat =
            "Request {Method} {Route} failed with {ExceptionType}; inner exceptions: {InnerTypes}; "
            + "SQL error number {SqlNumber}, class {SqlClass}. Stack trace: {StackTrace}";

        private const string UnavailableFormat =
            "Request {Method} {Route} could not be served by the database: {ExceptionType}; "
            + "inner exceptions: {InnerTypes}; SQL error number {SqlNumber}, class {SqlClass}; "
            + "commit outcome unknown: {OutcomeUnknown}. Stack trace: {StackTrace}";

        public int Count => OutcomeUnknown.HasValue ? 9 : 8;

        public KeyValuePair<string, object?> this[int index] => index switch
        {
            0 => new(nameof(Method), Method),
            1 => new(nameof(Route), Route),
            2 => new(nameof(ExceptionType), ExceptionType),
            3 => new(nameof(InnerTypes), InnerTypes),
            4 => new(nameof(SqlNumber), SqlNumber),
            5 => new(nameof(SqlClass), SqlClass),
            6 when OutcomeUnknown.HasValue => new(nameof(OutcomeUnknown), OutcomeUnknown),
            _ when index == Count - 2 => new(nameof(StackTrace), StackTrace),
            _ when index == Count - 1 => new("{OriginalFormat}", OutcomeUnknown.HasValue ? UnavailableFormat : UnexpectedFormat),
            _ => throw new ArgumentOutOfRangeException(nameof(index)),
        };

        public override string ToString()
        {
            string description = OutcomeUnknown.HasValue ? "could not be served by the database:" : "failed with";
            string outcome = OutcomeUnknown is bool unknown ? $"; commit outcome unknown: {unknown}" : string.Empty;
            string number = SqlNumber?.ToString(CultureInfo.InvariantCulture) ?? "none";
            string errorClass = SqlClass?.ToString(CultureInfo.InvariantCulture) ?? "none";
            return $"Request {Method} {Route} {description} {ExceptionType}; inner exceptions: {InnerTypes ?? "none"}; "
                + $"SQL error number {number}, class {errorClass}{outcome}. Stack trace: {StackTrace}";
        }

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            for (var index = 0; index < Count; index++)
            {
                yield return this[index];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Debug,
        Message = "Request {Method} {Route} was abandoned by the client ({ExceptionType}); no response was sent.")]
    private static partial void LogClientAborted(ILogger logger, string method, string? route, string exceptionType);

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Debug,
        Message = "Request {Method} {Route} was answered with {StatusCode} {Code}.")]
    private static partial void LogProblemAnswered(
        ILogger logger,
        string method,
        string? route,
        int statusCode,
        string code);

    [LoggerMessage(
        EventId = 5,
        Level = LogLevel.Warning,
        Message = "Request {Method} {Route} failed after its response had started; the connection was aborted "
            + "instead of answering {StatusCode} {Code}.")]
    private static partial void LogResponseStarted(
        ILogger logger,
        string method,
        string? route,
        int statusCode,
        string code);

    [LoggerMessage(
        EventId = 6,
        Message = "Writing the {StatusCode} problem response of request {Method} {Route} failed with "
            + "{ExceptionType}; the connection was aborted.")]
    private static partial void LogWriteFailed(
        ILogger logger,
        LogLevel level,
        int statusCode,
        string method,
        string? route,
        string exceptionType);
}
