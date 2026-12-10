using Fleet.Core.Coordination;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Fleet.Server.Transport;

/// <summary>
/// Makes the OpenAPI documents say what the Server writes, so the dashboard can generate its types from
/// <c>contracts/operator/openapi.json</c>. It changes only the documents, never the JSON on the wire.
/// </summary>
public static class OperatorOpenApi
{
    private static readonly HashSet<Type> Identifiers =
        [typeof(NodeId), typeof(CredentialId), typeof(DesiredRevisionId), typeof(RolloutId), typeof(AssignmentId), typeof(AttemptId)];

    public static OpenApiOptions UseWireSchemas(this OpenApiOptions options) => options.AddSchemaTransformer((schema, context, _) =>
    {
        var type = context.JsonTypeInfo.Type;
        var underlying = Nullable.GetUnderlyingType(type);
        var nullable = underlying is not null ? JsonSchemaType.Null : 0;
        type = underlying ?? type;
        // WireJson writes timestamps and the identifier types through converters, which the generator describes as "any value".
        if (type == typeof(DateTimeOffset))
        {
            schema.Type = JsonSchemaType.String | nullable;
            schema.Format = "date-time";
        }
        else if (Identifiers.Contains(type))
        {
            schema.Type = JsonSchemaType.String | nullable;
            schema.Format = "uuid";
        }
        // The Web defaults also read numbers from JSON strings, so the generator allows "integer or string". The Server writes numbers.
        else if (schema.Type is { } kind && (kind & (JsonSchemaType.Integer | JsonSchemaType.Number)) != 0 && (kind & JsonSchemaType.String) != 0)
        {
            schema.Type = kind & ~JsonSchemaType.String;
            schema.Pattern = null;
        }
        return Task.CompletedTask;
    });
}
