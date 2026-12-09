using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace EpiInfo.Api.OpenApi;

/// <summary>
/// Makes the generated OpenAPI document independent of the request and the build that serves it,
/// so that two generations of <c>/openapi/v1.json</c> are byte-identical and the committed
/// <c>web/openapi/openapi.json</c> can be checked for staleness.
/// </summary>
public sealed class StableDocumentTransformer : IOpenApiDocumentTransformer
{
    /// <summary>The fixed <c>info.title</c> of the document.</summary>
    public const string Title = "EpiInfo.Api";

    /// <summary>The fixed <c>info.version</c> of the document.</summary>
    public const string Version = "v1";

    /// <inheritdoc />
    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);

        // ASP.NET Core fills servers from the incoming request's scheme, host and port, so every
        // generation on a different port would differ. Null, not an empty list, writes no member.
        document.Servers = null;

        // The framework default title and version derive from the assembly name and its version.
        document.Info ??= new OpenApiInfo();
        document.Info.Title = Title;
        document.Info.Version = Version;

        return Task.CompletedTask;
    }
}
