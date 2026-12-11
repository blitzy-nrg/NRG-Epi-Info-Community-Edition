using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Nodes;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace EpiInfo.Api.OpenApi;

/// <summary>
/// Makes each operation of the OpenAPI document describe the exact route, query, body and header contract of the
/// API, so that the client generated from the document takes typed parameters and sees the headers it relies on.
/// </summary>
/// <remarks>
/// <para>
/// The handlers bind every route value as a string and read the query from the request, so that
/// <c>Http/QueryParameters.cs</c> alone decides how a malformed value is answered. The inferred document therefore
/// shows string path parameters and no query parameters at all. This transformer replaces every path and query
/// parameter with the contract's: <c>viewId</c> and <c>position</c> are required 32-bit integers and
/// <c>globalRecordId</c> a required string, in route-template order; <c>page</c> and <c>pageSize</c> are optional
/// 32-bit integers, <c>includeDeleted</c> an optional boolean and <c>q</c> an optional string, on the read routes
/// that parse them.
/// </para>
/// <para>
/// It also marks the request body of the four body routes as required, adds the required <c>Location</c> header to
/// the 201 of a record create, and adds the optional <c>Save-Outcome</c> header, whose only value is
/// <c>unknown</c>, to the 503 of the three record writes, the only operations whose commit can go unconfirmed.
/// </para>
/// <para>
/// Responses, request-body content and media types come from the endpoint metadata and are never added or
/// changed here. An operation that lacks a body or a response this transformer must decorate, or a route
/// parameter it has no type for, makes document generation fail, so the document cannot silently drift from the
/// endpoints. The class holds no state, can be shared across threads, and gives the same result when applied to
/// one operation twice.
/// </para>
/// </remarks>
public sealed class ContractOperationTransformer : IOpenApiOperationTransformer
{
    /// <summary>The header of a record create's 201 response that holds the created record's URL.</summary>
    public const string LocationHeader = "Location";

    /// <summary>
    /// The header of a record write's 503 response that marks an unconfirmed commit; the same name the
    /// exception-mapping middleware writes through <see cref="ApiProblem.WriteAsync"/>.
    /// </summary>
    public const string SaveOutcomeHeader = ApiProblem.SaveOutcomeHeader;

    /// <summary>The only documented value of <see cref="SaveOutcomeHeader"/>.</summary>
    public const string SaveOutcomeUnknown = ApiProblem.SaveOutcomeUnknown;

    /// <summary>The fixed description of the <see cref="LocationHeader"/> header.</summary>
    internal const string LocationDescription = "URL of the created record.";

    /// <summary>The fixed description of the <see cref="SaveOutcomeHeader"/> header.</summary>
    internal const string SaveOutcomeDescription =
        "Present with the value unknown when the database did not confirm the save.";

    private const string Int32Format = "int32";

    private const string CreatedStatus = "201";

    private const string ServiceUnavailableStatus = "503";

    // Normalised relative paths: no leading slash, no query part, each route parameter written as {name}.
    private const string RecordsPath = "api/forms/{viewId}/records";
    private const string CountPath = "api/forms/{viewId}/records/count";
    private const string AtPath = "api/forms/{viewId}/records/at/{position}";
    private const string RecordPath = "api/forms/{viewId}/records/{globalRecordId}";
    private const string SearchPath = "api/forms/{viewId}/records/search";
    private const string FieldEventPath = "api/forms/{viewId}/checkcode/field-event";

    // Document the keys QueryParameters reads so a binder rename also changes the document.
    // OpenApiDocumentTests asserts the literal query names; npm run lint (node scripts/openapi.mjs check)
    // fails if the committed web/openapi/openapi.json differs from a freshly generated document.
    private const string PageKey = QueryParameters.PageKey;
    private const string PageSizeKey = QueryParameters.PageSizeKey;
    private const string IncludeDeletedKey = QueryParameters.IncludeDeletedKey;
    private const string QKey = QueryParameters.QKey;

    private enum ValueKind
    {
        Int32,
        Boolean,
        String,
    }

