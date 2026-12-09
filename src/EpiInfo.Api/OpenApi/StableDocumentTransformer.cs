using EpiInfo.Domain.Contracts;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace EpiInfo.Api.OpenApi;

/// <summary>
/// Makes the generated OpenAPI document independent of the request and the build that serves it,
/// so that two generations of <c>/openapi/v1.json</c> are byte-identical and the committed
/// <c>web/openapi/openapi.json</c> can be checked for staleness. Keeps the exact
/// <see cref="FormDefinition"/> component in every document.
/// </summary>
/// <remarks>
/// The permission-aware form response repeats the members of <see cref="FormDefinition"/> rather
/// than referencing it, but the client's contract assertions look up the base component by name.
/// </remarks>
public sealed class StableDocumentTransformer : IOpenApiDocumentTransformer
{
    /// <summary>The fixed <c>info.title</c> of the document.</summary>
    public const string Title = "EpiInfo.Api";

    /// <summary>The fixed <c>info.version</c> of the document.</summary>
    public const string Version = "v1";

    // The ASP.NET Core OpenAPI generator (10.0.15) stores a schema's component ID under this
    // internal metadata key and uses it to replace the schema with a $ref. If a package update
    // renames the key, child schemas stay inline; document tests and client type assertions catch it.
    private const string GeneratorSchemaIdKey = "x-schema-id";

    /// <inheritdoc />
    public async Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);

        // ASP.NET Core fills servers from the incoming request's scheme, host and port, so every
        // generation on a different port would differ. Null, not an empty list, writes no member.
        document.Servers = null;

        // The framework default title and version derive from the assembly name and its version.
        document.Info ??= new OpenApiInfo();
        document.Info.Title = Title;
        document.Info.Version = Version;

        const string schemaId = nameof(FormDefinition);
        if (document.Components?.Schemas?.ContainsKey(schemaId) != true)
        {
            OpenApiSchema schema = await context.GetOrCreateSchemaAsync(typeof(FormDefinition), null, cancellationToken);
            document.Components ??= new OpenApiComponents();
            document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal);
            document.Workspace ??= new OpenApiWorkspace();
            LinkChildSchemas(document, schema);
            document.AddComponent(schemaId, schema);
        }
    }

    // GetOrCreateSchemaAsync applies the schema transformers but leaves child schemas unresolved.
    // The form contract nests schemas through properties and array items; reuse the generator's
    // reference IDs so those children use the same components as endpoint-generated schemas.
    private static void LinkChildSchemas(OpenApiDocument document, OpenApiSchema schema)
    {
        if (schema.Properties is { } properties)
        {
            foreach ((string name, IOpenApiSchema child) in properties.ToArray())
            {
                properties[name] = LinkSchema(document, child);
            }
        }

        if (schema.Items is { } items)
        {
            schema.Items = LinkSchema(document, items);
        }
    }

    private static IOpenApiSchema LinkSchema(OpenApiDocument document, IOpenApiSchema child)
    {
        if (child is not OpenApiSchema schema)
        {
            return child;
        }

        if (schema.Metadata?.TryGetValue(GeneratorSchemaIdKey, out object? value) == true && value is string { Length: > 0 } id)
        {
            if (document.AddComponent(id, schema))
            {
                LinkChildSchemas(document, schema);
            }

            return new OpenApiSchemaReference(id, document);
        }

        LinkChildSchemas(document, schema);
        return schema;
    }
}
