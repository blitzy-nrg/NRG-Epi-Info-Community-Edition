using System.Net;
using System.Text;
using System.Text.Json;
using EpiInfo.Api.Errors;
using EpiInfo.Api.OpenApi;
using EpiInfo.Api.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Xunit;
using Xunit.Sdk;

namespace EpiInfo.Api.Tests.Contract;

/// <summary>
/// The class fixture of <see cref="OpenApiDocumentTests"/>: one API host over a <see cref="FakeDataStore"/> and the
/// OpenAPI document it serves, fetched once.
/// </summary>
public sealed class DocumentFixture : IAsyncLifetime
{
    /// <summary>The route that serves the document.</summary>
    public const string DocumentPath = "/openapi/v1.json";

    private ApiHost? host;
    private JsonDocument? document;

    /// <summary>The store behind the host. The document never depends on its content.</summary>
    public FakeDataStore Store { get; } = new();

    /// <summary>The started host.</summary>
    /// <exception cref="InvalidOperationException">The fixture has not been initialised.</exception>
    public ApiHost Host => host ?? throw new InvalidOperationException("The document fixture has not started its host.");

    /// <summary>The document the host served at <see cref="DocumentPath"/>.</summary>
    /// <exception cref="InvalidOperationException">The fixture has not been initialised.</exception>
    public JsonDocument Document =>
        document ?? throw new InvalidOperationException("The document fixture has not fetched the document.");

    /// <summary>Starts the host and fetches the document. A failure stops the host before it propagates.</summary>
    /// <returns>A task that completes when the document is held.</returns>
    /// <exception cref="InvalidOperationException">The document route did not answer 200 <c>application/json</c>.</exception>
    public async Task InitializeAsync()
    {
        var started = await ApiHost.StartAsync(new ApiHostOptions { DataStore = Store });
        try
        {
            using var response = await ContractHttp.SendAsync(started.Client, HttpMethod.Get, DocumentPath);
            var body = await response.Content.ReadAsStringAsync();
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (response.StatusCode != HttpStatusCode.OK || mediaType != ContractHttp.JsonMediaType)
            {
                throw new InvalidOperationException(
                    $"GET {DocumentPath} answered {(int)response.StatusCode} as {mediaType ?? "no content type"}, "
                    + $"not 200 {ContractHttp.JsonMediaType}.");
            }

            document = JsonDocument.Parse(body);
        }
        catch
        {
            await started.DisposeAsync();
            throw;
        }

        host = started;
    }

    /// <summary>Releases the document and stops the host.</summary>
    /// <returns>A task that completes when the host has stopped.</returns>
    public async Task DisposeAsync()
    {
        document?.Dispose();
        document = null;
        if (host is not null)
        {
            await host.DisposeAsync();
            host = null;
        }
    }
}

/// <summary>
/// The OpenAPI document that the client's types are generated from, asserted for its meaning, not its bytes: the
/// exact operation set, each operation's parameters, request body, responses and headers, and the members, types
/// and required sets of every component schema. A host over the in-memory store serves it, so no database is needed.
/// </summary>
/// <remarks>
/// <para>
/// Paths, media types, header names and schema names are written here as literals, not read from the API's
/// constants, so a changed constant fails a test instead of moving the contract unnoticed.
/// </para>
/// <para>
/// Every <c>$ref</c> is resolved before a type is judged, so an enum or an object may be inline or a component. A
/// parameter or header without <c>required</c> counts as not required, as OpenAPI defines.
/// </para>
/// </remarks>
public sealed class OpenApiDocumentTests : IClassFixture<DocumentFixture>
{
    private const string JsonMedia = "application/json";
    private const string ProblemMedia = "application/problem+json";
    private const string ComponentRefPrefix = "#/components/";
    private const string SchemaRefPrefix = "#/components/schemas/";
    private const string LocationHeader = "Location";
    private const string SaveOutcomeHeader = "Save-Outcome";
    private const int MaxReferenceDepth = 32;

    private const string FormsPath = "/api/forms";
    private const string FormPath = "/api/forms/{viewId}";
    private const string RecordsPath = "/api/forms/{viewId}/records";
    private const string CountPath = "/api/forms/{viewId}/records/count";
    private const string AtPath = "/api/forms/{viewId}/records/at/{position}";
    private const string RecordPath = "/api/forms/{viewId}/records/{globalRecordId}";
    private const string SearchPath = "/api/forms/{viewId}/records/search";
    private const string FieldEventPath = "/api/forms/{viewId}/checkcode/field-event";
    private const string HealthPath = "/health";

    // The fixed fields of an OpenAPI path item that name operations; any other member is not an operation.
    private static readonly string[] OperationMethods = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    private static readonly Dictionary<string, string> PathParameterTypes = new(StringComparer.Ordinal)
    {
        ["viewId"] = "integer",
        ["position"] = "integer",
        ["globalRecordId"] = "string",
    };

    // The union keywords whose branches a schema's admitted types are read from.
    private static readonly string[] Combinators = ["oneOf", "anyOf"];

    private static readonly string[] FieldTypeNames =
        ["label", "group", "text", "multiline", "number", "date", "checkbox", "option", "legalValues", "unsupported"];

    private static readonly string[] SeverityNames = ["info", "warning", "error"];

    private static readonly string[] FieldEventNames = ["FieldBefore", "FieldAfter", "FieldClick"];