    // Matched ordinally: the name written in the document must equal the template's placeholder exactly.
    private static readonly FrozenDictionary<string, ValueKind> RouteParameterKinds =
        new Dictionary<string, ValueKind>(StringComparer.Ordinal)
        {
            ["viewId"] = ValueKind.Int32,
            ["position"] = ValueKind.Int32,
            ["globalRecordId"] = ValueKind.String,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    // Keyed by operation ("METHOD path"); each list is in the order the parameters are written.
    private static readonly FrozenDictionary<string, ImmutableArray<(string Name, ValueKind Kind)>> QueryTable =
        new Dictionary<string, ImmutableArray<(string Name, ValueKind Kind)>>(StringComparer.OrdinalIgnoreCase)
        {
            [OperationKey(HttpMethods.Get, RecordsPath)] =
            [
                (PageKey, ValueKind.Int32),
                (PageSizeKey, ValueKind.Int32),
                (IncludeDeletedKey, ValueKind.Boolean),
                (QKey, ValueKind.String),
            ],
            [OperationKey(HttpMethods.Get, CountPath)] = [(IncludeDeletedKey, ValueKind.Boolean)],
            [OperationKey(HttpMethods.Get, AtPath)] = [(IncludeDeletedKey, ValueKind.Boolean)],
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // The operations that read a JSON body through JsonBodyReader and declare it with Accepts<T>.
    private static readonly FrozenSet<string> BodyOperations = new[]
    {
        OperationKey(HttpMethods.Post, RecordsPath),
        OperationKey(HttpMethods.Put, RecordPath),
        OperationKey(HttpMethods.Post, SearchPath),
        OperationKey(HttpMethods.Post, FieldEventPath),
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string CreateOperation = OperationKey(HttpMethods.Post, RecordsPath);

    // Only a write can end with a commit the database did not confirm; search, field events and reads never do.
    private static readonly FrozenSet<string> SaveOutcomeOperations = new[]
    {
        OperationKey(HttpMethods.Post, RecordsPath),
        OperationKey(HttpMethods.Put, RecordPath),
        OperationKey(HttpMethods.Delete, RecordPath),
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Replaces the path and query parameters of <paramref name="operation"/> with the contract's, and marks its
    /// body and decorates its responses where the contract requires it.
    /// </summary>
    /// <param name="operation">The operation the generator built from the endpoint metadata.</param>
    /// <param name="context">The operation's API description, whose method and relative path select the rules.</param>
    /// <param name="cancellationToken">Not observed; the transformation does no I/O.</param>
    /// <returns>A completed task.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="operation"/> or <paramref name="context"/> is null.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The route has a parameter with no contract type, a body operation has no request body, or a response this
    /// transformer decorates is not declared.
    /// </exception>
    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(context);

        string method = (context.Description.HttpMethod ?? string.Empty).ToUpperInvariant();
        string path = NormalisePath(context.Description.RelativePath, out List<string> routeParameterNames);
        string key = OperationKey(method, path);

        RebuildParameters(operation, key, routeParameterNames);

        if (BodyOperations.Contains(key))
        {
            RequireBody(operation, key).Required = true;
        }

        if (string.Equals(key, CreateOperation, StringComparison.OrdinalIgnoreCase))
        {
            SetHeader(RequireResponse(operation, CreatedStatus, key), LocationHeader, CreateLocationHeader());
        }

        if (SaveOutcomeOperations.Contains(key))
        {
            SetHeader(
                RequireResponse(operation, ServiceUnavailableStatus, key),
                SaveOutcomeHeader,
                CreateSaveOutcomeHeader());
        }

        return Task.CompletedTask;
    }

    private static string OperationKey(string method, string path) => method + " " + path;

    // Returns the relative path with no leading slash or query suffix and collects route parameter names in
    // template order. Only a '?' outside a parameter starts the query. Each parameter is reduced to {name},
    // dropping catch-all markers, constraints, defaults and optional markers. Doubled braces are literals.
    private static string NormalisePath(string? relativePath, out List<string> routeParameterNames)
    {
        routeParameterNames = [];
        string path = (relativePath ?? string.Empty).TrimStart('/');
        var normalised = new StringBuilder(path.Length);
        int index = 0;
        while (index < path.Length)
        {
            char current = path[index];
            if (current == '?')
            {
                break;
            }

            bool doubled = index + 1 < path.Length && path[index + 1] == current;
            if ((current == '{' || current == '}') && doubled)
            {
                normalised.Append(current, 2);
                index += 2;
                continue;
            }

            int close = current == '{' ? FindParameterEnd(path, index + 1) : -1;
            if (close < 0)
            {
                normalised.Append(current);
                index++;
                continue;
            }

            string name = ParameterName(path.AsSpan(index + 1, close - index - 1));
            routeParameterNames.Add(name);
            normalised.Append('{').Append(name).Append('}');
            index = close + 1;
        }

        return normalised.ToString();
    }

    private static int FindParameterEnd(string path, int start)
    {
        int close = path.IndexOf('}', start);
        while (close >= 0 && close + 1 < path.Length && path[close + 1] == '}')
        {
            close = path.IndexOf('}', close + 2);
        }

        return close;
    }

    private static string ParameterName(ReadOnlySpan<char> placeholder)
    {
        ReadOnlySpan<char> name = placeholder.TrimStart('*');
        int end = name.IndexOfAny(':', '=', '?');
        return (end >= 0 ? name[..end] : name).ToString();
    }

    // Rebuilt from scratch on every call, so whatever inference produced (string route values, or a parameter the
    // handler never binds) cannot survive, and a second application yields the same list.
    private static void RebuildParameters(OpenApiOperation operation, string key, List<string> routeParameterNames)
    {
        var parameters = new List<IOpenApiParameter>();
        foreach (string name in routeParameterNames)
        {
            if (!RouteParameterKinds.TryGetValue(name, out ValueKind kind))
            {
                throw new InvalidOperationException($"Unexpected route parameter '{name}' in {key}.");
            }

            parameters.Add(new OpenApiParameter
            {
                Name = name,
                In = ParameterLocation.Path,
                Required = true,
                Schema = CreateSchema(kind),
            });
        }

        if (QueryTable.TryGetValue(key, out ImmutableArray<(string Name, ValueKind Kind)> query))
        {
            // Optional and non-null: no default and no null type, so the client sees each as `name?: T`.
            foreach ((string name, ValueKind kind) in query)
            {
                parameters.Add(new OpenApiParameter
                {
                    Name = name,
                    In = ParameterLocation.Query,
                    Required = false,
                    Schema = CreateSchema(kind),
                });
            }
        }

        if (operation.Parameters is { } inferred)
        {
            foreach (IOpenApiParameter parameter in inferred)
            {
                if (parameter.In is not (ParameterLocation.Path or ParameterLocation.Query))
                {
                    parameters.Add(parameter);
                }
            }
        }

        // Null rather than an empty list, so no empty parameters array is written.
        operation.Parameters = parameters.Count > 0 ? parameters : null;
    }

    private static OpenApiSchema CreateSchema(ValueKind kind) => kind switch
    {
        ValueKind.Int32 => new OpenApiSchema { Type = JsonSchemaType.Integer, Format = Int32Format },
        ValueKind.Boolean => new OpenApiSchema { Type = JsonSchemaType.Boolean },
        ValueKind.String => new OpenApiSchema { Type = JsonSchemaType.String },
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The parameter value kind is not known."),
    };

    private static OpenApiRequestBody RequireBody(OpenApiOperation operation, string key)
    {
        if (operation.RequestBody is OpenApiRequestBody body)
        {
            return body;
        }

        throw new InvalidOperationException(
            $"The operation {key} has no request body; declare it with Accepts<T>(\"application/json\").");
    }

    private static OpenApiResponse RequireResponse(OpenApiOperation operation, string status, string key)
    {
        if (operation.Responses is { } responses
            && responses.TryGetValue(status, out IOpenApiResponse? declared)
            && declared is OpenApiResponse response)
        {
            return response;
        }

        throw new InvalidOperationException(
            $"The operation {key} does not declare a {status} response; declare it with Produces.");
    }

    private static void SetHeader(OpenApiResponse response, string name, OpenApiHeader header)
    {
        response.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
        response.Headers[name] = header;
    }

    private static OpenApiHeader CreateLocationHeader() => new()
    {
        Description = LocationDescription,
        Required = true,
        Schema = new OpenApiSchema { Type = JsonSchemaType.String },
    };

    private static OpenApiHeader CreateSaveOutcomeHeader() => new()
    {
        Description = SaveOutcomeDescription,
        Required = false,
        Schema = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Enum = [JsonValue.Create(SaveOutcomeUnknown)],
        },
    };
}
