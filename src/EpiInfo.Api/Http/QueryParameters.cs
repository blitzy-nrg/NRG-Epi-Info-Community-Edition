using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using EpiInfo.Api.Errors;
using EpiInfo.Domain.Exceptions;
using EpiInfo.Domain.Search;
using EpiInfo.Domain.Validation;
using Microsoft.Extensions.Primitives;

namespace EpiInfo.Api.Http;

/// <summary>The checked route and query values of <c>GET /api/forms/{viewId}/records/at/{position}</c>.</summary>
/// <param name="Position">
/// The supplied 1-based position, or a nonpositive sentinel for an integer outside the 32-bit range. After
/// resolving the form, the store returns null for a position below 1 or above the count, which the endpoint
/// answers with 404 <c>position_out_of_range</c>.
/// </param>
/// <param name="IncludeDeleted">Whether the position counts soft-deleted records; false when not supplied.</param>
public sealed record AtQuery(int Position, bool IncludeDeleted);

/// <summary>The checked query values of <c>GET /api/forms/{viewId}/records</c>.</summary>
/// <param name="Q">
/// The contains filter exactly as supplied, never trimmed, shortened or escaped; null when <c>q</c> is absent or
/// blank, which applies no filter. The record reader builds and binds the LIKE pattern itself.
/// </param>
/// <param name="IncludeDeleted">Whether soft-deleted records are listed; false when not supplied.</param>
/// <param name="Page">
/// The 1-based page, at least 1; <see cref="QueryParameters.DefaultPage"/> when not supplied.
/// </param>
/// <param name="PageSize">
/// The page size, from 1 to <see cref="QueryParameters.MaxPageSize"/>; <see cref="QueryParameters.DefaultPageSize"/>
/// when not supplied.
/// </param>
public sealed record ListQuery(string? Q, bool IncludeDeleted, int Page, int PageSize);

/// <summary>
/// The rules of every route and query parameter the API reads: <c>viewId</c>, <c>position</c>, <c>page</c>,
/// <c>pageSize</c>, <c>includeDeleted</c> and <c>q</c>. Handlers bind each one as a string and pass it here, so every
/// endpoint answers the same value with the same 400 or 404, and no endpoint parses a parameter itself.
/// </summary>
/// <remarks>
/// <para>
/// Endpoints call <see cref="ViewId"/> before any other helper of this class, so a form id that cannot name a form
/// decides the response first: <c>/api/forms/abc/records?page=0</c> is 404 <c>form_not_found</c>, while
/// <c>/api/forms/1/records?page=0</c> is 400 <c>bad_request</c>.
/// </para>
/// <para>
/// Every 400 is thrown as <see cref="ApiProblemException"/> with the code <c>bad_request</c>. A helper that reads
/// several parameters reports every offending key in one response, in the key order of its route. Each message is
/// one of the fixed sentences below and never echoes the submitted value. A query key given more than once is
/// offending; keys match ignoring case, as the framework's query collection does.
/// </para>
/// <para>
/// The values are untrusted. They are parsed here, never used as SQL text, and an id is resolved by the store
/// against metadata. The class is static and pure: it holds no state, writes no log and performs no I/O.
/// </para>
/// </remarks>
public static class QueryParameters
{
    /// <summary>The <c>position</c> message for a value that is not an optionally signed run of ASCII digits.</summary>
    public const string PositionMessage = "position must be an integer.";

    /// <summary>
    /// The <c>includeDeleted</c> message for a value other than <c>true</c> or <c>false</c>, an empty value, or the
    /// key given more than once.
    /// </summary>
    public const string IncludeDeletedMessage = "includeDeleted must be true or false.";

    /// <summary>
    /// The <c>page</c> message for a value that is not a 32-bit integer of at least 1, or a repeated key.
    /// </summary>
    public const string PageMessage = "page must be an integer of at least 1.";

    /// <summary>
    /// The <c>pageSize</c> message for a value that is not a 32-bit integer from 1 to 200, or a repeated key.
    /// </summary>
    public const string PageSizeMessage = "pageSize must be an integer from 1 to 200.";

    /// <summary>
    /// The <c>q</c> message for a value whose escaped contains pattern exceeds
    /// <see cref="LikePatterns.MaxPatternLength"/> UTF-16 code units.
    /// </summary>
    public const string QTooLongMessage = "The search text is too long.";

    /// <summary>The <c>q</c> message for a value holding U+0000, which <c>LIKE</c> does not support.</summary>
    public const string QUnsupportedCharacterMessage = "The search text contains an unsupported character.";

    /// <summary>The <c>q</c> message for the key given more than once.</summary>
    public const string QRepeatedMessage = "q must be given at most once.";