    // The twelve operations of the contract. No restore, undelete or /openapi operation exists.
    private static readonly ExpectedOperation[] Operations =
    [
        new("GET", FormsPath, null, [], [JsonArray(200, "FormSummary"), .. Problems(500, 503)]),
        new("GET", FormPath, null, [], [Json(200, "FormDefinitionWithPermissions"), .. Problems(404, 500, 503)]),
        new(
            "GET",
            RecordsPath,
            null,
            [Query("page", "integer"), Query("pageSize", "integer"), Query("includeDeleted", "boolean"), Query("q", "string")],
            [Json(200, "ListResponse"), .. Problems(400, 404, 500, 503)]),
        new("GET", CountPath, null, [Query("includeDeleted", "boolean")], [Json(200, "CountResponse"), .. Problems(400, 404, 500, 503)]),
        new("GET", AtPath, null, [Query("includeDeleted", "boolean")], [Json(200, "RecordDto"), .. Problems(400, 404, 500, 503)]),
        new("GET", RecordPath, null, [], [Json(200, "RecordDto"), .. Problems(404, 500, 503)]),
        new(
            "POST",
            RecordsPath,
            "SaveRequest",
            [],
            [Json(201, "RecordDto", Location()), .. WriteProblems(400, 403, 404, 413, 415, 500, 503)]),
        new("PUT", RecordPath, "SaveRequest", [], [Json(200, "RecordDto"), .. WriteProblems(400, 403, 404, 409, 413, 415, 500, 503)]),
        new("DELETE", RecordPath, null, [], [NoContent(204), .. WriteProblems(403, 404, 500, 503)]),
        new("POST", SearchPath, "SearchRequest", [], [Json(200, "SearchResponse"), .. Problems(400, 404, 413, 415, 500, 503)]),
        new(
            "POST",
            FieldEventPath,
            "FieldEventRequest",
            [],
            [Json(200, "FieldEventResponse"), .. Problems(400, 404, 413, 415, 500, 503)]),
        new("GET", HealthPath, null, [], [Json(200, "HealthStatus"), Json(503, "HealthStatus")]),
    ];

    // Every component schema the document may hold. FormDefinition need not appear beside the permission-aware form
    // response, and SearchCriterion and the two enums may be inline; whenever present, each has the shape below.
    private static readonly ExpectedSchema[] ContractSchemas =
    [
        Required("FormSummary", [new("viewId", Int), new("name", Text), new("pageCount", Int)]),
        Required("FormDefinitionWithPermissions", [.. FormDefinitionMembers(), new("canInsert", Bool), new("canUpdate", Bool)]),
        Optional("FormDefinition", FormDefinitionMembers()),
        Required("PageDef", [new("pageId", Int), new("name", Text), new("position", Int), new("fields", ArrayOf(RefTo("FieldDef")))]),
        Required(
            "FieldDef",
            [
                new("name", Text),
                new("fieldType", new StringEnumShape(FieldTypeNames)),
                new("prompt", NullableText),
                new("tabIndex", Int),
                new("pageId", Int),
                new("unsupported", Bool),
                new("unsupportedType", NullableText),
                new("validation", RefTo("FieldValidation")),
                new("options", new ArrayShape(RefTo("FieldOption"), Nullable: true)),
            ]),
        Required(
            "FieldValidation",
            [
                new("required", Bool),
                new("readOnly", Bool),
                new("maxLength", NullableInt),
                new("lower", Scalar("number", "string", "null")),
                new("upper", Scalar("number", "string", "null")),
                new("pattern", NullableText),
            ]),
        Required("FieldOption", [new("value", Scalar("string", "number")), new("label", Text)]),
        Required(
            "Diagnostic",
            [
                new("severity", new StringEnumShape(SeverityNames)),
                new("form", Text),
                new("line", NullableInt),
                new("command", Text),
                new("message", Text),
            ]),
        Required("RecordDto", [.. RecordIdentity(), new("position", Int), new("count", Int), new("values", ValuesMap)]),
        Required("RecordSummary", [.. RecordIdentity(), new("values", ValuesMap)]),
        Required("SearchResult", [.. RecordIdentity(), new("position", Int), new("values", ValuesMap)]),
        Required("SaveRequest", [new("values", ValuesMap)]),
        Required("ListResponse", [new("items", ArrayOf(RefTo("RecordSummary"))), new("total", Int), new("page", Int), new("pageSize", Int)]),
        Required("CountResponse", [new("count", Int)]),
        Required("SearchRequest", [new("criteria", ArrayOf(SearchCriterionObject)), new("includeDeleted", Bool, Optional: true)]),
        Optional("SearchCriterion", SearchCriterionObject.Members),
        Required("SearchResponse", [new("items", ArrayOf(RefTo("SearchResult"))), new("total", Int), new("truncated", Bool)]),
        Required(
            "FieldEventRequest",
            [new("event", new StringEnumShape(FieldEventNames)), new("fieldName", Text), new("values", ValuesMap)]),
        Required(
            "FieldEventResponse",
            [
                new("enabled", ArrayOf(Text)),
                new("disabled", ArrayOf(Text)),
                new("cleared", ArrayOf(Text)),
                new("assigned", ValuesMap),
                new("dialogs", ArrayOf(RefTo("DialogMessage"))),
                new("diagnostics", ArrayOf(RefTo("Diagnostic"))),
            ]),
        Required("DialogMessage", [new("message", Text), new("title", NullableText)]),
        Required(
            "ApiProblem",
            [
                new("type", Text),
                new("title", Text),
                new("status", Int),
                new("detail", Text),
                new("code", Text),
                new("errors", new MapShape(ArrayOf(Text)), Optional: true),
            ]),
        Required("HealthStatus", [new("status", Text)]),
        new("FieldType", new StringEnumShape(FieldTypeNames), Optional: true),
        new("DiagnosticSeverity", new StringEnumShape(SeverityNames), Optional: true),
    ];

    private readonly DocumentFixture fixture;

    /// <summary>Creates the tests over the shared host and document.</summary>
    /// <param name="fixture">The class fixture.</param>
    public OpenApiDocumentTests(DocumentFixture fixture)
    {
        this.fixture = fixture;
    }

    private static Shape Int => Scalar("integer");

    private static Shape Text => Scalar("string");

    private static Shape Bool => Scalar("boolean");

    private static Shape NullableInt => Scalar("integer", "null");

    private static Shape NullableText => Scalar("string", "null");

    private static Shape RecStatus => new IntegerEnumShape([0, 1]);

    // A values object: field name to string | number | boolean | null.
    private static Shape ValuesMap => new MapShape(Scalar("string", "number", "boolean", "null"));

    private static ObjectShape SearchCriterionObject => new([new("field", Text), new("value", NullableText)]);

    private JsonElement Root => fixture.Document.RootElement;

