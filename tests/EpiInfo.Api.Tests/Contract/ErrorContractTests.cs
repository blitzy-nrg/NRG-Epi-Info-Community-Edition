using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Http;
using EpiInfo.Api.Tests.Infrastructure;
using EpiInfo.Domain;
using EpiInfo.Domain.Contracts;
using EpiInfo.Domain.Exceptions;
using EpiInfo.Domain.Metadata;
using EpiInfo.Domain.Search;
using EpiInfo.Domain.Validation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace EpiInfo.Api.Tests.Contract;

/// <summary>Builds and sends the requests of the contract tests.</summary>
internal static class ContractHttp
{
    /// <summary>The media type every JSON request body is sent with.</summary>
    public const string JsonMediaType = "application/json";

    /// <summary>The media type of <see cref="Text"/>.</summary>
    public const string TextMediaType = "text/plain";

    /// <summary>A UTF-8 body sent as <c>application/json</c> (with a <c>charset</c> parameter, which the API ignores).</summary>
    /// <param name="raw">The body text, sent as is, so malformed JSON can be sent too.</param>
    /// <returns>The content; the request that carries it disposes it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="raw"/> is null.</exception>
    public static HttpContent Json(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return new StringContent(raw, Encoding.UTF8, JsonMediaType);
    }

    /// <summary>A UTF-8 body sent as <c>text/plain</c>, for the 415 cases.</summary>
    /// <param name="raw">The body text.</param>
    /// <returns>The content; the request that carries it disposes it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="raw"/> is null.</exception>
    public static HttpContent Text(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return new StringContent(raw, Encoding.UTF8, TextMediaType);
    }

    /// <summary>Sends one request and returns its buffered response.</summary>
    /// <param name="client">The host's client; <paramref name="path"/> is resolved against its base address.</param>
    /// <param name="method">The HTTP method.</param>
    /// <param name="path">The path and query, for example <c>/api/forms/904/records?page=2</c>.</param>
    /// <param name="content">The body, or null for none; it is disposed with the request.</param>
    /// <param name="headers">
    /// Extra headers, sent without validation; a content header (for example <c>Content-Type</c>) goes on the
    /// content.
    /// </param>
    /// <returns>The response, with its body already read; the caller disposes it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="client"/>, <paramref name="method"/> or <paramref name="path"/> is null.</exception>
    /// <exception cref="ArgumentException">A header can be placed neither on the request nor on its content.</exception>
    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        HttpContent? content = null,
        IEnumerable<KeyValuePair<string, string>>? headers = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);

        using var request = new HttpRequestMessage(method, path) { Content = content };
        foreach (var (name, value) in headers ?? [])
        {
            if (!request.Headers.TryAddWithoutValidation(name, value)
                && (content is null || !content.Headers.TryAddWithoutValidation(name, value)))
            {
                throw new ArgumentException($"The header {name} cannot be sent on this request.", nameof(headers));
            }
        }

        return await client.SendAsync(request, HttpCompletionOption.ResponseContentRead);
    }
}

/// <summary>
/// The one assertion of the API's problem body: status, exact content type, exact member set,
/// fixed <c>detail</c>, the <c>errors</c> shape, and the <c>Retry-After</c> and <c>Save-Outcome</c> headers.
/// </summary>
internal static class ProblemAssert
{
    /// <summary>The <c>detail</c> of a 503 whose commit the database did not confirm, written out as the contract fixes it.</summary>
    public const string OutcomeUnknownDetail =
        "The database did not confirm the save; reload the record before saving again.";

    private const string ErrorsMember = "errors";

    private static readonly string[] BaseMembers = ["type", "title", "status", "detail", "code"];

    /// <summary>Asserts a problem response given as raw parts, so a response read off a socket is judged alike.</summary>
    /// <param name="actualStatus">The response status.</param>
    /// <param name="contentType">The <c>Content-Type</c> header value, or null when absent.</param>
    /// <param name="headers">Every response and content header; names are matched ignoring case.</param>
    /// <param name="body">The response body text.</param>
    /// <param name="status">The expected status.</param>
    /// <param name="code">The expected <c>code</c>, one of the <see cref="ProblemCodes"/> constants.</param>
    /// <param name="outcomeUnknown">
    /// True when the problem must be the unconfirmed-commit 503: the reload <c>detail</c> and
    /// <c>Save-Outcome: unknown</c>. False requires the header to be absent.
    /// </param>
    /// <returns>A detached copy of the body's root object.</returns>
    public static JsonElement AssertProblem(
        int actualStatus,
        string? contentType,
        IReadOnlyDictionary<string, string> headers,
        string body,
        int status,
        string code,
        bool outcomeUnknown = false)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(code);

