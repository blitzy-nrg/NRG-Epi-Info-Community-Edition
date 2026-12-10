using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using EpiInfo.Api.Endpoints;
using EpiInfo.Api.Errors;
using EpiInfo.Api.Http;
using EpiInfo.Domain.Contracts;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace EpiInfo.Api.OpenApi;

/// <summary>
/// Makes every component schema of the OpenAPI document describe the client's exact wire type, so that the types
/// <c>openapi-typescript</c> generates from the document are mutually assignable with the client's contract types.
/// </summary>
/// <remarks>
/// <para>
/// The generator infers schemas from the C# records, and several inferences differ from the exact types: enums
/// carry no <c>type</c>, <c>values</c> dictionaries allow any member type, members typed <see cref="object"/>
/// allow anything, <c>recStatus</c> is any integer, and a constructor default becomes a schema default. This
/// transformer corrects each of them:
/// </para>
/// <list type="bullet">
/// <item><description>Every member of a contract object is required, except <c>SearchRequest.includeDeleted</c>
/// and <c>ApiProblem.errors</c>, the only optional members.</description></item>
/// <item><description>Only the members of the exact types that admit null are nullable, as <c>[T, "null"]</c>.
/// </description></item>
/// <item><description><see cref="FieldType"/>, <see cref="DiagnosticSeverity"/> and the field-event name are
/// string enums, and <c>recStatus</c> is the integer enum <c>[0, 1]</c>.</description></item>
/// <item><description>Every <c>values</c> dictionary (and <c>assigned</c>) maps a field name to
/// <c>string | number | boolean | null</c>.</description></item>
/// </list>
/// <para>
/// Every rule is idempotent, because the generator visits a component once for each place that reaches it, as a
/// root, as an array item or as a member. The class holds no state and can be shared across threads.
/// </para>
/// </remarks>
public sealed class ContractSchemaTransformer : IOpenApiSchemaTransformer
{
    private const string DomainContractsNamespace = "EpiInfo.Domain.Contracts";

    private const string ApiContractsNamespace = "EpiInfo.Api.Contracts";

    private const string RecStatusMember = "recStatus";

    private const JsonSchemaType NumericTypes = JsonSchemaType.Integer | JsonSchemaType.Number;

    private const JsonSchemaType ScalarTypes =
        JsonSchemaType.String | JsonSchemaType.Number | JsonSchemaType.Boolean | JsonSchemaType.Null;

    /// <summary>The wire names of <see cref="FieldType"/>, in declaration order.</summary>
    internal static IReadOnlyList<string> FieldTypeNames { get; } =
        ["label", "group", "text", "multiline", "number", "date", "checkbox", "option", "legalValues", "unsupported"];

    /// <summary>The wire names of <see cref="DiagnosticSeverity"/>, in declaration order.</summary>
    internal static IReadOnlyList<string> DiagnosticSeverityNames { get; } = ["info", "warning", "error"];

    /// <summary>
    /// The accepted values of <c>FieldEventRequest.event</c>, taken from the names the request-shape check parses
    /// with, so the document and the parser cannot disagree.
    /// </summary>
    internal static IReadOnlyList<string> FieldEventWireNames { get; } =
        Array.AsReadOnly(Enum.GetValues<FieldEventName>().Select(FieldEventNames.ToWireName).ToArray());

    // A request or response may omit these members, so the schema's required set excludes them.
    // Every other member of a contract object is required. See MemberShapes for nullability.
    private static readonly FrozenSet<(Type DeclaringType, string Member)> OptionalMembers =
        new HashSet<(Type DeclaringType, string Member)>
        {
            (typeof(SearchRequest), "includeDeleted"),
            (typeof(ApiProblem), "errors"),
        }.ToFrozenSet();