    private JsonElement Paths => Member(Root, "paths", "the document");

    private JsonElement ComponentSchemas => Member(Member(Root, "components", "the document"), "schemas", "components");

    /// <summary>Each operation of the contract table, keyed <c>METHOD path</c>.</summary>
    /// <returns>One row per operation.</returns>
    public static TheoryData<string> OperationKeys()
    {
        var data = new TheoryData<string>();
        foreach (var operation in Operations)
        {
            data.Add(operation.Key);
        }

        return data;
    }

    /// <summary>Each component schema the document may hold.</summary>
    /// <returns>One row per schema name.</returns>
    public static TheoryData<string> SchemaNames()
    {
        var data = new TheoryData<string>();
        foreach (var schema in ContractSchemas)
        {
            data.Add(schema.Name);
        }

        return data;
    }

    // ---------------------------------------------------------------- document

    [Fact]
    public void The_document_is_OpenAPI_3_1_with_the_fixed_title_and_version_and_no_servers()
    {
        // Nullable members are written as type arrays such as ["string", "null"], which only OpenAPI 3.1 allows.
        var version = StringOf(Root, "openapi", "the document");
        Assert.True(version.StartsWith("3.1.", StringComparison.Ordinal), $"the document: openapi is {version}, expected 3.1.x.");

        var info = Member(Root, "info", "the document");
        Assert.Equal("EpiInfo.Api", StringOf(info, "title", "info"));
        Assert.Equal("v1", StringOf(info, "version", "info"));
        Assert.False(
            Root.TryGetProperty("servers", out var servers),
            $"the document declares servers {Raw(servers)}; they would change with the host and port that serve it.");
    }

    [Fact]
    public void The_document_holds_exactly_the_contract_operations()
    {
        var actual = new List<string>();
        foreach (var path in Paths.EnumerateObject())
        {
            foreach (var member in path.Value.EnumerateObject())
            {
                if (OperationMethods.Contains(member.Name, StringComparer.Ordinal))
                {
                    actual.Add($"{member.Name.ToUpperInvariant()} {path.Name}");
                }
            }
        }

        AssertSameSet(Operations.Select(operation => operation.Key), actual, "the document's operations (METHOD path)");
    }

    [Fact]
    public void Every_reference_in_the_document_resolves_to_a_component()
    {
        var dangling = new List<string>();
        CollectReferences(Root, "#", (pointer, reference) =>
        {
            if (!TryResolveReference(reference, out _))
            {
                dangling.Add($"{pointer} -> {reference}");
            }
        });

        Assert.True(dangling.Count == 0, $"the document has dangling references: {string.Join("; ", dangling)}.");
    }

    // ---------------------------------------------------------------- operations

    [Theory]
    [MemberData(nameof(OperationKeys))]
    public void Each_operation_declares_exactly_its_contract_parameters(string key)
    {
        var expected = ExpectedOf(key);
        var actual = EffectiveParameters(expected);
        var wanted = expected.Parameters;

        AssertSameSet(
            wanted.Select(parameter => $"{parameter.In} {parameter.Name}"),
            actual.Select(parameter => $"{parameter.In} {parameter.Name}"),
            $"{key} parameters (in name)");

        foreach (var parameter in wanted)
        {
            var context = $"{key} {parameter.In} parameter {parameter.Name}";
            var declared = actual.Single(candidate => candidate.In == parameter.In && candidate.Name == parameter.Name).Element;
            var required = RequiredOf(declared, context);
            Assert.True(
                required == parameter.Required,
                $"{context}: required is {required.ToString().ToLowerInvariant()}, expected {parameter.Required.ToString().ToLowerInvariant()}.");

            // A string, never a union: with numbers read from strings the generator writes ["integer", "string"].
            AssertExactType(Resolve(Member(declared, "schema", context), context), parameter.Type, $"{context} schema");
        }
    }

    [Theory]
    [InlineData("api/forms/{viewId?}/records", new[] { "viewId" }, new[] { "page", "pageSize", "includeDeleted", "q" })]
    [InlineData("api/forms/{viewId:int?}/records/at/{position}", new[] { "viewId", "position" }, new[] { "includeDeleted" })]
    [InlineData("/api/forms/{viewId:int?}/records/at/{position}?x=1", new[] { "viewId", "position" }, new[] { "includeDeleted" })]
    [InlineData("api/{{literal}}/forms/{viewId:regex(^[0-9]{{2}}$)?}/records/at/{position}", new[] { "viewId", "position" }, new string[] { })]
    [InlineData("api/forms/{viewId}/{{literal?}}/at/{position}", new[] { "viewId" }, new string[] { })]
    public async Task Transformer_normalises_optional_parameters_and_query_suffixes(
        string relativePath, string[] expectedPathNames, string[] expectedQueryNames)
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var operation = new OpenApiOperation();
        var context = new OpenApiOperationTransformerContext
        {
            DocumentName = "v1",
            Description = new ApiDescription { HttpMethod = HttpMethods.Get, RelativePath = relativePath },
            ApplicationServices = services,
        };

        await new ContractOperationTransformer().TransformAsync(operation, context, CancellationToken.None);

