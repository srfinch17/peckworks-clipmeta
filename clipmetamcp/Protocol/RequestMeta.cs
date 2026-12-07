using System.Text.Json.Nodes;

namespace ClipMetaMcp.Protocol;

/// <summary>
/// The per-request metadata a stateless-era (MCP 2026-07-28) client stamps on every request in
/// <c>params._meta</c>. Parsing is pure and session-free: whether a request is modern or legacy is
/// decided from the request in hand and nothing else.
/// </summary>
/// <param name="ProtocolVersion">The protocol version the client named for this request.</param>
/// <param name="HasClientCapabilities">
/// True when the required client-capabilities key is present AND is a JSON object. A modern
/// request without it is malformed (Invalid Params), which the session enforces.
/// </param>
public sealed record RequestMeta(string ProtocolVersion, bool HasClientCapabilities)
{
    // These are FLAT string keys that contain a slash, not nested objects: the lookup is
    // _meta["io.modelcontextprotocol/protocolVersion"], never _meta.io.modelcontextprotocol...

    /// <summary>Key carrying the client's protocol version (required on a modern request).</summary>
    public const string ProtocolVersionKey = "io.modelcontextprotocol/protocolVersion";

    /// <summary>Key carrying the client's capabilities object (required on a modern request).</summary>
    public const string ClientCapabilitiesKey = "io.modelcontextprotocol/clientCapabilities";

    /// <summary>Key carrying the client's name and version (optional; read for logging only).</summary>
    public const string ClientInfoKey = "io.modelcontextprotocol/clientInfo";

    /// <summary>Key under which a modern RESULT names this server in its own <c>_meta</c>.</summary>
    public const string ServerInfoKey = "io.modelcontextprotocol/serverInfo";

    /// <summary>
    /// Parses the modern metadata from a request's params. Returns null when the params carry no
    /// string protocol version under the flat key, which is exactly what makes a request legacy.
    /// </summary>
    public static RequestMeta? TryParse(JsonNode? requestParams)
    {
        if (requestParams is not JsonObject parameters ||
            parameters["_meta"] is not JsonObject meta ||
            meta[ProtocolVersionKey] is not JsonValue versionValue ||
            !versionValue.TryGetValue(out string? version))
        {
            return null;
        }

        return new RequestMeta(version, meta[ClientCapabilitiesKey] is JsonObject);
    }
}