    // Members whose exact type the generator cannot infer, keyed by declaring type and JSON member name. Every
    // other member of a contract object is non-nullable. recStatus is matched by name on any contract type.
    private static readonly FrozenDictionary<(Type DeclaringType, string Member), Action<OpenApiSchema>> MemberShapes =
        new Dictionary<(Type DeclaringType, string Member), Action<OpenApiSchema>>
        {
            [(typeof(FieldDef), "prompt")] = NullableString,
            [(typeof(FieldDef), "unsupportedType")] = NullableString,
            [(typeof(FieldDef), "options")] = NullableArray,
            [(typeof(FieldValidation), "maxLength")] = NullableInteger,
            [(typeof(FieldValidation), "pattern")] = NullableString,
            [(typeof(FieldValidation), "lower")] = NumberOrStringOrNull,
            [(typeof(FieldValidation), "upper")] = NumberOrStringOrNull,
            [(typeof(FieldOption), "value")] = StringOrNumber,
            [(typeof(Diagnostic), "line")] = NullableInteger,
            [(typeof(DialogMessage), "title")] = NullableString,
            [(typeof(SearchCriterion), "value")] = NullableString,
            [(typeof(FieldEventRequest), "event")] = FieldEventEnum,
            [(typeof(SearchRequest), "includeDeleted")] = OptionalBoolean,
            [(typeof(ApiProblem), "errors")] = ErrorsMap,
        }.ToFrozenDictionary();

    // Computed once, after the enum lists above it are initialised.
    private static readonly IReadOnlyList<string> EnumWireNameDrift = FindEnumWireNameDrift();

    /// <summary>
    /// Creates the transformer once the document's enum lists are known to match the API's wire format.
    /// </summary>
    /// <exception cref="InvalidOperationException">An enum list of the document differs from the names the API's
    /// JSON options write, or the options write an undefined enum value instead of rejecting it.</exception>
    public ContractSchemaTransformer()
    {
        // A renamed enum member or a changed enum converter can make the documented names differ from the wire
        // names. A converter can also write an undefined value as a number, which the string enums do not allow.
        // In either case, generating the document fails instead.
        if (EnumWireNameDrift.Count > 0)
        {
            throw new InvalidOperationException(
                "The OpenAPI enum lists differ from the API's JSON wire names: "
                + string.Join("; ", EnumWireNameDrift));
        }
    }

