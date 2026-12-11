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
using Xunit;

namespace EpiInfo.Api.Tests.Contract;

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

    // A suite that names its expected code through a production constant is only as strict as that constant, so each
    // one must carry the contract's spelling and be answered with the contract's status.
    [Theory]
    [InlineData(ProblemCodes.BadRequest, "bad_request", 400)]
    [InlineData(ProblemCodes.UnknownField, "unknown_field", 400)]
    [InlineData(ProblemCodes.UnsupportedField, "unsupported_field", 400)]
    [InlineData(ProblemCodes.ValidationFailed, "validation_failed", 400)]
    [InlineData(ProblemCodes.EmptyRecord, "empty_record", 400)]
    [InlineData(ProblemCodes.InvalidCriteria, "invalid_criteria", 400)]
    [InlineData(ProblemCodes.PermissionDenied, "permission_denied", 403)]
    [InlineData(ProblemCodes.FormNotFound, "form_not_found", 404)]
    [InlineData(ProblemCodes.RecordNotFound, "record_not_found", 404)]
    [InlineData(ProblemCodes.PositionOutOfRange, "position_out_of_range", 404)]
    [InlineData(ProblemCodes.NotFound, "not_found", 404)]
    [InlineData(ProblemCodes.MethodNotAllowed, "method_not_allowed", 405)]
    [InlineData(ProblemCodes.RecordDeleted, "record_deleted", 409)]
    [InlineData(ProblemCodes.PayloadTooLarge, "payload_too_large", 413)]
    [InlineData(ProblemCodes.UnsupportedMediaType, "unsupported_media_type", 415)]
    [InlineData(ProblemCodes.InternalError, "internal_error", 500)]
    [InlineData(ProblemCodes.DatabaseUnavailable, "database_unavailable", 503)]
    public void Each_production_problem_code_carries_its_contract_spelling_and_status(
        string constant, string code, int status)
    {
        Assert.Equal(code, constant);
        Assert.True(ProblemCodes.IsKnown(constant), $"The production catalog does not know '{constant}'.");
        Assert.Equal(status, ProblemCodes.StatusOf(constant));
    }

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

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, "form_not_found");
        AssertNoWrite(store, before);
    }

    [Fact]
    public void A_bound_view_id_with_a_trailing_nul_is_form_not_found()
    {
        // Kestrel rejects %00 in a path before the route binder sees it.
        Assert.Throws<FormNotFoundException>(() => QueryParameters.ViewId("1\0"));
    }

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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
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

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, "position_out_of_range");
    }

    [Fact]
    public async Task An_overflowing_position_on_an_unknown_form_is_form_not_found()
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);

        using var response = await GetAsync(host, $"{RecordsPath(99999)}/at/2147483648");

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, "form_not_found");
        Assert.Equal(nameof(IDataStore.GetRecordAtAsync), Assert.Single(store.Calls).Method);
    }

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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
        ProblemAssert.AssertErrors(problem, ("q", [QueryParameters.QTooLongMessage]));
        Assert.Empty(store.Calls);
    }

    [Theory]
    [InlineData('a', 3999, "")]
    [InlineData('a', 3997, "_")]
    [InlineData('é', 3999, "")]
    [InlineData('中', 3999, "")]
    [InlineData('\0', 1, "")]
    public async Task The_fake_list_rejects_q_that_cannot_form_a_valid_like_pattern(char character, int length, string suffix)
    {
        var store = new FakeDataStore();
        var q = new string(character, length) + suffix;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.ListRecordsAsync(WithRecords, q, includeDeleted: false, page: 1, pageSize: 50, CancellationToken.None));
        Assert.Equal("The list filter is not a valid LIKE pattern and must be rejected before the store is called.", exception.Message);
    }

    [Fact]
    public async Task The_fake_list_resolves_the_form_before_checking_the_q_limit()
    {
        const int UnknownViewId = 99999;
        var store = new FakeDataStore();
        var q = new string('a', 3999);

        var exception = await Assert.ThrowsAsync<FormNotFoundException>(() =>
            store.ListRecordsAsync(UnknownViewId, q, includeDeleted: false, page: 1, pageSize: 50, CancellationToken.None));

        Assert.Equal(UnknownViewId, exception.ViewId);
    }

    [Theory]
    [InlineData(3998, "")]
    [InlineData(3996, "_")]
    public async Task The_fake_list_accepts_q_at_the_escaped_pattern_limit_and_matches_it_literally(int length, string suffix)
    {
        var q = new string('a', length) + suffix;
        var matchingName = $"x{q}y";
        var form = FakeForms.WithRecords() with
        {
            // A shortened q (or a wildcard underscore) would also match the second record.
            Records =
            [
                new FakeRecordSeed(1, new Dictionary<string, object?> { [FakeForms.Name] = matchingName }),
                new FakeRecordSeed(1, new Dictionary<string, object?> { [FakeForms.Name] = q[..^1] + "b" }),
            ],
        };
        var store = new FakeDataStore(form);

        var page = await store.ListRecordsAsync(
            WithRecords, q, includeDeleted: false, page: 1, pageSize: 50, CancellationToken.None);

        Assert.Equal(1, page.Total);
        Assert.Equal(matchingName, Assert.IsType<string>(Assert.Single(page.Items).Values[FakeForms.Name]));
    }

    [Fact]
    public async Task The_fake_list_does_not_apply_the_pattern_limit_to_blank_q()
    {
        var store = new FakeDataStore();
        var q = new string(' ', 3999);
        var expectedKeys = store.Records(WithRecords).Where(record => record.RecStatus == 1).Select(record => record.UniqueKey);

        var page = await store.ListRecordsAsync(
            WithRecords, q, includeDeleted: false, page: 1, pageSize: 50, CancellationToken.None);

        Assert.Equal(expectedKeys.Count(), page.Total);
        Assert.Equal(expectedKeys, page.Items.Select(item => item.UniqueKey));
    }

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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
        ProblemAssert.AssertErrors(problem, ("includeDeleted", [RequestShape.IncludeDeletedMessage]));
        Assert.DoesNotContain(store.Calls, call => call.Method == nameof(IDataStore.SearchAsync));
    }

    public static TheoryData<string, string?, string, string> RejectedReadShapeCases()
    {
        var field = TextFieldOf(FakeForms.Typed());
        var data = new TheoryData<string, string?, string, string>
        {
            { $"{RecordsPath(WithRecords)}?q={Uri.EscapeDataString(new string('%', 2000))}", null, "q", QueryParameters.QTooLongMessage },
            { $"{RecordsPath(WithRecords)}?q={Uri.EscapeDataString("\0")}", null, "q", QueryParameters.QUnsupportedCharacterMessage },
            {
                $"{RecordsPath(WithRecords)}?q={Uri.EscapeDataString(new string('a', 3999) + '\0')}",
                null,
                "q",
                QueryParameters.QTooLongMessage
            },
            {
                $"{RecordsPath(WithRecords)}?q={Uri.EscapeDataString(new string('a', 3996) + "_\0")}",
                null,
                "q",
                QueryParameters.QTooLongMessage
            },
            {
                $"{RecordsPath(WithRecords)}?q={Uri.EscapeDataString(new string('a', 3997) + '\0')}",
                null,
                "q",
                QueryParameters.QUnsupportedCharacterMessage
            },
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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
        ProblemAssert.AssertErrors(problem, (key, [message]));
        Assert.Empty(store.Calls);
        AssertNoWrite(store, before);
    }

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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "bad_request");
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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "unknown_field");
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

        var problem = await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "unknown_field");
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
            response, StatusCodes.Status400BadRequest, "unsupported_field");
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
            response, StatusCodes.Status400BadRequest, "validation_failed");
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

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status400BadRequest, "empty_record");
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
            {
                $$$"""{"criteria":[{"field":"{{{text.ToLowerInvariant()}}}","value":"Sm*\u0000"}]}""",
                text,
                ValidationMessages.CriteriaUnsupportedCharacter
            },
            {
                $$$"""{"criteria":[{"field":"{{{text.ToLowerInvariant()}}}","value":"{{{new string('a', 3999)}}}*\u0000"}]}""",
                text,
                ValidationMessages.CriteriaTooLong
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
            response, StatusCodes.Status400BadRequest, "invalid_criteria");
        ProblemAssert.AssertErrors(problem, (key, [message]));
        Assert.DoesNotContain(store.Calls, call => call.Method == nameof(IDataStore.SearchAsync));
    }

    [Theory]
    [InlineData(WithRecords, false, typeof(InvalidOperationException), "A search reached the store without criteria.")]
    [InlineData(WithRecords, true, typeof(InvalidOperationException), "A search reached the store without criteria.")]
    [InlineData(99999, false, typeof(FormNotFoundException), FormNotFoundException.DefaultMessage)]
    public async Task A_direct_search_with_empty_criteria_checks_form_first_and_logs_the_call(
        int viewId, bool includeDeleted, Type exceptionType, string message)
    {
        var store = new FakeDataStore(FakeForms.WithRecords());

        var exception = await Assert.ThrowsAsync(exceptionType,
            () => store.SearchAsync(viewId, [], includeDeleted, CancellationToken.None));

        Assert.Equal(message, exception.Message);
        var call = Assert.Single(store.Calls);
        Assert.Equal(nameof(IDataStore.SearchAsync), call.Method);
        Assert.Equal(viewId, call.ViewId);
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

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, "record_not_found");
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
            await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, "position_out_of_range");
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

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status409Conflict, "record_deleted");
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

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status403Forbidden, "permission_denied");
        AssertNoWrite(store, before);
    }

    private static Task<ApiHost> StartAsync(FakeDataStore store, FakeFormPermissions permissions) =>
        ApiHost.StartAsync(new ApiHostOptions { DataStore = store, Permissions = permissions });

    // The contract's byte counts, written independently of the server's configured limit.
    private const int OneMegabyte = 1_048_576;
    private const int OverOneMegabyte = 1_048_577;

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

    public static TheoryData<string> BodyEndpointCases()
    {
        var data = new TheoryData<string>();
        foreach (var endpoint in BodyEndpoints)
        {
            data.Add(endpoint);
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
            response, StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type");
        AssertNoWrite(store, before);
    }

    [Theory]
    [MemberData(nameof(BodyEndpointCases))]
    public async Task A_declared_length_over_one_megabyte_is_payload_too_large_before_any_body_byte(string endpoint)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);
        var (method, path, _) = BodyEndpoint(endpoint, store);

        var response = await RawHttp.SendHeadersOnlyAsync(host.BaseAddress, method, path, OverOneMegabyte);

        ProblemAssert.AssertProblem(
            response.Status,
            response.ContentType,
            response.Headers,
            response.Body,
            StatusCodes.Status413PayloadTooLarge,
            "payload_too_large");
        AssertNoWrite(store, before);
    }

    [Theory]
    [MemberData(nameof(BodyEndpointCases))]
    public async Task A_streamed_body_over_one_megabyte_is_payload_too_large(string endpoint)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        await using var host = await StartAsync(store);
        var (method, path, json) = BodyEndpoint(endpoint, store);

        var response = await SendSizedBodyAsync(
            host, method, path, Padded(json, OverOneMegabyte), chunked: true);

        ProblemAssert.AssertProblem(
            response.Status,
            response.ContentType,
            response.Headers,
            response.Body,
            StatusCodes.Status413PayloadTooLarge,
            "payload_too_large");
        AssertNoWrite(store, before);
    }

    [Theory]
    [MemberData(nameof(BodySizeCases))]
    public async Task A_body_of_exactly_one_megabyte_is_read_and_judged_on_its_content(string endpoint, bool chunked)
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);
        var (method, path, json) = BodyEndpoint(endpoint, store);

        var body = Padded(json, OneMegabyte);
        Assert.Equal(OneMegabyte, body.Length);
        Assert.Equal((byte)'}', body[^1]);

        var response = await SendSizedBodyAsync(host, method, path, body, chunked);

        Assert.NotEqual(StatusCodes.Status413PayloadTooLarge, response.Status);

        // The last byte closes the object, so a truncated read cannot reach the content-decided outcome.
        switch (endpoint)
        {
            case "create":
                ProblemAssert.AssertProblem(
                    response.Status, response.ContentType, response.Headers, response.Body,
                    StatusCodes.Status400BadRequest, "empty_record");
                break;
            case "search":
                ProblemAssert.AssertProblem(
                    response.Status, response.ContentType, response.Headers, response.Body,
                    StatusCodes.Status400BadRequest, "invalid_criteria");
                break;
            default:
                Assert.True(
                    response.Status == StatusCodes.Status200OK,
                    $"Expected 200 for {endpoint} but got {response.Status}. Body: {response.Body}");
                break;
        }
    }

    // Method, path and a syntactically valid JSON object for each body endpoint.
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

    // Pad inside the JSON object so its closing brace is the last byte of the UTF-8 body.
    private static byte[] Padded(string json, int size)
    {
        if (!json.EndsWith('}'))
        {
            throw new ArgumentException("The JSON text must end with a closing brace.", nameof(json));
        }

        var text = Encoding.UTF8.GetBytes(json);
        if (text.Length > size)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "The JSON text is longer than the body size.");
        }

        var body = new byte[size];
        text.AsSpan(0, text.Length - 1).CopyTo(body);
        body.AsSpan(text.Length - 1, size - text.Length).Fill((byte)' ');
        body[^1] = (byte)'}';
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

    // HTTP/1.1 exchanges over a socket. A body upload stops when response bytes arrive or the server closes.
    private static class RawHttp
    {
        private const int PieceSize = 64 * 1024;

        private static readonly TimeSpan HeadersOnlyTimeout = TimeSpan.FromSeconds(5);

        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        public static async Task<RawResponse> SendHeadersOnlyAsync(Uri baseAddress, HttpMethod method, string path, int length)
        {
            using var client = new TcpClient();
            using var deadline = new CancellationTokenSource(HeadersOnlyTimeout);
            try
            {
                await client.ConnectAsync(baseAddress.Host, baseAddress.Port, deadline.Token);
                var stream = client.GetStream();
                await stream.WriteAsync(RequestHead(baseAddress, method, path, ContentLength(length)), deadline.Token);

                // Keep the connection open without sending a body, so EOF cannot trigger the response either.
                return await ReadResponseAsync(stream, deadline.Token);
            }
            catch (OperationCanceledException exception) when (deadline.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"No complete HTTP response to {method} {path} arrived within {HeadersOnlyTimeout.TotalSeconds:0} s without sending a body.",
                    exception);
            }
        }

        public static async Task<RawResponse> SendAsync(Uri baseAddress, HttpMethod method, string path, byte[] body, bool chunked)
        {
            using var client = new TcpClient();
            using (var connectDeadline = new CancellationTokenSource(Timeout))
            {
                await client.ConnectAsync(baseAddress.Host, baseAddress.Port, connectDeadline.Token);
            }

            var stream = client.GetStream();
            var framing = chunked ? "Transfer-Encoding: chunked" : ContentLength(body.Length);
            using (var sendDeadline = new CancellationTokenSource(Timeout))
            {
                await stream.WriteAsync(RequestHead(baseAddress, method, path, framing), sendDeadline.Token);
                await SendBodyAsync(stream, body, chunked, sendDeadline.Token);
            }

            using var receiveDeadline = new CancellationTokenSource(Timeout);
            try
            {
                return await ReadResponseAsync(stream, receiveDeadline.Token);
            }
            catch (OperationCanceledException exception) when (receiveDeadline.IsCancellationRequested)
            {
                throw new TimeoutException($"No complete HTTP response arrived within {Timeout.TotalSeconds:0} s.", exception);
            }
        }

        private static string ContentLength(int length) =>
            "Content-Length: " + length.ToString(CultureInfo.InvariantCulture);

        private static byte[] RequestHead(Uri baseAddress, HttpMethod method, string path, string framing) =>
            Encoding.ASCII.GetBytes(new StringBuilder()
                .Append(method.Method).Append(' ').Append(path).Append(" HTTP/1.1\r\n")
                .Append("Host: ").Append(baseAddress.Authority).Append("\r\n")
                .Append("Content-Type: ").Append(ContractHttp.JsonMediaType).Append("\r\n")
                .Append(framing).Append("\r\n")
                .Append("Connection: close\r\n\r\n")
                .ToString());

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

        private static async Task<RawResponse> ReadResponseAsync(NetworkStream stream, CancellationToken ct)
        {
            using var received = new MemoryStream();
            var buffer = new byte[16 * 1024];
            while (true)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, ct);
                }
                catch (IOException)
                {
                    // A reset after the response was written ends the exchange as a close does.
                    read = 0;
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

        // Null until the zero-size chunk and the blank line ending the trailers arrive; trailer fields are ignored.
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
                    var trailers = data[position..];
                    return trailers.StartsWith("\r\n"u8) || trailers.IndexOf("\r\n\r\n"u8) >= 0
                        ? output.ToArray()
                        : null;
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

    [Theory]
    [InlineData("/api/nope", null)]
    [InlineData("/openapi/nope", null)]
    [InlineData("/openapi/v2.json", "v2")]
    [InlineData("/openapi/%3Cb%3Eopenapi-sentinel%3C%2Fb%3E.json", "openapi-sentinel")]
    [InlineData("/api/forms/903/records/at/1/extra", null)]
    [InlineData("/health/nope", null)]
    public async Task A_path_no_endpoint_matches_is_not_found(string path, string? documentName)
    {
        await using var host = await StartAsync(new FakeDataStore());

        using var response = await GetAsync(host, path);

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, "not_found");
        if (documentName is not null)
        {
            Assert.DoesNotContain(documentName, await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task The_openapi_document_name_is_bound_from_the_route_not_the_query()
    {
        await using var host = await StartAsync(new FakeDataStore());

        using var response = await GetAsync(host, "/openapi/v1.json?documentName=v2");

        var document = await ReadJsonAsync(response, HttpStatusCode.OK);
        Assert.True(document.TryGetProperty("openapi", out _));
        Assert.Equal("v1", document.GetProperty("info").GetProperty("version").GetString());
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
            response, StatusCodes.Status405MethodNotAllowed, "method_not_allowed");
        AssertNoWrite(store, before);
    }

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
            response, StatusCodes.Status500InternalServerError, "internal_error");
        AssertFailedCallWroteNothing(store, member, before);
    }

    // A collaborator can cancel its own work without the client abandoning the request.
    [Theory]
    [MemberData(nameof(UnavailableCases))]
    public async Task A_cancellation_on_a_live_request_is_internal_error_and_writes_nothing(string kind, string member)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        using var collaborator = new CancellationTokenSource();
        collaborator.Cancel();
        store.FailWith(name => name == member ? new OperationCanceledException(collaborator.Token) : null);
        await using var host = await StartCancellationHostAsync(store);

        using var response = await SendValidAsync(host, store, kind);

        await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status500InternalServerError, "internal_error");
        AssertFailedCallWroteNothing(store, member, before);

        var entries = host.Logs.InCategory(ExceptionMappingCategory);
        var failure = Assert.Single(entries, entry => entry.EventId.Id == 1);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Error, failure.Level);
        Assert.Equal(typeof(OperationCanceledException).FullName, failure.State["ExceptionType"]);
        Assert.DoesNotContain(entries, entry => entry.EventId.Id == 3);
    }

    // Abandon a fully sent request while its store call still waits on the request token.
    [Theory]
    [MemberData(nameof(UnavailableCases))]
    public async Task A_request_the_client_aborts_gets_no_response_and_writes_nothing(string kind, string member)
    {
        var store = new FakeDataStore();
        var before = SnapshotAll(store);
        var waitingStore = new AbortWaitingStore(store, member);
        var host = await StartCancellationHostAsync(waitingStore, new FakeFormPermissions(store.KnownViewIds));
        await using (host)
        {
            await SendAndAbortAsync(host, store, waitingStore, kind);
        }

        // Inspect the final log snapshot: the abort must be the only event from this middleware.
        var abort = Assert.Single(host.Logs.InCategory(ExceptionMappingCategory));
        Assert.Equal(3, abort.EventId.Id);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Debug, abort.Level);
        AssertNoWrite(store, before);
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

        // ProblemAssert always rejects Retry-After; it expects Save-Outcome: unknown only for unconfirmed commits.
        await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status503ServiceUnavailable, "database_unavailable");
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
            response, StatusCodes.Status503ServiceUnavailable, "database_unavailable", outcomeUnknown: true);
        Assert.Contains(store.Calls, call => call.Method == member);
    }

    private static Task<HttpResponseMessage> SendValidAsync(ApiHost host, FakeDataStore store, string kind)
    {
        var (viewId, recordId, body) = ValidRequest(store, kind);
        return SendAsync(host, kind, viewId, recordId, body);
    }

    // A request of each kind that succeeds against an unfailed store, on form 904 and its first active record.
    private static (string ViewId, string RecordId, string? Body) ValidRequest(FakeDataStore store, string kind)
    {
        var name = TextFieldOf(FakeForms.WithRecords());
        string? body = kind switch
        {
            "create" or "update" => $$$"""{"values":{"{{{name}}}":"x"}}""",
            "search" => $$$"""{"criteria":[{"field":"{{{name}}}","value":"x"}]}""",
            _ => null,
        };
        var viewId = WithRecords.ToString(CultureInfo.InvariantCulture);
        return (viewId, ActiveRecord(store, WithRecords).GlobalRecordId, body);
    }

    private static readonly string ExceptionMappingCategory = typeof(ExceptionMappingMiddleware).FullName!;

    // Enable the abort event in both tests so its absence on a live request is meaningful.
    private static Task<ApiHost> StartCancellationHostAsync(IDataStore store, FakeFormPermissions? permissions = null) =>
        ApiHost.StartAsync(new ApiHostOptions
        {
            DataStore = store,
            Permissions = permissions,
            Settings = new Dictionary<string, string?> { [$"Logging:LogLevel:{ExceptionMappingCategory}"] = "Debug" },
        });

    private static async Task SendAndAbortAsync(ApiHost host, FakeDataStore store, AbortWaitingStore waitingStore, string kind)
    {
        var (viewId, recordId, body) = ValidRequest(store, kind);
        var (method, path) = Route(kind, viewId, recordId);
        byte[] payload = body is null ? [] : Encoding.UTF8.GetBytes(body);
        string headers = $"{method} {path} HTTP/1.1\r\nHost: {host.BaseAddress.Authority}\r\nConnection: close\r\n";
        if (body is not null)
        {
            headers += $"Content-Type: {ContractHttp.JsonMediaType}\r\n"
                + FormattableString.Invariant($"Content-Length: {payload.Length}\r\n");
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, host.BaseAddress.Port, deadline.Token);
        using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers + "\r\n"), deadline.Token);
        await stream.WriteAsync(payload, deadline.Token);

        var requestToken = await waitingStore.Entered.WaitAsync(deadline.Token);
        Assert.True(requestToken.CanBeCanceled, "The store did not receive a cancellable request token.");
        Assert.False(requestToken.IsCancellationRequested, "The request was already canceled before the client left.");

        // Send a FIN while retaining the receive side: any byte before EOF or reset is a response.
        client.Client.Shutdown(SocketShutdown.Send);
        try
        {
            Assert.Equal(0, await stream.ReadAsync(new byte[1], deadline.Token));
        }
        catch (IOException ex) when (ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
            // The peer reset the connection before there were any bytes to read.
        }

        await WaitForClientAbortLogAsync(host.Logs);
    }

    private static async Task WaitForClientAbortLogAsync(LogCapture logs)
    {
        // Kestrel can finish the transport before middleware logs on the request thread.
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        do
        {
            if (logs.InCategory(ExceptionMappingCategory).Any(entry => entry.EventId.Id == 3))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20));
        }
        while (System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10));

        Assert.Fail("The middleware did not log a client abort after the TCP send half-close.");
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

    // Delegate normal calls, but wait for RequestAborted at the selected boundary without calling the inner store.
    private sealed class AbortWaitingStore(FakeDataStore inner, string member) : IDataStore
    {
        private readonly TaskCompletionSource<CancellationToken> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<CancellationToken> Entered => entered.Task;

        public Task<IReadOnlyList<FormSummary>> ListFormsAsync(CancellationToken ct) =>
            ForwardAsync(() => inner.ListFormsAsync(ct), ct);

        public Task<FormDefinition> GetFormAsync(int viewId, CancellationToken ct) =>
            inner.GetFormAsync(viewId, ct);

        public Task<string?> GetCheckCodeAsync(int viewId, CancellationToken ct) =>
            inner.GetCheckCodeAsync(viewId, ct);

        public Task<int> CountRecordsAsync(int viewId, bool includeDeleted, CancellationToken ct) =>
            ForwardAsync(() => inner.CountRecordsAsync(viewId, includeDeleted, ct), ct);

        public Task<ListResponse> ListRecordsAsync(int viewId, string? q, bool includeDeleted, int page, int pageSize, CancellationToken ct) =>
            ForwardAsync(() => inner.ListRecordsAsync(viewId, q, includeDeleted, page, pageSize, ct), ct);

        public Task<RecordDto?> GetRecordAtAsync(int viewId, int position, bool includeDeleted, CancellationToken ct) =>
            ForwardAsync(() => inner.GetRecordAtAsync(viewId, position, includeDeleted, ct), ct);

        public Task<RecordDto?> GetRecordAsync(int viewId, string globalRecordId, CancellationToken ct) =>
            ForwardAsync(() => inner.GetRecordAsync(viewId, globalRecordId, ct), ct);

        public Task<RecordDto> CreateRecordAsync(int viewId, IReadOnlyDictionary<string, object?> values, CancellationToken ct) =>
            ForwardAsync(() => inner.CreateRecordAsync(viewId, values, ct), ct);

        public Task<RecordDto?> UpdateRecordAsync(int viewId, string globalRecordId, IReadOnlyDictionary<string, object?> values, CancellationToken ct) =>
            ForwardAsync(() => inner.UpdateRecordAsync(viewId, globalRecordId, values, ct), ct);

        public Task<bool> SoftDeleteRecordAsync(int viewId, string globalRecordId, CancellationToken ct) =>
            ForwardAsync(() => inner.SoftDeleteRecordAsync(viewId, globalRecordId, ct), ct);

        public Task<SearchResponse> SearchAsync(int viewId, IReadOnlyList<SearchCriterion> criteria, bool includeDeleted, CancellationToken ct) =>
            ForwardAsync(() => inner.SearchAsync(viewId, criteria, includeDeleted, ct), ct);

        public Task PingAsync(CancellationToken ct) => inner.PingAsync(ct);

        private Task<T> ForwardAsync<T>(
            Func<Task<T>> forward, CancellationToken ct, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") =>
            caller == member ? WaitForAbortAsync<T>(ct) : forward();

        private async Task<T> WaitForAbortAsync<T>(CancellationToken ct)
        {
            var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ct.Register(() => canceled.TrySetResult());
            entered.TrySetResult(ct);
            try
            {
                await canceled.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"{member} did not receive request cancellation.", ex);
            }

            throw new OperationCanceledException(ct);
        }
    }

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

    [Fact]
    public async Task Health_returns_only_plain_json_unhealthy_without_a_connection_string()
    {
        await using var host = await ApiHost.StartAsync(new ApiHostOptions());

        using var response = await GetAsync(host, "/health");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(ContractHttp.JsonMediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("""{"status":"unhealthy"}""", await response.Content.ReadAsStringAsync());
        Assert.DoesNotContain("Retry-After", ProblemAssert.CollectHeaders(response).Keys, StringComparer.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PATCH")]
    [InlineData("HEAD")]
    public async Task A_wrong_method_on_health_is_a_method_not_allowed_problem_without_dist(string method)
    {
        var store = new FakeDataStore();
        await using var host = await StartAsync(store);

        using var response = await ContractHttp.SendAsync(host.Client, new HttpMethod(method), "/health");

        await ProblemAssert.AssertMethodNotAllowedAsync(response, method, "GET");
        Assert.Empty(store.Calls);
    }

    [Fact]
    public async Task Any_position_on_an_empty_form_is_position_out_of_range()
    {
        await using var host = await StartAsync(new FakeDataStore());

        using var response = await GetAsync(host, $"{RecordsPath(Empty)}/at/1");

        await ProblemAssert.AssertProblemAsync(response, StatusCodes.Status404NotFound, "position_out_of_range");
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