        Assert.NotNull(operation.Parameters);
        var pathParameters = operation.Parameters.Where(parameter => parameter.In == ParameterLocation.Path).ToArray();
        Assert.Equal(expectedPathNames, pathParameters.Select(parameter => parameter.Name));
        Assert.All(pathParameters, parameter =>
        {
            Assert.True(parameter.Required);
            Assert.NotNull(parameter.Schema);
            Assert.Equal(JsonSchemaType.Integer, parameter.Schema.Type);
            Assert.Equal("int32", parameter.Schema.Format);
        });
        var queryNames = operation.Parameters.Where(parameter => parameter.In == ParameterLocation.Query).Select(parameter => parameter.Name);
        Assert.Equal(expectedQueryNames, queryNames);
    }

    [Theory]
    [MemberData(nameof(OperationKeys))]
    public void Each_body_operation_requires_its_JSON_body_and_no_other_operation_takes_one(string key)
    {
        var expected = ExpectedOf(key);
        var operation = OperationOf(expected);

        if (expected.Body is null)
        {
            Assert.False(
                operation.TryGetProperty("requestBody", out var unexpected),
                $"{key} declares the request body {Raw(unexpected)}, but the contract gives it none.");
            return;
        }

        var context = $"{key} requestBody";
        var body = Resolve(Member(operation, "requestBody", key), context);
        Assert.True(
            body.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.True,
            $"{context}: required is {Raw(required)}, expected true.");

        var content = Member(body, "content", context);
        AssertSameSet([JsonMedia], Names(content), $"{context} media types");
        AssertRef(Member(Member(content, JsonMedia, context), "schema", $"{context} {JsonMedia}"), expected.Body, $"{context} {JsonMedia} schema");
    }

    [Theory]
    [MemberData(nameof(OperationKeys))]
    public void Each_operation_declares_exactly_its_contract_responses(string key)
    {
        var expected = ExpectedOf(key);
        var responses = Member(OperationOf(expected), "responses", key);

        AssertSameSet(expected.Responses.Select(response => response.Status), Names(responses), $"{key} response statuses");

        foreach (var response in expected.Responses)
        {
            var context = $"{key} response {response.Status}";
            var declared = Resolve(Member(responses, response.Status, context), context);

            if (response.MediaType is null)
            {
                Assert.False(
                    declared.TryGetProperty("content", out var unexpected),
                    $"{context} declares the content {Raw(unexpected)}, but the contract gives it no body.");
                continue;
            }

            var content = Member(declared, "content", context);
            AssertSameSet([response.MediaType], Names(content), $"{context} media types");

            var schemaContext = $"{context} {response.MediaType} schema";
            var schema = Member(Member(content, response.MediaType, context), "schema", schemaContext);
            if (response.IsArray)
            {
                var array = Resolve(schema, schemaContext);
                AssertExactType(array, "array", schemaContext);
                AssertRef(Member(array, "items", schemaContext), response.Schema!, $"{schemaContext} items");
            }
            else
            {
                AssertRef(schema, response.Schema!, schemaContext);
            }
        }
    }

    [Theory]
    [MemberData(nameof(OperationKeys))]
    public void Only_the_create_201_and_the_write_503_responses_declare_headers(string key)
    {
        var expected = ExpectedOf(key);
        var responses = Member(OperationOf(expected), "responses", key);

        // Every declared response is judged, an unexpected status included: it may declare no header either.
        foreach (var declaredResponse in responses.EnumerateObject())
        {
            var context = $"{key} response {declaredResponse.Name}";
            var wanted = expected.Responses.FirstOrDefault(response => response.Status == declaredResponse.Name)?.Headers ?? [];
            var response = Resolve(declaredResponse.Value, context);
            var hasHeaders = response.TryGetProperty("headers", out var headers);
            Assert.True(!hasHeaders || headers.ValueKind == JsonValueKind.Object, $"{context}: headers is {Raw(headers)}, not an object.");

            // Header names compare ignoring case, as HTTP does, so no spelling of Location or Save-Outcome slips by.
            AssertSameSet(
                wanted.Select(header => header.Name),
                hasHeaders ? Names(headers) : [],
                $"{context} headers",
                StringComparer.OrdinalIgnoreCase);

            foreach (var header in wanted)
            {
                var headerContext = $"{context} header {header.Name}";
                var declared = Resolve(Member(headers, header.Name, headerContext), headerContext);
                var required = RequiredOf(declared, headerContext);
                Assert.True(
                    required == header.Required,
                    $"{headerContext}: required is {required.ToString().ToLowerInvariant()}, expected {header.Required.ToString().ToLowerInvariant()}.");

                var schemaContext = $"{headerContext} schema";
                var schema = Resolve(Member(declared, "schema", headerContext), schemaContext);
                AssertExactType(schema, "string", schemaContext);
                if (header.Enum is null)
                {
                    Assert.False(schema.TryGetProperty("enum", out var values), $"{schemaContext}: declares the enum {Raw(values)}, expected none.");
                }
                else
                {
                    AssertSameSet(header.Enum, EnumStrings(schema, schemaContext), $"{schemaContext} enum");
                }
            }
        }
    }


    // ---------------------------------------------------------------- schemas

    [Fact]
    public void The_components_hold_only_the_contract_schemas()
    {
        var actual = Names(ComponentSchemas);

        // The framework's problem types would mean some response escaped the application's one problem shape.
        Assert.DoesNotContain("ProblemDetails", actual);
        Assert.DoesNotContain("HttpValidationProblemDetails", actual);

        var allowed = ContractSchemas.Select(schema => schema.Name).ToHashSet(StringComparer.Ordinal);
        var unexpected = actual.Where(name => !allowed.Contains(name)).ToArray();
        Assert.True(unexpected.Length == 0, $"components.schemas holds schemas outside the contract: [{string.Join(", ", unexpected)}].");

        var missing = ContractSchemas.Where(schema => !schema.Optional && !actual.Contains(schema.Name, StringComparer.Ordinal))
            .Select(schema => schema.Name)
            .ToArray();
        Assert.True(missing.Length == 0, $"components.schemas lacks contract schemas: [{string.Join(", ", missing)}].");
    }

    [Theory]
    [MemberData(nameof(SchemaNames))]
    public void Each_contract_schema_has_exactly_its_members_types_and_required_set(string name)
    {
        var expected = ContractSchemas.Single(schema => schema.Name == name);
        var context = $"schema {name}";

        if (!ComponentSchemas.TryGetProperty(name, out var schema))
        {
            // Absence is allowed only for the schemas the generator may inline; their inline uses are judged by the
            // schemas that hold them.
            Assert.True(expected.Optional, $"{context}: components.schemas has no such schema.");
            return;
        }

        AssertShape(schema, expected.Shape, context);
    }

    // ---------------------------------------------------------------- 415 on the four body operations

    [Fact]
    public async Task Every_body_operation_answers_a_non_JSON_body_with_the_same_unsupported_media_type_problem()
    {
        var store = fixture.Store;
        var client = fixture.Host.Client;
        var writesBefore = store.WriteCalls.Count;
        var active = store.Records(FakeForms.RecordsViewId).First(record => record.RecStatus == 1);
        var typedRecords = $"/api/forms/{FakeForms.TypedViewId}/records";
        var createBody = $$$"""{"values":{"{{{FakeForms.TextField}}}":"text"}}""";

        // Each body is a valid request for its operation, so only the content type can reject it.
        (string Operation, HttpMethod Method, string Path, string Body)[] requests =
        [
            ($"POST {RecordsPath}", HttpMethod.Post, typedRecords, createBody),
            (
                $"PUT {RecordPath}",
                HttpMethod.Put,
                $"/api/forms/{FakeForms.RecordsViewId}/records/{Uri.EscapeDataString(active.GlobalRecordId)}",
                $$$"""{"values":{"{{{FakeForms.Name}}}":"text"}}"""),
            (
                $"POST {SearchPath}",
                HttpMethod.Post,
                $"{typedRecords}/search",
                $$"""{"criteria":[{"field":"{{FakeForms.TextField}}","value":"text"}]}"""),
            (
                $"POST {FieldEventPath}",
                HttpMethod.Post,
                $"/api/forms/{FakeForms.TypedViewId}/checkcode/field-event",
                $$$"""{"event":"FieldBefore","fieldName":"{{{FakeForms.TextField}}}","values":{}}"""),
        ];

        // Routing's Accepts check rejects text/plain before any handler runs.
        var bodies = new List<(string Source, JsonElement Problem)>();
        foreach (var (operation, method, path, body) in requests)
        {
            using var response = await ContractHttp.SendAsync(client, method, path, ContractHttp.Text(body));
            bodies.Add(($"{operation} (text/plain)", await AssertUnsupportedMediaTypeAsync(response, operation)));
        }

        // A body with no Content-Type passes routing and is rejected by the body reader instead. The handler answers
        // a non-integer viewId before it reads the body, so a 404 on that route proves the request reached the handler.
        using (var probe = await ContractHttp.SendAsync(client, HttpMethod.Post, "/api/forms/abc/records", Untyped(createBody)))
        {
            await ProblemAssert.AssertProblemAsync(probe, StatusCodes.Status404NotFound, ProblemCodes.FormNotFound);
        }

        using (var response = await ContractHttp.SendAsync(client, HttpMethod.Post, typedRecords, Untyped(createBody)))
        {
            bodies.Add(($"POST {RecordsPath} (no Content-Type)", await AssertUnsupportedMediaTypeAsync(response, $"POST {RecordsPath}")));
        }

        var (referenceSource, reference) = bodies[0];
        var referenceMembers = reference.EnumerateObject().ToArray();
        foreach (var (source, problem) in bodies.Skip(1))
        {
            var members = problem.EnumerateObject().ToArray();
            Assert.True(
                members.Select(member => member.Name).SequenceEqual(referenceMembers.Select(member => member.Name), StringComparer.Ordinal),
                $"{source} 415: members [{string.Join(", ", members.Select(member => member.Name))}] differ from those of {referenceSource}.");
            foreach (var member in referenceMembers)
            {
                var actual = problem.GetProperty(member.Name).GetRawText();
                Assert.True(
                    actual == member.Value.GetRawText(),
                    $"{source} 415 member {member.Name}: {actual} differs from {member.Value.GetRawText()} of {referenceSource}.");
            }
        }

        Assert.Equal(writesBefore, store.WriteCalls.Count);
    }

    private static async Task<JsonElement> AssertUnsupportedMediaTypeAsync(HttpResponseMessage response, string operation)
    {
        // The shared assertion fixes the status, content type, exact member set and catalog detail.
        var problem = await ProblemAssert.AssertProblemAsync(
            response, StatusCodes.Status415UnsupportedMediaType, ProblemCodes.UnsupportedMediaType);
        Assert.False(problem.TryGetProperty("errors", out var errors), $"{operation} 415: the problem carries errors {Raw(errors)}.");
        Assert.True(
            StringOf(problem, "detail", $"{operation} 415") == ProblemAssert.Detail(ProblemCodes.UnsupportedMediaType),
            $"{operation} 415: detail is not the unsupported_media_type sentence.");
        return problem;
    }

    // The request content with a body and a Content-Length but no Content-Type header.
    private static ByteArrayContent Untyped(string body) => new(Encoding.UTF8.GetBytes(body));


    // ---------------------------------------------------------------- the contract table

    private static ExpectedResponse Json(int status, string schema, params ExpectedHeader[] headers) =>
        new(StatusText(status), JsonMedia, schema, IsArray: false, headers);

    private static ExpectedResponse JsonArray(int status, string itemSchema) =>
        new(StatusText(status), JsonMedia, itemSchema, IsArray: true, []);

    private static ExpectedResponse NoContent(int status) => new(StatusText(status), null, null, IsArray: false, []);

    private static IEnumerable<ExpectedResponse> Problems(params int[] statuses) =>
        statuses.Select(status => new ExpectedResponse(StatusText(status), ProblemMedia, "ApiProblem", IsArray: false, []));

    // A write's commit can go unconfirmed, so its 503 documents the Save-Outcome marker; no other operation's does.
    private static IEnumerable<ExpectedResponse> WriteProblems(params int[] statuses) =>
        Problems(statuses).Select(response => response.Status == "503" ? response with { Headers = [SaveOutcome()] } : response);

    private static ExpectedHeader Location() => new(LocationHeader, Required: true, Enum: null);

    private static ExpectedHeader SaveOutcome() => new(SaveOutcomeHeader, Required: false, Enum: ["unknown"]);

    private static ExpectedParameter Query(string name, string type) => new(name, "query", Required: false, type);

    private static string StatusText(int status) => status.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static ExpectedSchema Required(string name, IReadOnlyList<MemberSpec> members) =>
        new(name, new ObjectShape(members), Optional: false);

    private static ExpectedSchema Optional(string name, IReadOnlyList<MemberSpec> members) =>
        new(name, new ObjectShape(members), Optional: true);

    private static ScalarShape Scalar(params string[] types) => new(types);

    private static ArrayShape ArrayOf(Shape items) => new(items, Nullable: false);

    private static RefShape RefTo(string name) => new(name);

    private static MemberSpec[] FormDefinitionMembers() =>
    [
        new("viewId", Int),
        new("name", Text),
        new("pages", ArrayOf(RefTo("PageDef"))),
        new("gridColumns", ArrayOf(Text)),
        new("unsupportedCheckCode", ArrayOf(RefTo("Diagnostic"))),
    ];

    private static MemberSpec[] RecordIdentity() =>
        [new("globalRecordId", Text), new("uniqueKey", Int), new("recStatus", RecStatus)];

    private static ExpectedOperation ExpectedOf(string key) =>
        Operations.SingleOrDefault(operation => operation.Key == key)
        ?? throw new ArgumentOutOfRangeException(nameof(key), key, "The operation is not in the contract table.");

    // ---------------------------------------------------------------- reading the document

    private JsonElement OperationOf(ExpectedOperation expected)
    {
        var pathItem = Member(Paths, expected.Path, $"{expected.Key}: paths");
        return Member(pathItem, expected.Method.ToLowerInvariant(), $"{expected.Key}: path item {expected.Path}");
    }

    // The operation's parameters plus those of its path item that it does not override, as OpenAPI applies them.
    private List<(string In, string Name, JsonElement Element)> EffectiveParameters(ExpectedOperation expected)
    {
        var operationParameters = ParametersOf(OperationOf(expected), expected.Key);
        var pathParameters = ParametersOf(Member(Paths, expected.Path, $"{expected.Key}: paths"), $"{expected.Key} path item");
        var effective = new List<(string In, string Name, JsonElement Element)>(operationParameters);
        effective.AddRange(pathParameters.Where(inherited =>
            !operationParameters.Any(own => own.In == inherited.In && own.Name == inherited.Name)));
        return effective;
    }

    private List<(string In, string Name, JsonElement Element)> ParametersOf(JsonElement owner, string context)
    {
        var parameters = new List<(string In, string Name, JsonElement Element)>();
        if (!owner.TryGetProperty("parameters", out var list))
        {
            return parameters;
        }

        Assert.True(list.ValueKind == JsonValueKind.Array, $"{context}: parameters is {Raw(list)}, not an array.");
        foreach (var item in list.EnumerateArray())
        {
            var parameter = Resolve(item, $"{context} parameter");
            parameters.Add((StringOf(parameter, "in", $"{context} parameter"), StringOf(parameter, "name", $"{context} parameter"), parameter));
        }

        return parameters;
    }

    // OpenAPI: a parameter or header without "required" is not required.
    private static bool RequiredOf(JsonElement element, string context)
    {
        if (!element.TryGetProperty("required", out var required))
        {
            return false;
        }

        Assert.True(
            required.ValueKind is JsonValueKind.True or JsonValueKind.False,
            $"{context}: required is {Raw(required)}, not a boolean.");
        return required.ValueKind == JsonValueKind.True;
    }

    // Follows "$ref" members to their components, for schemas, parameters, request bodies, responses and headers.
    private JsonElement Resolve(JsonElement element, string context)
    {
        var current = element;
        for (var depth = 0; depth < MaxReferenceDepth; depth++)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty("$ref", out var reference))
            {
                return current;
            }

            Assert.True(reference.ValueKind == JsonValueKind.String, $"{context}: $ref is {Raw(reference)}, not a string.");
            var target = reference.GetString()!;
            if (!TryResolveReference(target, out current))
            {
                throw new XunitException($"{context}: $ref {target} names no component of the document.");
            }
        }

        throw new XunitException($"{context}: $ref chain is deeper than {MaxReferenceDepth}.");
    }

    // Resolves "#/components/<kind>/<name>"; any other reference, an external one included, does not resolve.
    private bool TryResolveReference(string reference, out JsonElement target)
    {
        target = default;
        if (!reference.StartsWith(ComponentRefPrefix, StringComparison.Ordinal)
            || !Root.TryGetProperty("components", out var components))
        {
            return false;
        }

        var parts = reference[ComponentRefPrefix.Length..].Split('/');
        if (parts.Length != 2)
        {
            return false;
        }

        // JSON Pointer escapes: ~1 is "/" and ~0 is "~", decoded in that order.
        var kind = parts[0].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        var name = parts[1].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        return components.TryGetProperty(kind, out var group)
            && group.ValueKind == JsonValueKind.Object
            && group.TryGetProperty(name, out target);
    }

    private static void CollectReferences(JsonElement element, string pointer, Action<string, string> report)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var member in element.EnumerateObject())
                {
                    if (member.Name == "$ref" && member.Value.ValueKind == JsonValueKind.String)
                    {
                        report(pointer, member.Value.GetString()!);
                    }
                    else
                    {
                        CollectReferences(member.Value, $"{pointer}/{member.Name}", report);
                    }
                }

                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    CollectReferences(item, $"{pointer}/{index++}", report);
                }

                break;
        }
    }

    private static JsonElement Member(JsonElement element, string name, string context)
    {
        Assert.True(element.ValueKind == JsonValueKind.Object, $"{context}: is {Raw(element)}, not an object.");
        Assert.True(element.TryGetProperty(name, out var member), $"{context}: has no member '{name}'.");
        return member;
    }

    private static string StringOf(JsonElement element, string name, string context)
    {
        var member = Member(element, name, context);
        Assert.True(member.ValueKind == JsonValueKind.String, $"{context}.{name}: is {Raw(member)}, not a string.");
        return member.GetString()!;
    }

    private static string[] Names(JsonElement element)
    {
        Assert.True(element.ValueKind == JsonValueKind.Object, $"Expected an object, found {Raw(element)}.");
        return element.EnumerateObject().Select(member => member.Name).ToArray();
    }

    private static string Raw(JsonElement element) =>
        element.ValueKind == JsonValueKind.Undefined ? "(absent)" : element.GetRawText();

    private static void AssertSameSet(
        IEnumerable<string> expected,
        IEnumerable<string> actual,
        string context,
        StringComparer? comparer = null)
    {
        comparer ??= StringComparer.Ordinal;
        var wanted = expected.ToList();
        var found = actual.ToList();
        var missing = wanted.Except(found, comparer).ToArray();
        var unexpected = found.Except(wanted, comparer).ToArray();
        var duplicated = found.GroupBy(item => item, comparer).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        Assert.True(
            missing.Length == 0 && unexpected.Length == 0 && duplicated.Length == 0,
            $"{context}: missing [{string.Join(", ", missing)}]; unexpected [{string.Join(", ", unexpected)}]; "
            + $"duplicated [{string.Join(", ", duplicated)}].");
    }


    // ---------------------------------------------------------------- judging schemas

    private void AssertRef(JsonElement schema, string name, string context)
    {
        var expected = SchemaRefPrefix + name;
        Assert.True(
            schema.ValueKind == JsonValueKind.Object
            && schema.TryGetProperty("$ref", out var reference)
            && reference.ValueKind == JsonValueKind.String
            && reference.GetString() == expected,
            $"{context}: expected {{\"$ref\": \"{expected}\"}}, found {Raw(schema)}.");
        Resolve(schema, context);
    }

    // The schema's "type" is exactly this one name, not a union, and a numeric type carries no string pattern.
    private static void AssertExactType(JsonElement schema, string type, string context)
    {
        var hasType = schema.TryGetProperty("type", out var actual);
        Assert.True(
            hasType && actual.ValueKind == JsonValueKind.String && actual.GetString() == type,
            $"{context}: type is {Raw(actual)}, expected exactly \"{type}\" (a string, not an array).");
        Assert.False(
            schema.TryGetProperty("oneOf", out _) || schema.TryGetProperty("anyOf", out _),
            $"{context}: is a oneOf/anyOf union, expected the single type \"{type}\".");
        AssertNoNumericPattern(schema, [type], context);
    }

    // With numbers read from strings the generator adds a string pattern to every numeric schema.
    private static void AssertNoNumericPattern(JsonElement schema, IReadOnlyCollection<string> types, string context)
    {
        if (types.Contains("integer") || types.Contains("number"))
        {
            Assert.False(
                schema.TryGetProperty("pattern", out var pattern),
                $"{context}: a numeric schema declares the pattern {Raw(pattern)}, so it would accept numbers as strings.");
        }
    }

    private void AssertShape(JsonElement schema, Shape shape, string context)
    {
        switch (shape)
        {
            case ScalarShape scalar:
                AssertScalar(schema, scalar, context);
                break;
            case RefShape reference:
                AssertRef(schema, reference.Name, context);
                break;
            case ArrayShape array:
                AssertArray(schema, array, context);
                break;
            case StringEnumShape stringEnum:
                AssertStringEnum(schema, stringEnum, context);
                break;
            case IntegerEnumShape integerEnum:
                AssertIntegerEnum(schema, integerEnum, context);
                break;
            case MapShape map:
                AssertMap(schema, map, context);
                break;
            case ObjectShape objectShape:
                AssertObject(schema, objectShape, context);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, "The expected shape is not known.");
        }
    }

    private void AssertScalar(JsonElement schema, ScalarShape shape, string context)
    {
        var resolved = Resolve(schema, context);
        AssertSameSet(shape.Types, TypesOf(resolved, context), $"{context} types");
        if (shape.Types.Count == 1)
        {
            AssertExactType(resolved, shape.Types[0], context);
        }

        AssertNoNumericPattern(resolved, [.. shape.Types], context);
        Assert.False(resolved.TryGetProperty("enum", out var values), $"{context}: declares the enum {Raw(values)}, expected any value of its types.");
        Assert.False(resolved.TryGetProperty("const", out var constant), $"{context}: declares the const {Raw(constant)}, expected any value of its types.");
    }

    private void AssertArray(JsonElement schema, ArrayShape shape, string context)
    {
        var resolved = Resolve(schema, context);
        string[] expected = shape.Nullable ? ["array", "null"] : ["array"];
        AssertSameSet(expected, TypesOf(resolved, context), $"{context} types");
        if (!shape.Nullable)
        {
            AssertExactType(resolved, "array", context);
        }

        var core = NonNullBranch(resolved, context);
        AssertShape(Member(core, "items", context), shape.Items, $"{context}[]");
    }

    private void AssertStringEnum(JsonElement schema, StringEnumShape shape, string context)
    {
        var resolved = Resolve(schema, context);
        AssertExactType(resolved, "string", context);
        AssertSameSet(shape.Values, EnumStrings(resolved, context), $"{context} enum");
    }

    private void AssertIntegerEnum(JsonElement schema, IntegerEnumShape shape, string context)
    {
        var resolved = Resolve(schema, context);
        AssertExactType(resolved, "integer", context);
        var values = Member(resolved, "enum", context);
        Assert.True(values.ValueKind == JsonValueKind.Array, $"{context}: enum is {Raw(values)}, not an array.");
        var actual = values.EnumerateArray()
            .Select(value =>
            {
                Assert.True(
                    value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
                    $"{context}: the enum value {Raw(value)} is not an integer.");
                return value.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture);
            })
            .ToArray();
        AssertSameSet(shape.Values.Select(value => value.ToString(System.Globalization.CultureInfo.InvariantCulture)), actual, $"{context} enum");
    }

    private void AssertMap(JsonElement schema, MapShape shape, string context)
    {
        var resolved = Resolve(schema, context);
        AssertExactType(resolved, "object", context);
        Assert.True(
            !resolved.TryGetProperty("properties", out var properties)
            || (properties.ValueKind == JsonValueKind.Object && !properties.EnumerateObject().Any()),
            $"{context}: a map declares the fixed members {Raw(properties)}.");

        var entries = Member(resolved, "additionalProperties", context);
        Assert.True(
            entries.ValueKind == JsonValueKind.Object,
            $"{context}: additionalProperties is {Raw(entries)}, expected a schema for the entry values.");
        AssertShape(entries, shape.Values, $"{context}{{*}}");
    }

    private void AssertObject(JsonElement schema, ObjectShape shape, string context)
    {
        var resolved = Resolve(schema, context);
        AssertExactType(resolved, "object", context);

        var properties = Member(resolved, "properties", context);
        AssertSameSet(shape.Members.Select(member => member.Name), Names(properties), $"{context} members");

        var required = new List<string>();
        if (resolved.TryGetProperty("required", out var list))
        {
            Assert.True(list.ValueKind == JsonValueKind.Array, $"{context}: required is {Raw(list)}, not an array.");
            foreach (var item in list.EnumerateArray())
            {
                Assert.True(item.ValueKind == JsonValueKind.String, $"{context}: required holds {Raw(item)}, not a member name.");
                required.Add(item.GetString()!);
            }
        }

        AssertSameSet(
            shape.Members.Where(member => !member.Optional).Select(member => member.Name),
            required,
            $"{context} required members");

        foreach (var member in shape.Members)
        {
            var memberContext = $"{context}.{member.Name}";
            var memberSchema = properties.GetProperty(member.Name);

            // openapi-typescript makes a member with a default non-optional, so includeDeleted?: boolean depends on it.
            Assert.False(
                memberSchema.TryGetProperty("default", out var defaultValue),
                $"{memberContext}: declares the default {Raw(defaultValue)}; the contract members have none.");
            AssertShape(memberSchema, member.Shape, memberContext);
        }
    }

    // The type names a schema admits: its "type" (a name or an array of names) and those of its oneOf/anyOf branches.
    private HashSet<string> TypesOf(JsonElement resolved, string context)
    {
        var types = new HashSet<string>(StringComparer.Ordinal);
        if (resolved.TryGetProperty("type", out var type))
        {
            if (type.ValueKind == JsonValueKind.String)
            {
                types.Add(type.GetString()!);
            }
            else
            {
                Assert.True(type.ValueKind == JsonValueKind.Array, $"{context}: type is {Raw(type)}, neither a name nor an array of names.");
                foreach (var name in type.EnumerateArray())
                {
                    Assert.True(name.ValueKind == JsonValueKind.String, $"{context}: type holds {Raw(name)}, not a type name.");
                    types.Add(name.GetString()!);
                }
            }
        }

        foreach (var combinator in Combinators)
        {
            if (resolved.TryGetProperty(combinator, out var branches))
            {
                Assert.True(branches.ValueKind == JsonValueKind.Array, $"{context}: {combinator} is {Raw(branches)}, not an array.");
                foreach (var branch in branches.EnumerateArray())
                {
                    types.UnionWith(TypesOf(Resolve(branch, $"{context} {combinator}"), $"{context} {combinator}"));
                }
            }
        }

        return types;
    }

    // For a union written as oneOf/anyOf, its one branch that is not "null"; otherwise the schema itself.
    private JsonElement NonNullBranch(JsonElement resolved, string context)
    {
        var branches = new List<JsonElement>();
        foreach (var combinator in Combinators)
        {
            if (resolved.TryGetProperty(combinator, out var list) && list.ValueKind == JsonValueKind.Array)
            {
                branches.AddRange(list.EnumerateArray().Select(branch => Resolve(branch, $"{context} {combinator}")));
            }
        }

        if (branches.Count == 0)
        {
            return resolved;
        }

        var nonNull = branches.Where(branch => !TypesOf(branch, context).SetEquals(["null"])).ToArray();
        Assert.True(nonNull.Length == 1, $"{context}: the union has {nonNull.Length} non-null branches, expected one.");
        return nonNull[0];
    }

    private static string[] EnumStrings(JsonElement schema, string context)
    {
        var values = Member(schema, "enum", context);
        Assert.True(values.ValueKind == JsonValueKind.Array, $"{context}: enum is {Raw(values)}, not an array.");
        return values.EnumerateArray()
            .Select(value =>
            {
                Assert.True(value.ValueKind == JsonValueKind.String, $"{context}: the enum value {Raw(value)} is not a string.");
                return value.GetString()!;
            })
            .ToArray();
    }

    // ---------------------------------------------------------------- expectation types

    private sealed record ExpectedOperation(
        string Method,
        string Path,
        string? Body,
        IReadOnlyList<ExpectedParameter> Query,
        IReadOnlyList<ExpectedResponse> Responses)
    {
        public string Key => $"{Method} {Path}";

        // Path parameters in template order, typed by name, then the query parameters.
        public IReadOnlyList<ExpectedParameter> Parameters =>
        [
            .. Path.Split('/')
                .Where(segment => segment.StartsWith('{') && segment.EndsWith('}'))
                .Select(segment => segment[1..^1])
                .Select(name => new ExpectedParameter(name, "path", Required: true, PathParameterTypes[name])),
            .. Query,
        ];
    }

    private sealed record ExpectedParameter(string Name, string In, bool Required, string Type);

    private sealed record ExpectedResponse(
        string Status,
        string? MediaType,
        string? Schema,
        bool IsArray,
        IReadOnlyList<ExpectedHeader> Headers);

    private sealed record ExpectedHeader(string Name, bool Required, IReadOnlyList<string>? Enum);

    private sealed record ExpectedSchema(string Name, Shape Shape, bool Optional);

    private sealed record MemberSpec(string Name, Shape Shape, bool Optional = false);

    private abstract record Shape;

    // Any value of exactly these JSON Schema types, written as a type array or as oneOf/anyOf branches.
    private sealed record ScalarShape(IReadOnlyList<string> Types) : Shape;

    // A "$ref" to the named component schema, which the schema theory judges on its own.
    private sealed record RefShape(string Name) : Shape;

    private sealed record ArrayShape(Shape Items, bool Nullable) : Shape;

    private sealed record StringEnumShape(IReadOnlyList<string> Values) : Shape;

    private sealed record IntegerEnumShape(IReadOnlyList<int> Values) : Shape;

    // An object of arbitrary keys whose values all have one shape.
    private sealed record MapShape(Shape Values) : Shape;

    // An object with exactly these members, inline or a component.
    private sealed record ObjectShape(IReadOnlyList<MemberSpec> Members) : Shape;
}