    /// <summary>
    /// Applies the contract rules to <paramref name="schema"/> in place.
    /// </summary>
    /// <param name="schema">The concrete schema the generator reached.</param>
    /// <param name="context">The type and, for a member schema, the member that produced the schema.</param>
    /// <param name="cancellationToken">Not observed; the transformation does no I/O.</param>
    /// <returns>A completed task.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schema"/> or <paramref name="context"/> is null.
    /// </exception>
    public Task TransformAsync(
        OpenApiSchema schema,
        OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(context);

        // Route and query parameter schemas belong to ContractOperationTransformer. A request body also arrives
        // with a parameter description, whose source is Body, and its schemas are contract schemas like any other,
        // so only non-body parameters are skipped.
        if (context.ParameterDescription is { } parameter && parameter.Source != BindingSource.Body)
        {
            return Task.CompletedTask;
        }

        JsonTypeInfo typeInfo = context.JsonTypeInfo;
        ApplyTypeRules(schema, typeInfo);

        // A member rule applies only to the member's own schema, never to an item or additionalProperties schema
        // that the generator reaches through the member with the same property context.
        if (context.JsonPropertyInfo is { } member
            && member.PropertyType == typeInfo.Type
            && IsContractType(member.DeclaringType))
        {
            ApplyMemberRules(schema, member.DeclaringType, member.Name);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Compares the document's enum lists with the names the API's JSON options write and checks that an
    /// undefined value is rejected rather than written as a number. Returns one entry per difference.
    /// </summary>
    internal static IReadOnlyList<string> FindEnumWireNameDrift()
    {
        var drift = new List<string>();
        CompareWithWireNames<FieldType>(FieldTypeNames, drift);
        CompareWithWireNames<DiagnosticSeverity>(DiagnosticSeverityNames, drift);
        return drift;
    }

    private static void CompareWithWireNames<TEnum>(IReadOnlyList<string> documented, List<string> drift)
        where TEnum : struct, Enum
    {
        TEnum[] members = Enum.GetValues<TEnum>();
        if (members.Length != documented.Count)
        {
            drift.Add($"{typeof(TEnum).Name} has {members.Length} members but the document lists {documented.Count}");
            return;
        }

        for (int i = 0; i < members.Length; i++)
        {
            string? written = JsonSerializer.SerializeToElement(members[i], ApiJson.Options).GetString();
            string converted = JsonNamingPolicy.CamelCase.ConvertName(members[i].ToString());
            if (!string.Equals(written, documented[i], StringComparison.Ordinal)
                || !string.Equals(converted, documented[i], StringComparison.Ordinal))
            {
                drift.Add(
                    $"{typeof(TEnum).Name}.{members[i]} is written as '{written}' (camelCase '{converted}') "
                    + $"but documented as '{documented[i]}'");
            }
        }

        // Try more candidates than there are members, without assuming which values are defined.
        for (long candidate = -1; candidate < members.Length; candidate++)
        {
            var value = (TEnum)Enum.ToObject(typeof(TEnum), candidate);
            if (Enum.IsDefined(value))
            {
                continue;
            }

            string written;
            try
            {
                written = JsonSerializer.Serialize(value, ApiJson.Options);
            }
            catch (JsonException)
            {
                return;
            }

            drift.Add($"{typeof(TEnum).Name} value {value:D} is written as {written} instead of being rejected");
            return;
        }
    }

    private static void ApplyTypeRules(OpenApiSchema schema, JsonTypeInfo typeInfo)
    {
        Type type = typeInfo.Type;

        if (type == typeof(FieldType))
        {
            StringEnum(schema, FieldTypeNames);
        }
        else if (type == typeof(DiagnosticSeverity))
        {
            StringEnum(schema, DiagnosticSeverityNames);
        }
        else if (typeInfo.Kind == JsonTypeInfoKind.Dictionary
            && typeInfo.KeyType == typeof(string)
            && typeInfo.ElementType == typeof(object))
        {
            ValuesMap(schema);
        }
        else if (typeInfo.Kind == JsonTypeInfoKind.Object && IsContractType(type) && schema.Properties is not null)
        {
            // The Properties check leaves a null-union wrapper of a contract type alone: it has no members of its
            // own, and its referenced branch is the component that receives these rules.
            ContractObject(schema, type, schema.Properties);
        }
    }

    private static void ContractObject(OpenApiSchema schema, Type type, IDictionary<string, IOpenApiSchema> properties)
    {
        RemoveNull(schema);

        // A new set rather than an edit of the generated one: the generator's own required set follows its
        // constructor-parameter rules, which this replaces outright.
        var required = new HashSet<string>(StringComparer.Ordinal);
        foreach (string member in properties.Keys)
        {
            if (!OptionalMembers.Contains((type, member)))
            {
                required.Add(member);
            }
        }

        schema.Required = required;
    }

    private static void ApplyMemberRules(OpenApiSchema schema, Type declaringType, string member)
    {
        CollapseInlineNullUnion(schema);

        // openapi-typescript treats a member with a default as always present, which would turn the optional
        // includeDeleted into a required member; no contract member documents a default.
        schema.Default = null;

        if (MemberShapes.TryGetValue((declaringType, member), out Action<OpenApiSchema>? shape))
        {
            shape(schema);
        }
        else if (string.Equals(member, RecStatusMember, StringComparison.Ordinal))
        {
            RecStatus(schema);
        }
        else
        {
            RemoveNull(schema);
            NumberHygiene(schema);
        }
    }

    /// <summary>
    /// Turns <c>oneOf: [{type: null}, {inline schema}]</c> into the inline schema itself, so the member's shape
    /// rule can write a type array. A union whose other branch is a reference is left alone: a required complex
    /// member stays a plain reference to its component.
    /// </summary>
    private static void CollapseInlineNullUnion(OpenApiSchema schema)
    {
        if (schema.OneOf is not { Count: 2 } branches)
        {
            return;
        }

        int nullIndex = IsNullOnly(branches[0]) ? 0 : IsNullOnly(branches[1]) ? 1 : -1;
        if (nullIndex < 0 || branches[1 - nullIndex] is not OpenApiSchema inline || IsNullOnly(inline))
        {
            return;
        }

        schema.Type = inline.Type;
        schema.Format = inline.Format;
        schema.Items = inline.Items;
        schema.AdditionalProperties = inline.AdditionalProperties;
        schema.OneOf = null;
    }

    private static bool IsNullOnly(IOpenApiSchema branch) =>
        branch is OpenApiSchema { Type: JsonSchemaType.Null };

    private static void StringEnum(OpenApiSchema schema, IReadOnlyList<string> names)
    {
        schema.Type = JsonSchemaType.String;
        schema.Format = null;
        schema.Pattern = null;
        schema.Enum = StringNodes(names);
    }

    private static void ValuesMap(OpenApiSchema schema)
    {
        schema.Type = JsonSchemaType.Object;
        schema.AdditionalPropertiesAllowed = true;
        schema.AdditionalProperties = new OpenApiSchema { Type = ScalarTypes };
    }

    private static void NullableString(OpenApiSchema schema) =>
        schema.Type = JsonSchemaType.String | JsonSchemaType.Null;

    // The items schema is kept: it already references the element's component.
    private static void NullableArray(OpenApiSchema schema) =>
        schema.Type = JsonSchemaType.Array | JsonSchemaType.Null;

    private static void NullableInteger(OpenApiSchema schema)
    {
        schema.Type = JsonSchemaType.Integer | JsonSchemaType.Null;
        schema.Pattern = null;
    }

    // Number bounds of number fields and YYYY-MM-DD bounds of date fields share these members.
    private static void NumberOrStringOrNull(OpenApiSchema schema)
    {
        schema.Type = JsonSchemaType.Number | JsonSchemaType.String | JsonSchemaType.Null;
        schema.Format = null;
        schema.Pattern = null;
    }

    // An option index of an option field or the text of a legal-values field.
    private static void StringOrNumber(OpenApiSchema schema)
    {
        schema.Type = JsonSchemaType.String | JsonSchemaType.Number;
        schema.Format = null;
        schema.Pattern = null;
    }

    private static void RecStatus(OpenApiSchema schema)
    {
        schema.Type = JsonSchemaType.Integer;
        schema.Pattern = null;
        schema.Enum = [JsonValue.Create(0), JsonValue.Create(1)];
    }

    private static void FieldEventEnum(OpenApiSchema schema) => StringEnum(schema, FieldEventWireNames);

    private static void OptionalBoolean(OpenApiSchema schema) => schema.Type = JsonSchemaType.Boolean;

    private static void ErrorsMap(OpenApiSchema schema)
    {
        schema.Type = JsonSchemaType.Object;
        schema.AdditionalPropertiesAllowed = true;
        schema.AdditionalProperties = new OpenApiSchema
        {
            Type = JsonSchemaType.Array,
            Items = new OpenApiSchema { Type = JsonSchemaType.String },
        };
    }

    // A schema whose only type is null keeps it: removing the flag would leave no type at all.
    private static void RemoveNull(OpenApiSchema schema)
    {
        if (schema.Type is { } type && type != JsonSchemaType.Null)
        {
            schema.Type = type & ~JsonSchemaType.Null;
        }
    }

    // NumberHandling.Strict should keep numbers from also admitting strings; this keeps a number member a
    // number even if a member-level converter or option reintroduces the string form.
    private static void NumberHygiene(OpenApiSchema schema)
    {
        if (schema.Type is { } type && (type & NumericTypes) != 0)
        {
            schema.Type = type & ~JsonSchemaType.String;
            schema.Pattern = null;
        }
    }

    // Fresh nodes on every call, so no two schemas share a node instance.
    private static List<JsonNode> StringNodes(IReadOnlyList<string> names)
    {
        var nodes = new List<JsonNode>(names.Count);
        foreach (string name in names)
        {
            nodes.Add(JsonValue.Create(name));
        }

        return nodes;
    }

    private static bool IsContractType(Type type) =>
        type.Namespace is DomainContractsNamespace or ApiContractsNamespace
        || type == typeof(ApiProblem)
        || type == typeof(HealthStatus);
}