        Assert.True(
            actualStatus == status,
            $"Expected status {status} ({code}) but got {actualStatus}. Body: {Shorten(body)}");
        Assert.Equal(ApiProblem.ContentType, contentType);

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);

        // Only a 400 that names keys carries errors; empty_record is the one 400 without them.
        var expectsErrors = status == StatusCodes.Status400BadRequest
            && !string.Equals(code, ProblemCodes.EmptyRecord, StringComparison.Ordinal);
        string[] expectedMembers = expectsErrors ? [.. BaseMembers, ErrorsMember] : BaseMembers;
        Assert.Equal(expectedMembers, root.EnumerateObject().Select(member => member.Name).ToArray());

        Assert.Equal("about:blank", StringMember(root, "type"));
        Assert.Equal(ReasonPhrases.GetReasonPhrase(status), StringMember(root, "title"));
        var statusMember = root.GetProperty("status");
        Assert.Equal(JsonValueKind.Number, statusMember.ValueKind);
        Assert.Equal(status, statusMember.GetInt32());
        Assert.Equal(outcomeUnknown ? OutcomeUnknownDetail : Detail(code), StringMember(root, "detail"));
        Assert.Equal(code, StringMember(root, "code"));

        if (expectsErrors)
        {
            var errors = root.GetProperty(ErrorsMember);
            Assert.Equal(JsonValueKind.Object, errors.ValueKind);
            Assert.NotEmpty(errors.EnumerateObject());
            foreach (var entry in errors.EnumerateObject())
            {
                Assert.Equal(JsonValueKind.Array, entry.Value.ValueKind);
                Assert.True(entry.Value.GetArrayLength() > 0, $"The errors entry {entry.Name} has no message.");
                Assert.All(entry.Value.EnumerateArray(), message => Assert.Equal(JsonValueKind.String, message.ValueKind));
            }
        }

        // The API never sets Retry-After, on a 503 or anywhere else.
        Assert.False(TryGetHeader(headers, "Retry-After", out _), "A problem response carries Retry-After.");

        var hasSaveOutcome = TryGetHeader(headers, ApiProblem.SaveOutcomeHeader, out var saveOutcome);
        if (outcomeUnknown)
        {
            Assert.True(hasSaveOutcome, "The unconfirmed-commit 503 has no Save-Outcome header.");
            Assert.Equal(ApiProblem.SaveOutcomeUnknown, saveOutcome);
        }
        else
        {
            Assert.False(hasSaveOutcome, "A problem response other than an unconfirmed commit carries Save-Outcome.");
        }

        return root.Clone();
    }

    /// <summary>Reads <paramref name="response"/> and asserts it as <see cref="AssertProblem"/> does.</summary>
    /// <param name="response">The buffered response.</param>
    /// <param name="status">The expected status.</param>
    /// <param name="code">The expected <c>code</c>.</param>
    /// <param name="outcomeUnknown">Whether the problem must be the unconfirmed-commit 503.</param>
    /// <returns>A detached copy of the body's root object.</returns>
    public static async Task<JsonElement> AssertProblemAsync(
        HttpResponseMessage response,
        int status,
        string code,
        bool outcomeUnknown = false)
    {
        ArgumentNullException.ThrowIfNull(response);

        var headers = CollectHeaders(response);
        var body = await response.Content.ReadAsStringAsync();
        TryGetHeader(headers, "Content-Type", out var contentType);
        return AssertProblem((int)response.StatusCode, contentType, headers, body, status, code, outcomeUnknown);
    }

    /// <summary>
    /// Every response and content header of <paramref name="response"/> as sent, by name ignoring case; repeated
    /// values are joined with <c>", "</c>.
    /// </summary>
    /// <param name="response">The response.</param>
    /// <returns>The headers.</returns>
    public static Dictionary<string, string> CollectHeaders(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in response.Headers.NonValidated)
        {
            headers[name] = values.ToString();
        }

        foreach (var (name, values) in response.Content.Headers.NonValidated)
        {
            headers[name] = values.ToString();
        }

        return headers;
    }

    /// <summary>Asserts the <c>errors</c> keys in order, and each key's messages exactly.</summary>
    /// <param name="problem">A problem body returned by <see cref="AssertProblem"/>.</param>
    /// <param name="expected">The keys in report order, each with its messages in order.</param>
    public static void AssertErrors(JsonElement problem, params (string Key, string[] Messages)[] expected)
    {
        ArgumentNullException.ThrowIfNull(expected);

        var actual = ErrorsOf(problem);
        Assert.Equal(expected.Select(entry => entry.Key).ToArray(), actual.Select(entry => entry.Key).ToArray());
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Messages, actual[i].Messages);
        }
    }

    /// <summary>Asserts the <c>errors</c> keys in order, without comparing messages.</summary>
    /// <param name="problem">A problem body returned by <see cref="AssertProblem"/>.</param>
    /// <param name="keys">The keys in report order.</param>
    public static void AssertErrorKeys(JsonElement problem, params string[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        Assert.Equal(keys, ErrorsOf(problem).Select(entry => entry.Key).ToArray());
    }

    /// <summary>The fixed <c>detail</c> sentence the API's problem catalog gives <paramref name="code"/>.</summary>
    /// <param name="code">One of the <see cref="ProblemCodes"/> constants.</param>
    /// <returns>The sentence.</returns>
    public static string Detail(string code) =>
        // The catalog accessor itself is internal to the API, so the sentence is read through the public factory
        // that every problem body is built with, rather than re-typed here.
        ApiProblem.Create(ProblemCodes.StatusOf(code), code).Detail;

    private static (string Key, string[] Messages)[] ErrorsOf(JsonElement problem)
    {
        Assert.True(problem.TryGetProperty(ErrorsMember, out var errors), "The problem body has no errors member.");
        return errors.EnumerateObject()
            .Select(entry => (entry.Name, entry.Value.EnumerateArray().Select(message => message.GetString() ?? string.Empty).ToArray()))
            .ToArray();
    }

    private static string? StringMember(JsonElement root, string name)
    {
        var member = root.GetProperty(name);
        Assert.Equal(JsonValueKind.String, member.ValueKind);
        return member.GetString();
    }

    private static bool TryGetHeader(IReadOnlyDictionary<string, string> headers, string name, out string? value)
    {
        foreach (var (key, candidate) in headers)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = candidate;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static string Shorten(string body) => body.Length <= 2000 ? body : body[..2000] + "...";
}

/// <summary>
/// The API error contract over the in-memory store: every problem code with its status and <c>errors</c> keys,
/// the request-shape rules of the route, query and body members, unmatched routes and methods, store failures,
/// and the empty form. No test needs a database.
/// </summary>
/// <remarks>
/// Each <see cref="ApiHost"/> backed by a <see cref="FakeDataStore"/> gets a fresh store, so no call or injected
/// failure carries over. A DELETE for an unknown form makes no store write call. A DELETE for an unknown record in
/// a known form calls <c>SoftDeleteRecordAsync</c> once without a record pre-read and leaves the records unchanged.
/// </remarks>
public sealed class ErrorContractTests
{
    private const int Empty = FakeForms.EmptyViewId;
    private const int Typed = FakeForms.TypedViewId;
    private const int WithRecords = FakeForms.RecordsViewId;

    private static readonly int[] AllViewIds = [.. FakeForms.All().Select(form => form.Definition.ViewId)];

    // ---------------------------------------------------------------- viewId: anything that names no form is 404

    public static TheoryData<string, string> ViewIdCases()
    {
        var data = new TheoryData<string, string>();
        string[] kinds = ["form", "list", "count", "at", "get", "create", "update", "delete", "search", "field-event"];
        string[] viewIds = ["abc", "1.5", "2147483648", "99999"];
        foreach (var kind in kinds)
        {
            foreach (var viewId in viewIds)
            {
                data.Add(kind, viewId);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ViewIdCases))]
    public async Task A_view_id_that_names_no_form_is_form_not_found_on_every_route(string kind, string viewId)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        var recordId = Guid.NewGuid().ToString();
        string? body = kind switch
        {
            "create" or "update" => """{"values":{}}""",
            "search" => """{"criteria":[{"field":"x","value":null}]}""",
            "field-event" => """{"event":"FieldBefore","fieldName":"x","values":{}}""",
            _ => null,
        };
        await using var host = await StartAsync(store);

        using var response = await SendAsync(host, kind, viewId, recordId, body);

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, ProblemCodes.FormNotFound);
        AssertNoWrite(store, before);
    }

    [Fact]
    public void A_bound_view_id_with_a_trailing_nul_is_form_not_found()
    {
        // Kestrel rejects %00 in a path before the route binder sees it.
        Assert.Throws<FormNotFoundException>(() => QueryParameters.ViewId("1\0"));
    }

    // ---------------------------------------------------------------- includeDeleted and paging query values

    public static TheoryData<string, string> MalformedIncludeDeletedCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var route in IncludeDeletedRoutes)
        {
            foreach (var value in new[] { "yes", "1", "tru", "null" })
            {
                data.Add(route, value);
            }
        }

        return data;
    }

    public static TheoryData<string, string> CasedIncludeDeletedCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var route in IncludeDeletedRoutes)
        {
            data.Add(route, "TRUE");
            data.Add(route, "False");
        }

        return data;
    }

    // The three routes that read includeDeleted from the query, relative to the records path of form 904.
    private static readonly string[] IncludeDeletedRoutes = ["", "/at/1", "/count"];

    [Theory]
    [MemberData(nameof(MalformedIncludeDeletedCases))]
    public async Task A_malformed_includeDeleted_is_bad_request_on_every_route_that_reads_it(string route, string value)
    {
        await using var host = await StartAsync(new FakeDataStore());

        using var response = await GetAsync(
            host, $"{RecordsPath(WithRecords)}{route}?includeDeleted={Uri.EscapeDataString(value)}");

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("includeDeleted", [QueryParameters.IncludeDeletedMessage]));
    }

    [Theory]
    [MemberData(nameof(CasedIncludeDeletedCases))]
    public async Task IncludeDeleted_is_read_ignoring_case(string route, string value)
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);

        using var response = await GetAsync(host, $"{RecordsPath(WithRecords)}{route}?includeDeleted={value}");

        var json = await ReadJsonAsync(response, HttpStatusCode.OK);
        if (route == "/count")
        {
            // The count proves the flag was applied, not merely accepted.
            var records = store.Records(WithRecords);
            var includeDeleted = value.Equals("true", StringComparison.OrdinalIgnoreCase);
            var expected = includeDeleted ? records.Count : records.Count(record => record.RecStatus == 1);
            Assert.Equal(expected, json.GetProperty("count").GetInt32());
        }
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("2147483648")]
    [InlineData("1\0")]
    public async Task A_page_that_is_not_an_integer_of_at_least_one_is_bad_request(string page)
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);

        using var response = await GetAsync(host, $"{RecordsPath(WithRecords)}?page={Uri.EscapeDataString(page)}");

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("page", [QueryParameters.PageMessage]));
        Assert.Empty(store.Calls);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("0")]
    [InlineData("201")]
    [InlineData("-5")]
    [InlineData("5\0")]
    public async Task A_page_size_outside_one_to_two_hundred_is_bad_request(string pageSize)
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);

        using var response = await GetAsync(host, $"{RecordsPath(WithRecords)}?pageSize={Uri.EscapeDataString(pageSize)}");

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("pageSize", [QueryParameters.PageSizeMessage]));
        Assert.Empty(store.Calls);
    }

    [Fact]
    public async Task The_largest_page_size_and_the_first_page_are_accepted()
    {
        await using var host = await StartAsync(new FakeDataStore());

        using var response = await GetAsync(host, $"{RecordsPath(WithRecords)}?pageSize=200&page=1");

        var json = await ReadJsonAsync(response, HttpStatusCode.OK);
        Assert.Equal(1, json.GetProperty("page").GetInt32());
        Assert.Equal(200, json.GetProperty("pageSize").GetInt32());
    }

    [Fact]
    public async Task Every_offending_list_parameter_is_reported_in_one_response_in_route_order()
    {
        await using var host = await StartAsync(new FakeDataStore());

        using var response = await GetAsync(host, $"{RecordsPath(WithRecords)}?page=0&pageSize=0&includeDeleted=maybe");

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(
            problem,
            ("page", [QueryParameters.PageMessage]),
            ("pageSize", [QueryParameters.PageSizeMessage]),
            ("includeDeleted", [QueryParameters.IncludeDeletedMessage]));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("1.5")]
    public async Task A_position_that_is_not_an_integer_is_bad_request(string position)
    {
        await using var host = await StartAsync(new FakeDataStore());

        using var response = await GetAsync(host, $"{RecordsPath(WithRecords)}/at/{position}");

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("position", [QueryParameters.PositionMessage]));
    }

    [Theory]
    [InlineData("2147483647", int.MaxValue)]
    [InlineData("2147483648", null)]
    [InlineData("-2147483649", null)]
    public void Position_preserves_the_maximum_ordinal_and_maps_overflow_below_one(string raw, int? expectedOrdinal)
    {
        int position = QueryParameters.Position(raw);

        Assert.Equal(expectedOrdinal, position >= 1 ? position : null);
    }

    // An integer outside the selected set, including one beyond the 32-bit range, is out of range, not malformed.
    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("99999999999")]
    public async Task An_integer_position_outside_the_set_is_position_out_of_range(string position)
    {
        await using var host = await StartAsync(new FakeDataStore());

        using var response = await GetAsync(host, $"{RecordsPath(WithRecords)}/at/{position}");

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, ProblemCodes.PositionOutOfRange);
    }

    [Fact]
    public async Task An_overflowing_position_on_an_unknown_form_is_form_not_found()
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);

        using var response = await GetAsync(host, $"{RecordsPath(99999)}/at/2147483648");

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, ProblemCodes.FormNotFound);
        Assert.Equal(nameof(IDataStore.GetRecordAtAsync), Assert.Single(store.Calls).Method);
    }

    // ---------------------------------------------------------------- q length limit

    // The LIKE pattern is '%' + q, with '\', '%', '_' and '[' each escaped by '\', + '%'; at most 4,000 UTF-16 units.
    [Theory]
    [InlineData('a')]
    [InlineData('é')]
    [InlineData('中')]
    public async Task A_q_whose_pattern_is_exactly_the_limit_is_accepted(char character)
    {
        var q = new string(character, 3998);
        var form = FakeForms.WithRecords() with
        {
            // A shortened q would also match the second record.
            Records =
            [
                new FakeRecordSeed(1, new Dictionary<string, object?> { [FakeForms.Name] = q }),
                new FakeRecordSeed(1, new Dictionary<string, object?> { [FakeForms.Name] = q[..^1] }),
            ],
        };
        var store = new FakeDataStore(form);
        await using var host = await StartAsync(store);

        using var response = await GetAsync(host,
            $"{RecordsPath(WithRecords)}?q={Uri.EscapeDataString(q)}&page=1&pageSize=200&includeDeleted=false");

        var json = await ReadJsonAsync(response, HttpStatusCode.OK);
        Assert.Equal(1, json.GetProperty("total").GetInt32());
        var item = Assert.Single(json.GetProperty("items").EnumerateArray());
        Assert.Equal(q, item.GetProperty("values").GetProperty(FakeForms.Name).GetString());
        var call = Assert.Single(store.Calls);
        Assert.Equal(nameof(IDataStore.ListRecordsAsync), call.Method);
        Assert.Equal(WithRecords, call.ViewId);
    }

    [Theory]
    [InlineData('a', 3999, "")]
    [InlineData('a', 3997, "_")]
    [InlineData('é', 3999, "")]
    [InlineData('中', 3999, "")]
    public async Task A_q_whose_escaped_pattern_exceeds_the_limit_is_bad_request(char character, int length, string suffix)
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);
        var q = new string(character, length) + suffix;

        using var response = await GetAsync(host, $"{RecordsPath(WithRecords)}?q={Uri.EscapeDataString(q)}");

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("q", [QueryParameters.QTooLongMessage]));
        Assert.Empty(store.Calls);
    }

    // ---------------------------------------------------------------- body shape

    public static TheoryData<string, string> BodyCases() => new()
    {
        { "[]", RequestShape.BodyNotObjectMessage },
        { "\"x\"", RequestShape.BodyNotObjectMessage },
        { "1", RequestShape.BodyNotObjectMessage },
        { "null", RequestShape.BodyNotObjectMessage },
        { "{", JsonBodyReader.MalformedBodyMessage },
        { "", JsonBodyReader.MalformedBodyMessage },
        { """{"values":{},"values":{}}""", RequestShape.BodyDuplicateMemberMessage },
    };

    [Theory]
    [MemberData(nameof(BodyCases))]
    public async Task A_body_that_is_not_one_json_object_is_bad_request_with_the_key_body(string body, string message)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);

        using var response = await PostJsonAsync(host, RecordsPath(WithRecords), body);

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("body", [message]));
        AssertNoWrite(store, before);
    }

    public static TheoryData<string, string, string> MalformedUtf8Cases()
    {
        var name = TextFieldOf(FakeForms.WithRecords());
        var save = $$$"""{"values":{"{{{name}}}":"x"},"ignored":"a""";
        return new TheoryData<string, string, string>
        {
            { "create", save, """b"}""" },
            { "update", save, """b"}""" },
            { "search", $$$"""{"criteria":[{"field":"{{{name}}}","value":"x"}],"ignored":"a""", """b"}""" },
            { "field-event", $$$"""{"event":"FieldBefore","fieldName":"{{{name}}}","values":{},"ignored":"a""", """b"}""" },
            { "create", $$$"""{"values":{"{{{name}}}":"x"},"ignored":{"a""", """b":null}}""" },
            { "update", $$$"""{"values":{"{{{name}}}":"x"},"ignored":{"nested":"a""", """b"}}""" },
            { "search", $$$"""{"criteria":[{"field":"{{{name}}}","value":"x","ignored":"a""", """b"}]}""" },
        };
    }

    [Theory]
    [MemberData(nameof(MalformedUtf8Cases))]
    public async Task Malformed_UTF8_in_an_ignored_member_is_bad_request_before_dispatch(
        string endpoint, string prefix, string suffix)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);
        var viewId = WithRecords.ToString(CultureInfo.InvariantCulture);
        var (method, path) = Route(endpoint, viewId, ActiveRecord(store, WithRecords).GlobalRecordId);
        byte[] body = [.. Encoding.UTF8.GetBytes(prefix), 0xFF, .. Encoding.UTF8.GetBytes(suffix)];
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(ContractHttp.JsonMediaType);

        using var response = await ContractHttp.SendAsync(host.Client, method, path, content);

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("body", [JsonBodyReader.MalformedBodyMessage]));
        AssertNoWrite(store, before);
        Assert.Empty(store.Calls);
    }

    [Fact]
    public async Task A_well_formed_non_ASCII_extra_member_is_ignored()
    {
        await using var host = await StartAsync(new FakeDataStore());
        var name = TextFieldOf(FakeForms.WithRecords());

        using var response = await PostJsonAsync(
            host, RecordsPath(WithRecords), $$$"""{"values":{"{{{name}}}":"x"},"café":{"nested":"é"}}""");

        var json = await ReadJsonAsync(response, HttpStatusCode.Created);
        Assert.Equal("x", json.GetProperty("values").GetProperty(name).GetString());
    }

    public static TheoryData<string, string, string> ValuesCases()
    {
        var name = TextFieldOf(FakeForms.WithRecords());
        var data = new TheoryData<string, string, string>();
        foreach (var method in new[] { "POST", "PUT" })
        {
            data.Add(method, "{}", RequestShape.ValuesNotObjectMessage);
            data.Add(method, """{"values":[]}""", RequestShape.ValuesNotObjectMessage);
            data.Add(method, """{"values":1}""", RequestShape.ValuesNotObjectMessage);
            data.Add(method, """{"values":null}""", RequestShape.ValuesNotObjectMessage);
            data.Add(method, """{"values":"a"}""", RequestShape.ValuesNotObjectMessage);
            data.Add(method, """{"values":{"F":"1","F":"2"}}""", RequestShape.ValuesDuplicateMessage);
            data.Add(
                method,
                $$$"""{"values":{"{{{name}}}":"1","{{{name.ToUpperInvariant()}}}":"2"}}""",
                RequestShape.ValuesDuplicateMessage);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ValuesCases))]
    public async Task A_values_member_that_is_missing_not_an_object_or_names_a_field_twice_is_bad_request(
        string method, string body, string message)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);

        using var response = method == "POST"
            ? await PostJsonAsync(host, RecordsPath(WithRecords), body)
            : await PutJsonAsync(host, RecordPath(WithRecords, ActiveRecord(store, WithRecords).GlobalRecordId), body);

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("values", [message]));
        AssertNoWrite(store, before);
    }

    public static TheoryData<string> CriteriaShapeCases()
    {
        var field = TextFieldOf(FakeForms.Typed());
        return new TheoryData<string>
        {
            "{}",
            """{"criteria":{}}""",
            """{"criteria":[1]}""",
            """{"criteria":[{"field":"a","field":"b","value":null}]}""",
            """{"criteria":[{"value":"x"}]}""",
            """{"criteria":[{"field":1,"value":"x"}]}""",
            $$$"""{"criteria":[{"field":"{{{field}}}"}]}""",
            $$$"""{"criteria":[{"field":"{{{field}}}","value":5}]}""",
        };
    }

    [Theory]
    [MemberData(nameof(CriteriaShapeCases))]
    public async Task A_criteria_member_of_the_wrong_shape_is_bad_request_with_the_key_criteria(string body)
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);

        using var response = await PostJsonAsync(host, SearchPath(Typed), body);

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("criteria", [RequestShape.CriteriaMessage]));
        Assert.DoesNotContain(store.Calls, call => call.Method == nameof(IDataStore.SearchAsync));
    }

    [Theory]
    [InlineData("\"true\"")]
    [InlineData("1")]
    public async Task A_search_includeDeleted_that_is_not_a_boolean_is_bad_request(string includeDeleted)
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);
        var field = TextFieldOf(FakeForms.Typed());

        using var response = await PostJsonAsync(
            host,
            SearchPath(Typed),
            $$$"""{"criteria":[{"field":"{{{field}}}","value":"x"}],"includeDeleted":{{{includeDeleted}}}}""");

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, ("includeDeleted", [RequestShape.IncludeDeletedMessage]));
        Assert.DoesNotContain(store.Calls, call => call.Method == nameof(IDataStore.SearchAsync));
    }

    // ---------------------------------------------------------------- rejected read shapes do not write

    public static TheoryData<string, string?, string, string> RejectedReadShapeCases()
    {
        var field = TextFieldOf(FakeForms.Typed());
        var data = new TheoryData<string, string?, string, string>
        {
            { $"{RecordsPath(WithRecords)}?q={Uri.EscapeDataString(new string('%', 2000))}", null, "q", QueryParameters.QTooLongMessage },
            { SearchPath(Typed), $$$"""{"criteria":[{"field":"{{{field}}}","value":[]}]}""", "criteria", RequestShape.CriteriaMessage },
            {
                SearchPath(Typed),
                $$$"""{"criteria":[{"field":"{{{field}}}","value":"x"}],"includeDeleted":null}""",
                "includeDeleted",
                RequestShape.IncludeDeletedMessage
            },
        };
        foreach (var route in IncludeDeletedRoutes)
        {
            data.Add($"{RecordsPath(WithRecords)}{route}?includeDeleted=off", null, "includeDeleted", QueryParameters.IncludeDeletedMessage);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RejectedReadShapeCases))]
    public async Task A_malformed_list_count_navigation_or_search_request_is_bad_request_and_writes_nothing(
        string path, string? body, string key, string message)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);

        using var response = body is null ? await GetAsync(host, path) : await PostJsonAsync(host, path, body);

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        ProblemAssert.AssertErrors(problem, (key, [message]));
        AssertNoWrite(store, before);
    }

    // ---------------------------------------------------------------- field-event member shape

    public static TheoryData<string, string[]> FieldEventShapeCases()
    {
        var field = TextFieldOf(FakeForms.Typed());
        var fieldName = $"\"fieldName\":\"{field}\"";
        const string Values = "\"values\":{}";
        const string Event = "\"event\":\"FieldBefore\"";
        return new TheoryData<string, string[]>
        {
            { $"{{{fieldName},{Values}}}", ["event"] },
            { $"{{\"event\":1,{fieldName},{Values}}}", ["event"] },
            { $"{{\"event\":\"fieldbefore\",{fieldName},{Values}}}", ["event"] },
            { $"{{\"event\":\"FieldChange\",{fieldName},{Values}}}", ["event"] },
            { $"{{\"event\":\"ViewBefore\",{fieldName},{Values}}}", ["event"] },
            { $"{{{Event},{Values}}}", ["fieldName"] },
            { $"{{{Event},\"fieldName\":5,{Values}}}", ["fieldName"] },
            { $"{{{Event},\"fieldName\":null,{Values}}}", ["fieldName"] },
            { $"{{{Event},{fieldName}}}", ["values"] },
            { $"{{{Event},{fieldName},\"values\":[]}}", ["values"] },
            { """{"values":{}}""", ["event", "fieldName"] },
            { """{"values":[],"fieldName":5,"event":null}""", ["event", "fieldName", "values"] },
        };
    }

    [Theory]
    [MemberData(nameof(FieldEventShapeCases))]
    public async Task A_field_event_reports_every_malformed_member_as_bad_request_in_contract_order(string body, string[] keys)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(store, interpreter);

        using var response = await PostJsonAsync(host, FieldEventPath(Typed), body);

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        var errors = keys.Select(key => (key, new[]
        {
            key switch
            {
                "event" => RequestShape.EventMessage,
                "fieldName" => RequestShape.FieldNameMessage,
                "values" => RequestShape.ValuesNotObjectMessage,
                _ => throw new ArgumentOutOfRangeException(nameof(keys), key, "Unknown field-event member."),
            },
        }));
        ProblemAssert.AssertErrors(problem, errors.ToArray());
        AssertFieldEventNotRun(store, interpreter);
        AssertNoWrite(store, before);
    }

    // ---------------------------------------------------------------- field-event values

    [Fact]
    public async Task Mistyped_field_event_values_report_one_bad_request_message_per_field_in_stored_casing()
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(store, interpreter);
        var form = FakeForms.Typed();
        (FieldDef Field, object? Value)[] invalidValues =
        [
            (FieldOf(form, FieldType.Number), "not a number"),
            (FieldOf(form, FieldType.Text), new { nested = true }),
            (FieldOf(form, FieldType.Multiline), Array.Empty<int>()),
        ];
        var values = invalidValues.ToDictionary(entry => entry.Field.Name.ToLowerInvariant(), entry => entry.Value);

        using var response = await PostFieldEventValuesAsync(host, TextFieldOf(form), values);

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.BadRequest);
        var messages = invalidValues.Select(entry => FieldEventContractTests.TypeMessage(entry.Field)).ToArray();
        ProblemAssert.AssertErrors(problem, ("values", messages));
        AssertFieldEventNotRun(store, interpreter);
        AssertNoWrite(store, before);
    }

    [Fact]
    public async Task An_unknown_field_event_value_name_is_unknown_field_echoed_as_supplied()
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(store, interpreter);

        using var response = await PostFieldEventValuesAsync(
            host, TextFieldOf(FakeForms.Typed()), new Dictionary<string, object?> { [UnknownName] = "x" });

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.UnknownField);
        ProblemAssert.AssertErrors(problem, (UnknownName, ["Unknown field."]));
        AssertFieldEventNotRun(store, interpreter);
        AssertNoWrite(store, before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Field_event_values_drop_non_data_and_complete_omitted_data_fields(bool includeIgnoredValues)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        var interpreter = new RecordingInterpreter();
        await using var host = await StartAsync(store, interpreter);
        var form = FakeForms.Typed();
        var text = TextFieldOf(form);
        const string SuppliedText = "abc";
        var values = new Dictionary<string, object?> { [text.ToLowerInvariant()] = SuppliedText };
        if (includeIgnoredValues)
        {
            // These tokens would be type errors if the service tried to decode them as data fields.
            values[FieldOf(form, FieldType.Label).Name] = 5;
            values[FieldOf(form, FieldType.Group).Name] = new[] { 1, 2 };
            values[FieldOf(form, FieldType.Unsupported).Name] = new { nested = true };
            values["RecStatus"] = "x";
            values[FieldOf(form, FieldType.Checkbox).Name] = null;
        }

        using var response = await PostFieldEventValuesAsync(host, text, values);

        var json = await ReadJsonAsync(response, HttpStatusCode.OK);
        AssertMembers(json, "enabled", "disabled", "cleared", "assigned", "dialogs", "diagnostics");
        var expected = FieldEventContractTests.TypedDataFields().Select(field => new KeyValuePair<string, object?>(
            field.Name,
            field.Name == text ? SuppliedText : field.FieldType == FieldType.Checkbox ? false : null));
        Assert.Equal(expected, Assert.Single(interpreter.Calls).Values);
        AssertNoWrite(store, before);
    }

    private static Task<ApiHost> StartAsync(FakeDataStore store, RecordingInterpreter interpreter) =>
        ApiHost.StartAsync(new ApiHostOptions { DataStore = store, Interpreter = interpreter });

    private static Task<HttpResponseMessage> PostFieldEventValuesAsync(
        ApiHost host, string fieldName, IReadOnlyDictionary<string, object?> values) =>
        PostJsonAsync(host, FieldEventPath(Typed), JsonSerializer.Serialize(new { @event = "FieldBefore", fieldName, values }));

    private static void AssertFieldEventNotRun(FakeDataStore store, RecordingInterpreter interpreter)
    {
        Assert.DoesNotContain(store.Calls, call => call.Method == nameof(IDataStore.GetCheckCodeAsync));
        Assert.Empty(interpreter.Calls);
    }

    // ---------------------------------------------------------------- field and record codes

    private const string UnknownName = "NoSuchFIELD";

    [Theory]
    [InlineData("values")]
    [InlineData("criteria")]
    [InlineData("fieldName")]
    public async Task A_name_that_is_not_on_the_form_is_unknown_field_echoed_as_supplied(string member)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);

        using var response = member switch
        {
            "values" => await PostJsonAsync(host, RecordsPath(Typed), $$$"""{"values":{"{{{UnknownName}}}":"x"}}"""),
            "criteria" => await PostJsonAsync(
                host, SearchPath(Typed), $$$"""{"criteria":[{"field":"{{{UnknownName}}}","value":"x"}]}"""),
            _ => await PostJsonAsync(
                host, FieldEventPath(Typed), $$$"""{"event":"FieldBefore","fieldName":"{{{UnknownName}}}","values":{}}"""),
        };

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.UnknownField);
        ProblemAssert.AssertErrors(problem, (UnknownName, ["Unknown field."]));
        AssertNoWrite(store, before);
        Assert.DoesNotContain(store.Calls, call => call.Method == nameof(IDataStore.SearchAsync));
    }

    public static TheoryData<string> UnsupportedCriterionNames()
    {
        var typed = FakeForms.Typed();
        return new TheoryData<string>
        {
            FieldOf(typed, FieldType.Label).Name,
            FieldOf(typed, FieldType.Group).Name,
            FieldOf(typed, FieldType.Unsupported).Name,
            FormIndex.SystemNames[0],
        };
    }

    [Theory]
    [MemberData(nameof(UnsupportedCriterionNames))]
    public async Task A_criterion_on_a_label_group_unsupported_or_system_field_is_unsupported_field_in_stored_casing(
        string storedName)
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);
        var supplied = storedName.ToUpperInvariant();
        Assert.NotEqual(storedName, supplied);

        using var response = await PostJsonAsync(
            host, SearchPath(Typed), $$$"""{"criteria":[{"field":"{{{supplied}}}","value":"x"}]}""");

        var problem = await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status400BadRequest, ProblemCodes.UnsupportedField);
        ProblemAssert.AssertErrors(problem, (storedName, ["The field type is not supported here."]));
        Assert.DoesNotContain(store.Calls, call => call.Method == nameof(IDataStore.SearchAsync));
    }

    [Fact]
    public async Task A_value_of_the_wrong_json_type_is_validation_failed_keyed_by_the_stored_name()
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);
        var number = FieldOf(FakeForms.Typed(), FieldType.Number).Name;
        var supplied = number.ToLowerInvariant();
        Assert.NotEqual(number, supplied);

        using var response = await PostJsonAsync(host, RecordsPath(Typed), $$$"""{"values":{"{{{supplied}}}":"x"}}""");

        var problem = await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status400BadRequest, ProblemCodes.ValidationFailed);
        ProblemAssert.AssertErrors(problem, (number, ["Please enter a valid number."]));
        AssertNoWrite(store, before);
    }

    public static TheoryData<string> EmptyRecordBodies()
    {
        // Null for every data field, and "" where the field type reads "" as empty (the text family and dates);
        // "" in a number, option or checkbox field would be a type failure instead.
        var emptyValues = new FormIndex(FakeForms.Typed().Definition).DataFields
            .Select(field => field.FieldType is FieldType.Number or FieldType.Option or FieldType.Checkbox
                ? $"\"{field.Name}\":null"
                : $"\"{field.Name}\":\"\"");
        return new TheoryData<string>
        {
            """{"values":{}}""",
            $"{{\"values\":{{{string.Join(',', emptyValues)}}}}}",
        };
    }

    [Theory]
    [MemberData(nameof(EmptyRecordBodies))]
    public async Task A_new_record_whose_values_are_all_empty_is_empty_record_without_errors(string body)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);

        using var response = await PostJsonAsync(host, RecordsPath(Typed), body);

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, ProblemCodes.EmptyRecord);
        AssertNoWrite(store, before);
    }

    public static TheoryData<string, string, string> InvalidCriteriaCases()
    {
        var typed = FakeForms.Typed();
        var text = TextFieldOf(typed);
        var data = new TheoryData<string, string, string>
        {
            { """{"criteria":[]}""", SearchCriteriaValidator.CriteriaKey, ValidationMessages.CriteriaRequired },
            {
                $$$"""{"criteria":[{"field":"{{{text}}}","value":"a"},{"field":"{{{text.ToLowerInvariant()}}}","value":"b"}]}""",
                text,
                ValidationMessages.CriteriaDuplicate
            },
        };

        foreach (var (type, operand, message) in new (FieldType, string, string)[]
        {
            (FieldType.Number, "abc", "Enter a number."),
            (FieldType.Option, "40000", "Enter a whole number from -32768 to 32767."),
            (FieldType.Date, "01/02/2020", "Enter a date as YYYY-MM-DD."),
            (FieldType.Checkbox, "yes", "Enter true or false."),
        })
        {
            var name = FieldOf(typed, type).Name;
            data.Add($$$"""{"criteria":[{"field":"{{{name}}}","value":"{{{operand}}}"}]}""", name, message);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(InvalidCriteriaCases))]
    public async Task An_empty_duplicate_or_unparseable_criteria_list_is_invalid_criteria(string body, string key, string message)
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);

        using var response = await PostJsonAsync(host, SearchPath(Typed), body);

        var problem = await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status400BadRequest, ProblemCodes.InvalidCriteria);
        ProblemAssert.AssertErrors(problem, (key, [message]));
        Assert.DoesNotContain(store.Calls, call => call.Method == nameof(IDataStore.SearchAsync));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task An_unknown_record_id_is_record_not_found(string method)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);
        var id = Guid.NewGuid().ToString();
        var path = RecordPath(WithRecords, id);

        using var response = method switch
        {
            "GET" => await GetAsync(host, path),
            "PUT" => await PutJsonAsync(host, path, """{"values":{}}"""),
            _ => await ContractHttp.SendAsync(host.Client, HttpMethod.Delete, path),
        };

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, ProblemCodes.RecordNotFound);
        if (method == "DELETE")
        {
            // The soft delete itself reports the absent row; it wrote nothing.
            AssertSingleSoftDelete(store, WithRecords, id);
            Assert.Equal(before, SnapshotAll(store));
        }
        else
        {
            AssertNoWrite(store, before);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_position_below_one_or_above_the_count_is_position_out_of_range(bool includeDeleted)
    {
        await using var host = await StartAsync(new FakeDataStore());
        var flag = includeDeleted ? "true" : "false";

        using var countResponse = await GetAsync(host, $"{RecordsPath(WithRecords)}/count?includeDeleted={flag}");
        var count = (await ReadJsonAsync(countResponse, HttpStatusCode.OK)).GetProperty("count").GetInt32();
        Assert.True(count > 0, "Form 904 must hold records for this case.");

        foreach (var position in new[] { 0, count + 1 })
        {
            using var response = await GetAsync(
                host, $"{RecordsPath(WithRecords)}/at/{position}?includeDeleted={flag}");
            await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, ProblemCodes.PositionOutOfRange);
        }

        using var last = await GetAsync(host, $"{RecordsPath(WithRecords)}/at/{count}?includeDeleted={flag}");
        await ReadJsonAsync(last, HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_update_of_a_deleted_record_is_record_deleted_and_writes_nothing()
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);
        var deleted = DeletedRecord(store, WithRecords);
        var name = TextFieldOf(FakeForms.WithRecords());

        using var response = await PutJsonAsync(
            host, RecordPath(WithRecords, deleted.GlobalRecordId), $$$"""{"values":{"{{{name}}}":"x"}}""");

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status409Conflict, ProblemCodes.RecordDeleted);
        AssertNoWrite(store, before);
    }

    [Fact]
    public async Task A_delete_of_an_already_deleted_record_is_no_content_and_changes_nothing()
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);
        var deleted = DeletedRecord(store, WithRecords);

        using var response = await ContractHttp.SendAsync(
            host.Client, HttpMethod.Delete, RecordPath(WithRecords, deleted.GlobalRecordId));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        var after = store.Records(WithRecords).Single(record => record.GlobalRecordId == deleted.GlobalRecordId);
        Assert.Equal(0, after.RecStatus);
        Assert.Equal(before, SnapshotAll(store));
    }

    // ---------------------------------------------------------------- denied record writes

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("delete")]
    public async Task A_write_without_its_required_permission_is_permission_denied_and_writes_nothing(string kind)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        var permissions = new FakeFormPermissions(AllViewIds)
        {
            CanInsert = kind != "create",
            CanUpdate = kind == "create",
        };
        await using var host = await StartAsync(store, permissions);

        using var response = await SendValidAsync(host, store, kind);

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status403Forbidden, ProblemCodes.PermissionDenied);
        AssertNoWrite(store, before);
    }

    private static Task<ApiHost> StartAsync(FakeDataStore store, FakeFormPermissions permissions) =>
        ApiHost.StartAsync(new ApiHostOptions { DataStore = store, Permissions = permissions });

    // ---------------------------------------------------------------- 415 and 413 on the four body endpoints

    private static readonly string[] BodyEndpoints = ["create", "update", "search", "field-event"];

    public static TheoryData<string, string> UnsupportedMediaTypeCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var endpoint in BodyEndpoints)
        {
            data.Add(endpoint, ContractHttp.TextMediaType);
            data.Add(endpoint, "application/xml");
        }

        return data;
    }

    public static TheoryData<string, bool> BodySizeCases()
    {
        var data = new TheoryData<string, bool>();
        foreach (var endpoint in BodyEndpoints)
        {
            data.Add(endpoint, false);
            data.Add(endpoint, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(UnsupportedMediaTypeCases))]
    public async Task A_body_that_is_not_application_json_is_unsupported_media_type(string endpoint, string mediaType)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);
        var (method, path, json) = BodyEndpoint(endpoint, store);
        var content = mediaType == ContractHttp.TextMediaType
            ? ContractHttp.Text(json)
            : new StringContent(json, Encoding.UTF8, mediaType);

        using var response = await ContractHttp.SendAsync(host.Client, method, path, content);

        await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status415UnsupportedMediaType, ProblemCodes.UnsupportedMediaType);
        AssertNoWrite(store, before);
    }

    [Theory]
    [MemberData(nameof(BodySizeCases))]
    public async Task A_body_over_one_megabyte_is_payload_too_large_whether_declared_or_streamed(string endpoint, bool chunked)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);
        var (method, path, json) = BodyEndpoint(endpoint, store);

        var response = await SendSizedBodyAsync(
            host, method, path, Padded(json, ApiApplication.MaxRequestBodyBytes + 1), chunked);

        ProblemAssert.AssertProblem(
            response.Status,
            response.ContentType,
            response.Headers,
            response.Body,
            StatusCodes.Status413PayloadTooLarge,
            ProblemCodes.PayloadTooLarge);
        AssertNoWrite(store, before);
    }

    [Theory]
    [MemberData(nameof(BodySizeCases))]
    public async Task A_body_of_exactly_one_megabyte_is_read_and_judged_on_its_content(string endpoint, bool chunked)
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);
        var (method, path, json) = BodyEndpoint(endpoint, store);

        var response = await SendSizedBodyAsync(
            host, method, path, Padded(json, ApiApplication.MaxRequestBodyBytes), chunked);

        Assert.NotEqual(StatusCodes.Status413PayloadTooLarge, response.Status);

        // Each base object is valid JSON, so the outcome is the one its content decides: proof that the whole body
        // was read and parsed rather than cut off.
        switch (endpoint)
        {
            case "create":
                ProblemAssert.AssertProblem(
                    response.Status, response.ContentType, response.Headers, response.Body,
                    StatusCodes.Status400BadRequest, ProblemCodes.EmptyRecord);
                break;
            case "search":
                ProblemAssert.AssertProblem(
                    response.Status, response.ContentType, response.Headers, response.Body,
                    StatusCodes.Status400BadRequest, ProblemCodes.InvalidCriteria);
                break;
            default:
                Assert.True(
                    response.Status == StatusCodes.Status200OK,
                    $"Expected 200 for {endpoint} but got {response.Status}. Body: {response.Body}");
                break;
        }
    }

    // Method, path and a body object that is valid JSON for the endpoint, so only the content type or size decides.
    private static (HttpMethod Method, string Path, string Json) BodyEndpoint(string endpoint, FakeDataStore store) =>
        endpoint switch
        {
            "create" => (HttpMethod.Post, RecordsPath(Typed), """{"values":{}}"""),
            "update" => (
                HttpMethod.Put,
                RecordPath(WithRecords, ActiveRecord(store, WithRecords).GlobalRecordId),
                """{"values":{}}"""),
            "search" => (HttpMethod.Post, SearchPath(Typed), """{"criteria":[]}"""),
            "field-event" => (
                HttpMethod.Post,
                FieldEventPath(Typed),
                $$$"""{"event":"FieldBefore","fieldName":"{{{TextFieldOf(FakeForms.Typed())}}}","values":{}}"""),
            _ => throw new ArgumentOutOfRangeException(nameof(endpoint), endpoint, "Unknown body endpoint."),
        };

    // The JSON object padded with trailing spaces, which JSON allows, to exactly size bytes of UTF-8.
    private static byte[] Padded(string json, long size)
    {
        var text = Encoding.UTF8.GetBytes(json);
        if (text.Length > size)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "The JSON text is longer than the body size.");
        }

        var body = new byte[size];
        text.CopyTo(body, 0);
        body.AsSpan(text.Length).Fill((byte)' ');
        return body;
    }

    // Sends the body with a declared Content-Length, or chunked with none. The server may answer and close before
    // the upload ends, which faults HttpClient's send; the request is then repeated over a raw socket, which reads
    // the response the server wrote.
    private static async Task<RawResponse> SendSizedBodyAsync(
        ApiHost host, HttpMethod method, string path, byte[] body, bool chunked)
    {
        try
        {
            using var request = new HttpRequestMessage(method, path);
            HttpContent content = chunked ? new StreamContent(new ForwardOnlyStream(body)) : new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue(ContractHttp.JsonMediaType);
            if (chunked)
            {
                content.Headers.ContentLength = null;
                request.Headers.TransferEncodingChunked = true;
            }

            request.Content = content;
            using var response = await host.Client.SendAsync(request, HttpCompletionOption.ResponseContentRead);
            var headers = ProblemAssert.CollectHeaders(response);
            return new RawResponse(
                (int)response.StatusCode,
                headers.GetValueOrDefault("Content-Type"),
                headers,
                await response.Content.ReadAsStringAsync());
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException)
        {
            return await RawHttp.SendAsync(host.BaseAddress, method, path, body, chunked);
        }
    }

    private sealed record RawResponse(
        int Status,
        string? ContentType,
        IReadOnlyDictionary<string, string> Headers,
        string Body);

    // A read-only stream with no length, so StreamContent cannot declare one and the body goes chunked.
    private sealed class ForwardOnlyStream(byte[] data) : Stream
    {
        private int position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, data.Length - position);
            data.AsSpan(position, count).CopyTo(buffer);
            position += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            cancellationToken.IsCancellationRequested
                ? ValueTask.FromCanceled<int>(cancellationToken)
                : ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        // Nothing is ever buffered for writing.
        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // One HTTP/1.1 exchange over a socket. It stops uploading as soon as response bytes arrive, swallows write
    // failures once the server has closed, and parses the response that was written before the close.
    private static class RawHttp
    {
        private const int PieceSize = 64 * 1024;

        private static readonly TimeSpan EarlyResponseWait = TimeSpan.FromSeconds(5);

        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        public static async Task<RawResponse> SendAsync(Uri baseAddress, HttpMethod method, string path, byte[] body, bool chunked)
        {
            using var client = new TcpClient();
            using (var connectDeadline = new CancellationTokenSource(Timeout))
            {
                await client.ConnectAsync(baseAddress.Host, baseAddress.Port, connectDeadline.Token);
            }

            var stream = client.GetStream();
            var framing = chunked
                ? "Transfer-Encoding: chunked"
                : "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture);
            var head = new StringBuilder()
                .Append(method.Method).Append(' ').Append(path).Append(" HTTP/1.1\r\n")
                .Append("Host: ").Append(baseAddress.Authority).Append("\r\n")
                .Append("Content-Type: ").Append(ContractHttp.JsonMediaType).Append("\r\n")
                .Append(framing).Append("\r\n")
                .Append("Connection: close\r\n\r\n")
                .ToString();

            using (var sendDeadline = new CancellationTokenSource(Timeout))
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), sendDeadline.Token);
                if (!chunked)
                {
                    // A declared length over the limit is answered before any body byte is read.
                    var waited = System.Diagnostics.Stopwatch.StartNew();
                    while (!stream.DataAvailable && waited.Elapsed < EarlyResponseWait)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(20), sendDeadline.Token);
                    }
                }

                await SendBodyAsync(stream, body, chunked, sendDeadline.Token);
            }

            return await ReadResponseAsync(stream);
        }

        private static async Task SendBodyAsync(NetworkStream stream, byte[] body, bool chunked, CancellationToken ct)
        {
            for (var offset = 0; offset < body.Length; offset += PieceSize)
            {
                if (stream.DataAvailable)
                {
                    return;
                }

                var length = Math.Min(PieceSize, body.Length - offset);
                ReadOnlyMemory<byte> piece = chunked ? Chunk(body, offset, length) : body.AsMemory(offset, length);
                if (!await TryWriteAsync(stream, piece, ct))
                {
                    return;
                }
            }

            if (chunked && !stream.DataAvailable)
            {
                await TryWriteAsync(stream, "0\r\n\r\n"u8.ToArray(), ct);
            }
        }

        private static byte[] Chunk(byte[] body, int offset, int length)
        {
            var size = Encoding.ASCII.GetBytes(length.ToString("X", CultureInfo.InvariantCulture) + "\r\n");
            var framed = new byte[size.Length + length + 2];
            size.CopyTo(framed, 0);
            Array.Copy(body, offset, framed, size.Length, length);
            framed[^2] = (byte)'\r';
            framed[^1] = (byte)'\n';
            return framed;
        }

        private static async Task<bool> TryWriteAsync(NetworkStream stream, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            try
            {
                await stream.WriteAsync(data, ct);
                return true;
            }
            catch (Exception exception) when (exception is IOException or SocketException)
            {
                // The server has answered and closed; the response is already in the receive buffer.
                return false;
            }
        }

        private static async Task<RawResponse> ReadResponseAsync(NetworkStream stream)
        {
            using var deadline = new CancellationTokenSource(Timeout);
            using var received = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, deadline.Token);
                }
                catch (IOException)
                {
                    // A reset after the response was written ends the exchange as a close does.
                    read = 0;
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    throw new TimeoutException($"No complete HTTP response arrived within {Timeout.TotalSeconds:0} s.");
                }

                if (read == 0)
                {
                    return Parse(received.ToArray(), closed: true)
                        ?? throw new InvalidOperationException(
                            $"The connection closed after {received.Length} bytes, before a complete HTTP response.");
                }

                received.Write(buffer, 0, read);
                if (Parse(received.ToArray(), closed: false) is { } response)
                {
                    return response;
                }
            }
        }

        // Null while the response is incomplete.
        private static RawResponse? Parse(byte[] data, bool closed)
        {
            var headEnd = data.AsSpan().IndexOf("\r\n\r\n"u8);
            if (headEnd < 0)
            {
                return null;
            }

            var lines = Encoding.ASCII.GetString(data, 0, headEnd).Split("\r\n");
            var status = int.Parse(lines[0].Split(' ', 3)[1], NumberStyles.None, CultureInfo.InvariantCulture);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                var name = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                headers[name] = headers.TryGetValue(name, out var earlier) ? earlier + ", " + value : value;
            }

            var rest = data.AsSpan(headEnd + 4);
            byte[]? body;
            if (headers.TryGetValue("Transfer-Encoding", out var encoding)
                && encoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                body = Dechunk(rest);
            }
            else if (headers.TryGetValue("Content-Length", out var declared))
            {
                var length = int.Parse(declared, NumberStyles.None, CultureInfo.InvariantCulture);
                body = rest.Length >= length ? rest[..length].ToArray() : null;
            }
            else
            {
                body = closed ? rest.ToArray() : null;
            }

            return body is null
                ? null
                : new RawResponse(status, headers.GetValueOrDefault("Content-Type"), headers, Encoding.UTF8.GetString(body));
        }

        // Null until the final zero-size chunk has arrived; trailer fields are ignored.
        private static byte[]? Dechunk(ReadOnlySpan<byte> data)
        {
            using var output = new MemoryStream();
            var position = 0;
            while (true)
            {
                var lineEnd = data[position..].IndexOf("\r\n"u8);
                if (lineEnd < 0)
                {
                    return null;
                }

                var sizeText = Encoding.ASCII.GetString(data.Slice(position, lineEnd));
                var extension = sizeText.IndexOf(';', StringComparison.Ordinal);
                var size = int.Parse(
                    extension < 0 ? sizeText.Trim() : sizeText[..extension].Trim(),
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture);
                position += lineEnd + 2;
                if (size == 0)
                {
                    return output.ToArray();
                }

                if (data.Length < position + size + 2)
                {
                    return null;
                }

                output.Write(data.Slice(position, size));
                position += size + 2;
            }
        }
    }

    // ---------------------------------------------------------------- unmatched routes and methods

    [Theory]
    [InlineData("/api/nope")]
    [InlineData("/openapi/nope")]
    [InlineData("/api/forms/903/records/at/1/extra")]
    public async Task A_path_no_endpoint_matches_is_not_found(string path)
    {
        await using var host = await StartAsync(new FakeDataStore());

        using var response = await GetAsync(host, path);

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, ProblemCodes.NotFound);
    }

    [Theory]
    [InlineData("DELETE", "/api/forms")]
    [InlineData("PATCH", "record")]
    public async Task A_known_path_called_with_another_method_is_method_not_allowed(string method, string path)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);
        var target = path == "record" ? RecordPath(WithRecords, ActiveRecord(store, WithRecords).GlobalRecordId) : path;

        using var response = await ContractHttp.SendAsync(host.Client, new HttpMethod(method), target);

        await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status405MethodNotAllowed, ProblemCodes.MethodNotAllowed);
        AssertNoWrite(store, before);
    }

    // ---------------------------------------------------------------- store failures: 500, 503 and the unconfirmed commit

    public static TheoryData<string, string> UnexpectedFailureCases() => new()
    {
        { "forms", nameof(IDataStore.ListFormsAsync) },
        { "get", nameof(IDataStore.GetRecordAsync) },
        { "create", nameof(IDataStore.CreateRecordAsync) },
    };

    // Each request kind with the store member whose failure it surfaces.
    public static TheoryData<string, string> UnavailableCases() => new()
    {
        { "forms", nameof(IDataStore.ListFormsAsync) },
        { "list", nameof(IDataStore.ListRecordsAsync) },
        { "count", nameof(IDataStore.CountRecordsAsync) },
        { "at", nameof(IDataStore.GetRecordAtAsync) },
        { "get", nameof(IDataStore.GetRecordAsync) },
        { "search", nameof(IDataStore.SearchAsync) },
        { "create", nameof(IDataStore.CreateRecordAsync) },
        { "update", nameof(IDataStore.UpdateRecordAsync) },
        { "delete", nameof(IDataStore.SoftDeleteRecordAsync) },
    };

    public static TheoryData<string, string> UnconfirmedCommitCases() => new()
    {
        { "create", nameof(IDataStore.CreateRecordAsync) },
        { "update", nameof(IDataStore.UpdateRecordAsync) },
        { "delete", nameof(IDataStore.SoftDeleteRecordAsync) },
    };

    [Theory]
    [MemberData(nameof(UnexpectedFailureCases))]
    public async Task An_unexpected_store_exception_is_internal_error(string kind, string member)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        store.FailWith(name => name == member ? new InvalidOperationException("unexpected") : null);
        await using var host = await StartAsync(store);

        using var response = await SendValidAsync(host, store, kind);

        await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status500InternalServerError, ProblemCodes.InternalError);
        AssertFailedCallWroteNothing(store, member, before);
    }

    [Theory]
    [MemberData(nameof(UnavailableCases))]
    public async Task An_unavailable_store_is_database_unavailable_without_save_outcome(string kind, string member)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        store.FailWith(name => name == member ? FakeFailures.Unavailable(outcomeUnknown: false) : null);
        await using var host = await StartAsync(store);

        using var response = await SendValidAsync(host, store, kind);

        // ProblemAssert requires Save-Outcome and Retry-After to be absent unless the outcome is unknown.
        await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status503ServiceUnavailable, ProblemCodes.DatabaseUnavailable);
        AssertFailedCallWroteNothing(store, member, before);
    }

    [Theory]
    [MemberData(nameof(UnconfirmedCommitCases))]
    public async Task An_unconfirmed_commit_is_database_unavailable_with_save_outcome_unknown(string kind, string member)
    {
        var store = new FakeDataStore();
        store.FailWith(name => name == member ? FakeFailures.Unavailable(outcomeUnknown: true) : null);
        await using var host = await StartAsync(store);

        using var response = await SendValidAsync(host, store, kind);

        await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status503ServiceUnavailable, ProblemCodes.DatabaseUnavailable, outcomeUnknown: true);
        Assert.Contains(store.Calls, call => call.Method == member);
    }

    // A request of each kind that succeeds against an unfailed store, on form 904 and its first active record.
    private static Task<HttpResponseMessage> SendValidAsync(ApiHost host, FakeDataStore store, string kind)
    {
        var name = TextFieldOf(FakeForms.WithRecords());
        string? body = kind switch
        {
            "create" or "update" => $$$"""{"values":{"{{{name}}}":"x"}}""",
            "search" => $$$"""{"criteria":[{"field":"{{{name}}}","value":"x"}]}""",
            _ => null,
        };
        var viewId = WithRecords.ToString(CultureInfo.InvariantCulture);
        return SendAsync(host, kind, viewId, ActiveRecord(store, WithRecords).GlobalRecordId, body);
    }

    // The failing member was reached, and the injected failure left every record as it was; a failing write is
    // the only write call.
    private static void AssertFailedCallWroteNothing(FakeDataStore store, string member, string before)
    {
        Assert.Contains(store.Calls, call => call.Method == member);
        Assert.All(store.WriteCalls, call => Assert.Equal(member, call.Method));
        Assert.True(store.WriteCalls.Count <= 1, "More than one write was attempted.");
        Assert.Equal(before, SnapshotAll(store));
    }

    // ---------------------------------------------------------------- health: the plain JSON exception

    [Theory]
    [InlineData(false, HttpStatusCode.OK, """{"status":"healthy"}""")]
    [InlineData(true, HttpStatusCode.ServiceUnavailable, """{"status":"unhealthy"}""")]
    public async Task Health_returns_only_plain_json_status_even_when_ping_fails(
        bool pingFails, HttpStatusCode expectedStatus, string expectedBody)
    {
        var store = new FakeDataStore { PingFails = pingFails };
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);

        using var response = await GetAsync(host, "/health");

        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal(ContractHttp.JsonMediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(expectedBody, await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain("Retry-After", ProblemAssert.CollectHeaders(response).Keys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(nameof(IDataStore.PingAsync), Assert.Single(store.Calls).Method);
        AssertNoWrite(store, before);
    }

    // ---------------------------------------------------------------- the empty form

    [Fact]
    public async Task Any_position_on_an_empty_form_is_position_out_of_range()
    {
        await using var host = await StartAsync(new FakeDataStore());

        using var response = await GetAsync(host, $"{RecordsPath(Empty)}/at/1");

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, ProblemCodes.PositionOutOfRange);
    }

    [Fact]
    public async Task The_count_of_an_empty_form_is_zero()
    {
        await using var host = await StartAsync(new FakeDataStore());

        using var response = await GetAsync(host, $"{RecordsPath(Empty)}/count");

        var json = await ReadJsonAsync(response, HttpStatusCode.OK);
        AssertMembers(json, "count");
        Assert.Equal(0, json.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task The_list_of_an_empty_form_is_an_empty_first_page()
    {
        await using var host = await StartAsync(new FakeDataStore());

        using var response = await GetAsync(host, RecordsPath(Empty));

        var json = await ReadJsonAsync(response, HttpStatusCode.OK);
        AssertMembers(json, "items", "total", "page", "pageSize");
        Assert.Equal(JsonValueKind.Array, json.GetProperty("items").ValueKind);
        Assert.Equal(0, json.GetProperty("items").GetArrayLength());
        Assert.Equal(0, json.GetProperty("total").GetInt32());
        Assert.Equal(1, json.GetProperty("page").GetInt32());
        Assert.Equal(50, json.GetProperty("pageSize").GetInt32());
    }

    [Fact]
    public async Task A_search_of_an_empty_form_finds_nothing_without_error()
    {
        await using var host = await StartAsync(new FakeDataStore());
        var field = TextFieldOf(FakeForms.Empty());

        using var response = await PostJsonAsync(
            host, SearchPath(Empty), $$$"""{"criteria":[{"field":"{{{field}}}","value":"x"}]}""");

        var json = await ReadJsonAsync(response, HttpStatusCode.OK);
        AssertMembers(json, "items", "total", "truncated");
        Assert.Equal(0, json.GetProperty("items").GetArrayLength());
        Assert.Equal(0, json.GetProperty("total").GetInt32());
        Assert.False(json.GetProperty("truncated").GetBoolean());
    }

    // ---------------------------------------------------------------- shared helpers

    private static Task<ApiHost> StartAsync(FakeDataStore store) =>
        ApiHost.StartAsync(new ApiHostOptions { DataStore = store });

    // Every request kind the contract covers, by route family; viewId and recordId are path text as given.
    private static (HttpMethod Method, string Path) Route(string kind, string viewId, string recordId)
    {
        var form = $"/api/forms/{viewId}";
        var record = $"{form}/records/{Uri.EscapeDataString(recordId)}";
        return kind switch
        {
            "forms" => (HttpMethod.Get, "/api/forms"),
            "form" => (HttpMethod.Get, form),
            "list" => (HttpMethod.Get, $"{form}/records"),
            "count" => (HttpMethod.Get, $"{form}/records/count"),
            "at" => (HttpMethod.Get, $"{form}/records/at/1"),
            "get" => (HttpMethod.Get, record),
            "create" => (HttpMethod.Post, $"{form}/records"),
            "update" => (HttpMethod.Put, record),
            "delete" => (HttpMethod.Delete, record),
            "search" => (HttpMethod.Post, $"{form}/records/search"),
            "field-event" => (HttpMethod.Post, $"{form}/checkcode/field-event"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown request kind."),
        };
    }

    private static Task<HttpResponseMessage> SendAsync(ApiHost host, string kind, string viewId, string recordId, string? body)
    {
        var (method, path) = Route(kind, viewId, recordId);
        return ContractHttp.SendAsync(host.Client, method, path, body is null ? null : ContractHttp.Json(body));
    }

    private static Task<HttpResponseMessage> GetAsync(ApiHost host, string path) =>
        ContractHttp.SendAsync(host.Client, HttpMethod.Get, path);

    private static Task<HttpResponseMessage> PostJsonAsync(ApiHost host, string path, string body) =>
        ContractHttp.SendAsync(host.Client, HttpMethod.Post, path, ContractHttp.Json(body));

    private static Task<HttpResponseMessage> PutJsonAsync(ApiHost host, string path, string body) =>
        ContractHttp.SendAsync(host.Client, HttpMethod.Put, path, ContractHttp.Json(body));

    private static string RecordsPath(int viewId) => $"/api/forms/{viewId}/records";

    private static string RecordPath(int viewId, string globalRecordId) =>
        $"{RecordsPath(viewId)}/{Uri.EscapeDataString(globalRecordId)}";

    private static string SearchPath(int viewId) => $"{RecordsPath(viewId)}/search";

    private static string FieldEventPath(int viewId) => $"/api/forms/{viewId}/checkcode/field-event";

    // The first field of the type in page position, then tab index, order, read from the fake's definition.
    private static FieldDef FieldOf(FakeForm form, FieldType type) =>
        form.Definition.Pages
            .OrderBy(page => page.Position)
            .SelectMany(page => page.Fields.OrderBy(field => field.TabIndex))
            .FirstOrDefault(field => field.FieldType == type && !field.Validation.ReadOnly)
        ?? throw new InvalidOperationException($"Form {form.Definition.ViewId} has no {type} field.");

    private static string TextFieldOf(FakeForm form) => FieldOf(form, FieldType.Text).Name;

    private static RecordDto ActiveRecord(FakeDataStore store, int viewId) =>
        store.Records(viewId).First(record => record.RecStatus == 1);

    private static RecordDto DeletedRecord(FakeDataStore store, int viewId) =>
        store.Records(viewId).First(record => record.RecStatus == 0);

    // RecordDto equality compares its values by reference, so the records are compared as their JSON text.
    private static string SnapshotAll(FakeDataStore store) =>
        string.Join('\n', AllViewIds.Select(viewId => JsonSerializer.Serialize(store.Records(viewId), ApiJson.Options)));

    private static void AssertNoWrite(FakeDataStore store, string before)
    {
        Assert.Empty(store.WriteCalls);
        Assert.Equal(before, SnapshotAll(store));
    }

    private static void AssertSingleSoftDelete(FakeDataStore store, int viewId, string globalRecordId)
    {
        var call = Assert.Single(store.WriteCalls);
        Assert.Equal(nameof(IDataStore.SoftDeleteRecordAsync), call.Method);
        Assert.Equal(viewId, call.ViewId);
        Assert.Equal(globalRecordId, call.GlobalRecordId);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == expected,
            $"Expected status {(int)expected} but got {(int)response.StatusCode}. Body: {body}");
        Assert.Equal(ContractHttp.JsonMediaType, response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    private static void AssertMembers(JsonElement element, params string[] names)
    {
        Assert.Equal(JsonValueKind.Object, element.ValueKind);
        Assert.Equal(names, element.EnumerateObject().Select(member => member.Name).ToArray());
    }
}