    /// <summary>The page of the records list when <c>page</c> is not supplied.</summary>
    public const int DefaultPage = 1;

    /// <summary>The page size of the records list when <c>pageSize</c> is not supplied.</summary>
    public const int DefaultPageSize = 50;

    /// <summary>The largest page size the records list accepts.</summary>
    public const int MaxPageSize = 200;

    internal const string PositionKey = "position";
    internal const string IncludeDeletedKey = "includeDeleted";
    internal const string PageKey = "page";
    internal const string PageSizeKey = "pageSize";
    internal const string QKey = "q";

    private enum Occurrence
    {
        Absent,
        Single,
        Repeated,
    }

    /// <summary>Parses the <c>viewId</c> route value.</summary>
    /// <remarks>
    /// Only an optionally signed run of ASCII digits within the 32-bit range is accepted: no whitespace, thousands
    /// separator, decimal point or exponent. Anything else cannot be in <c>metaViews</c>, so it is answered as an
    /// unknown form rather than as a 400. An integer is returned as is; whether it names a form is the store's
    /// decision, which throws the same exception for an unknown id.
    /// </remarks>
    /// <param name="raw">The route value as bound.</param>
    /// <returns>The form id.</returns>
    /// <exception cref="FormNotFoundException">
    /// The value is not a 32-bit integer (404 <c>form_not_found</c>).
    /// </exception>
    public static int ViewId(string raw)
    {
        if (IsSignedDigits(raw)
            && int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int viewId))
        {
            return viewId;
        }

