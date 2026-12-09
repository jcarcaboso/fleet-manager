using System.Globalization;

namespace Fleet.Server.Transport;

/// <summary>
/// The version of the <c>/agent/v1</c> wire format. Every Agent request carries <c>X-Fleet-Agent-Protocol: &lt;n&gt;</c>; a request
/// without it is version 1, the format of every Agent released before the header existed. A version outside
/// <see cref="Minimum"/>..<see cref="Current"/> is refused before authentication and body binding with 400
/// <c>agent_protocol_unsupported</c>. Every <c>/agent/v1</c> response, refusals included, carries
/// <c>X-Fleet-Agent-Protocol-Supported: &lt;min&gt;-&lt;max&gt;</c>. The fixtures in <c>contracts/agent/</c> pin version
/// <see cref="Current"/>; docs/technical-design/agent-protocol.md has the compatibility policy.
/// </summary>
public static class AgentProtocolVersion
{
    public const int Minimum = 1;
    public const int Current = 1;
    public const string Header = "X-Fleet-Agent-Protocol";
    public const string SupportedHeader = "X-Fleet-Agent-Protocol-Supported";
    public const string UnsupportedCode = "agent_protocol_unsupported";

    /// <summary>The value of <see cref="SupportedHeader"/>.</summary>
    public static string Supported { get; } = string.Create(CultureInfo.InvariantCulture, $"{Minimum}-{Current}");

    /// <summary>
    /// Whether the Server speaks the version a request names. No header is version 1. Anything but one plain decimal
    /// number in the supported range, including repeated headers, is unsupported.
    /// </summary>
    public static bool IsSupported(Microsoft.Extensions.Primitives.StringValues values)
    {
        var version = 1;
        if (values.Count > 1 ||
            values.Count == 1 && !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out version))
            return false;
        return version >= Minimum && version <= Current;
    }

    /// <summary>Checks the version of every <c>/agent/v1</c> request and advertises the supported range on its response.</summary>
    public static void UseAgentProtocolVersion(this WebApplication app) =>
        app.Use(async (context, next) =>
        {
            if (!context.Request.Path.StartsWithSegments("/agent/v1"))
            {
                await next(context);
                return;
            }
            context.Response.Headers[SupportedHeader] = Supported;
            if (!IsSupported(context.Request.Headers[Header]))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { code = UnsupportedCode });
                return;
            }
            await next(context);
        });
}