        throw new FormNotFoundException();
    }

    /// <summary>Parses the 1-based <c>position</c> route value.</summary>
    /// <remarks>
    /// The value must be an optionally signed run of ASCII digits. An integer within the 32-bit range is returned
    /// unchanged. An integer outside that range becomes <see cref="int.MinValue"/>, so the store treats it as
    /// outside the selected set after resolving the form.
    /// </remarks>
    /// <param name="raw">The route value as bound.</param>
    /// <returns>The position, possibly outside the record set.</returns>
    /// <exception cref="ApiProblemException">400 <c>bad_request</c> with the key <c>position</c>.</exception>
    public static int Position(string raw)
    {
        string? message = CheckPosition(raw, out int position);
        if (message is not null)
        {
            throw ApiProblemException.BadRequest(PositionKey, message);
        }

        return position;
    }

    /// <summary>
    /// Reads the <c>includeDeleted</c> query value of <c>GET .../records/count</c>; the list and position routes read
    /// it through <see cref="List"/> and <see cref="At"/>. The search body's member of that name belongs to
    /// <see cref="RequestShape"/>.
    /// </summary>
    /// <param name="query">The request's query collection.</param>
    /// <returns>
    /// False when the key is absent; otherwise the single value <c>true</c> or <c>false</c>, compared ignoring case.
    /// </returns>
    /// <exception cref="ApiProblemException">
    /// 400 <c>bad_request</c> with the key <c>includeDeleted</c>, for any other value, an empty value or a
    /// repeated key.
    /// </exception>
    public static bool IncludeDeleted(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);

        string? message = CheckIncludeDeleted(query, out bool includeDeleted);
        if (message is not null)
        {
            throw ApiProblemException.BadRequest(IncludeDeletedKey, message);
        }

        return includeDeleted;
    }

    /// <summary>Reads the parameters of <c>GET .../records/at/{position}</c>.</summary>
    /// <param name="rawPosition">The <c>position</c> route value as bound; see <see cref="Position"/>.</param>
    /// <param name="query">The request's query collection; see <see cref="IncludeDeleted"/>.</param>
    /// <returns>The checked position and <c>includeDeleted</c> flag.</returns>
    /// <exception cref="ApiProblemException">
    /// 400 <c>bad_request</c> naming every offending key, in the order <c>position</c>, <c>includeDeleted</c>.
    /// </exception>
    public static AtQuery At(string rawPosition, IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var errors = new List<FieldErrors>(2);
        AddError(errors, PositionKey, CheckPosition(rawPosition, out int position));
        AddError(errors, IncludeDeletedKey, CheckIncludeDeleted(query, out bool includeDeleted));
        ThrowIfAny(errors);

        return new AtQuery(position, includeDeleted);
    }

    /// <summary>Reads the query of <c>GET .../records</c>.</summary>
    /// <remarks>
    /// <c>page</c> may be any 32-bit integer of at least 1; a page past the end is valid input, and the store owns the
    /// offset arithmetic. A blank <c>q</c> applies no filter. For a non-blank <c>q</c>, first reject an escaped
    /// contains pattern exceeding <see cref="LikePatterns.MaxPatternLength"/>, then reject U+0000 in a pattern
    /// that fits. Both errors use the key <c>q</c>.
    /// </remarks>
    /// <param name="query">The request's query collection.</param>
    /// <returns>The checked filter, flag and paging values, with defaults for absent keys.</returns>
    /// <exception cref="ApiProblemException">
    /// 400 <c>bad_request</c> naming every offending key, in the order <c>page</c>, <c>pageSize</c>,
    /// <c>includeDeleted</c>, <c>q</c>.
    /// </exception>
    public static ListQuery List(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);

        var errors = new List<FieldErrors>(4);
        AddError(
            errors,
            PageKey,
            CheckInteger(query, PageKey, DefaultPage, 1, int.MaxValue, PageMessage, out int page));
        AddError(
            errors,
            PageSizeKey,
            CheckInteger(query, PageSizeKey, DefaultPageSize, 1, MaxPageSize, PageSizeMessage, out int pageSize));
        AddError(errors, IncludeDeletedKey, CheckIncludeDeleted(query, out bool includeDeleted));
        AddError(errors, QKey, CheckQ(query, out string? q));
        ThrowIfAny(errors);

        return new ListQuery(q, includeDeleted, page, pageSize);
    }

    // Each rule below is written once and returns its failure message, or null when the value is accepted, so the
    // single-key helpers and the route helpers report the same message for the same value.

    private static string? CheckPosition(string? raw, out int position)
    {
        position = 0;
        if (!IsSignedDigits(raw))
        {
            return PositionMessage;
        }

        if (!int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out position))
        {
            // Only overflow fails after the shape check. A value below 1 cannot alias a valid ordinal, and the
            // store resolves the form before treating the position as out of range.
            position = int.MinValue;
        }

        return null;
    }

    private static string? CheckIncludeDeleted(IQueryCollection query, out bool includeDeleted)
    {
        includeDeleted = false;
        Occurrence occurrence = Lookup(query, IncludeDeletedKey, out string? value);
        if (occurrence == Occurrence.Absent)
        {
            return null;
        }

        if (occurrence == Occurrence.Single)
        {
            // Compared exactly, not through bool.TryParse, which would also accept surrounding whitespace.
            if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
            {
                includeDeleted = true;
                return null;
            }

            if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return IncludeDeletedMessage;
    }

    private static string? CheckInteger(
        IQueryCollection query,
        string key,
        int defaultValue,
        int minimum,
        int maximum,
        string message,
        out int result)
    {
        result = defaultValue;
        Occurrence occurrence = Lookup(query, key, out string? value);
        if (occurrence == Occurrence.Absent)
        {
            return null;
        }

        if (occurrence == Occurrence.Single
            && IsSignedDigits(value)
            && int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int parsed)
            && parsed >= minimum
            && parsed <= maximum)
        {
            result = parsed;
            return null;
        }

        return message;
    }

    private static string? CheckQ(IQueryCollection query, out string? q)
    {
        q = null;
        Occurrence occurrence = Lookup(query, QKey, out string? value);
        if (occurrence == Occurrence.Absent)
        {
            return null;
        }

        if (occurrence == Occurrence.Repeated)
        {
            return QRepeatedMessage;
        }

        if (LikePatterns.IsBlank(value))
        {
            return null;
        }

        if (!LikePatterns.TryBuildContains(value, out _))
        {
            return QTooLongMessage;
        }

        if (LikePatterns.HasUnsupportedCharacter(value))
        {
            return QUnsupportedCharacterMessage;
        }

        q = value;
        return null;
    }

    private static Occurrence Lookup(IQueryCollection query, string key, out string? value)
    {
        value = null;
        if (!query.TryGetValue(key, out StringValues values) || values.Count == 0)
        {
            return Occurrence.Absent;
        }

        if (values.Count > 1)
        {
            return Occurrence.Repeated;
        }

        value = values[0];
        return Occurrence.Single;
    }

    // Checked by hand rather than with a regular expression, whose $ also matches before a trailing newline.
    private static bool IsSignedDigits([NotNullWhen(true)] string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        int start = raw[0] is '+' or '-' ? 1 : 0;
        if (start == raw.Length)
        {
            return false;
        }

        for (int index = start; index < raw.Length; index++)
        {
            if (!char.IsAsciiDigit(raw[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static void AddError(List<FieldErrors> errors, string key, string? message)
    {
        if (message is not null)
        {
            errors.Add(new FieldErrors(key, [message]));
        }
    }

    private static void ThrowIfAny(List<FieldErrors> errors)
    {
        if (errors.Count > 0)
        {
            throw ApiProblemException.BadRequest(errors.ToArray());
        }
    }
}
