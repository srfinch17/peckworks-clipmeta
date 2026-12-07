using System.Text.Json;
using System.Text.Json.Nodes;
using ClipMetaCore;
using ClipMetaCore.Abstractions;
using ClipMetaMcp.Tools;

namespace ClipMetaMcp.Protocol;

/// <summary>
/// One MCP session over a pair of text streams: reads newline-delimited JSON-RPC requests,
/// dispatches them, and writes newline-delimited responses. Deliberately transport-agnostic, 
/// production binds it to stdin/stdout, tests drive it with StringReader/StringWriter.
/// </summary>
public sealed class McpSession
{
    /// <summary>
    /// Newest MCP protocol revision this server implements. Verified current at
    /// modelcontextprotocol.io on 2026-12-07 (spec risk R3: re-check on upgrade).
    /// </summary>
    public const string LatestProtocolVersion = "2026-07-28";

    /// <summary>
    /// Modern (per-request <c>_meta</c>) revisions. Advertised by <c>server/discover</c> and in
    /// <c>UnsupportedProtocolVersionError.data.supported</c>. A client that reads this list sends
    /// <c>_meta</c> on its next request, so ONLY versions that work with <c>_meta</c> may appear:
    /// the legacy revisions never belong here.
    /// </summary>
    public static readonly IReadOnlyList<string> ModernProtocolVersions = ["2026-07-28"];

    /// <summary>
    /// Newest legacy (initialize-handshake) revision; what <c>initialize</c> answers when the
    /// client asks for something we do not serve. Kept separate from
    /// <see cref="LatestProtocolVersion"/> so bumping that never silently changes legacy output.
    /// </summary>
    public const string LatestLegacyProtocolVersion = "2025-11-25";

    /// <summary>
    /// Legacy revisions we can honestly claim: our surface (lifecycle + tools) is identical across
    /// these. Negotiation rule: if the client requests one of these we echo it back; anything
    /// else gets <see cref="LatestLegacyProtocolVersion"/> and the client decides whether to proceed.
    /// </summary>
    // 2025-03-26 is deliberately NOT claimed: that revision requires servers to accept
    // JSON-RPC batch arrays, which this parser rejects (batching was removed in 2025-06-18).
    public static readonly IReadOnlyList<string> SupportedProtocolVersions =
        ["2025-11-25", "2025-06-18"];

    /// <summary>
    /// Freshness hint on cacheable modern results. The tool list is fixed for the life of the
    /// executable; a new exe is a new process, which invalidates any client cache anyway. One hour
    /// matches the spec's own example and keeps a stale cache bounded if a client ever shares one
    /// across restarts.
    /// </summary>
    private const int ToolListTtlMs = 3_600_000;

    /// <summary>
    /// The list is identical for every caller and carries no user data, so any shared cache may
    /// serve it. (The LIBRARY contents are user data; the tool DEFINITIONS are not.)
    /// </summary>
    private const string ToolListCacheScope = "public";

    /// <summary>Server name advertised in the initialize result.</summary>
    public const string ServerName = "clipmeta";

    /// <summary>
    /// Server version advertised in the initialize result. Single-sourced from the assembly's
    /// InformationalVersion, which Directory.Build.props stamps from the repo-root VERSION file, so
    /// the exe metadata, the initialize result, and the bundle manifest can never disagree,
    /// pack-mcpb.ps1 stamps the manifest from VERSION and fails the build if it doesn't match the
    /// published exe.
    /// </summary>
    public static readonly string ServerVersion = ClipMetaVersion.Current;

    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly ToolRegistry _registry;
    private readonly IClipMetaLogger _logger;

    /// <summary>Creates a session bound to the given streams, tool registry, and logger.</summary>
    public McpSession(TextReader input, TextWriter output, ToolRegistry registry, IClipMetaLogger logger)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(logger);
        _input = input;
        _output = output;
        _registry = registry;
        _logger = logger;
    }

    /// <summary>Runs the dispatch loop until the input stream ends (the host closed stdin).</summary>
    public void Run()
    {
        string? line;
        while ((line = _input.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            JsonRpcMessage message;
            try
            {
                message = JsonRpcMessage.Parse(line);
            }
            catch (JsonException ex)
            {
                // Malformed input must never kill the session, answer and keep reading.
                _logger.Log($"parse error: {ex.Message}");
                JsonRpcWriter.WriteError(_output, null, JsonRpcErrorCodes.ParseError, "Parse error: invalid JSON.");
                continue;
            }

            try
            {
                Dispatch(message);
            }
            catch (Exception ex)
            {
                // Last-ditch guard: a dispatch bug must not kill the session or leak a stack
                // trace onto the protocol channel. Full details go to the log file only.
                _logger.Log($"internal error dispatching '{message.Method}': {ex}");
                if (!message.IsNotification)
                    JsonRpcWriter.WriteError(_output, message.Id, JsonRpcErrorCodes.InternalError, "Internal error.");
            }
        }
    }

    private void Dispatch(JsonRpcMessage message)
    {
        // MCP forbids null request ids outright; answer with Invalid Request (null response id,
        // as for unreadable ids) instead of misclassifying the message as a notification.
        if (message.HasExplicitNullId)
        {
            JsonRpcWriter.WriteError(_output, null, JsonRpcErrorCodes.InvalidRequest,
                "Invalid request: 'id' must not be null.");
            return;
        }

        // Notification-vs-request is decided exactly once, here. Notifications never get a
        // response: the only one in our surface (notifications/initialized, the client
        // acknowledging our initialize result) needs no action, and unknown notifications are
        // ignored silently per spec. Everything below this point is a request with a real id.
        if (message.IsNotification)
        {
            if (message.Method != "notifications/initialized")
                _logger.LogVerbose($"ignoring notification '{message.Method ?? "(no method)"}'");
            return;
        }

        JsonNode id = message.Id!; // non-null: notifications returned above, null ids rejected above

        // Era is decided PER REQUEST, from the request in hand, and never remembered: the
        // 2026-07-28 revision forbids relying on earlier requests over the same connection. A
        // field caching "this client is modern" would quietly rebuild the session it deleted.
        if (RequestMeta.TryParse(message.Params) is { } meta)
            DispatchModern(id, message.Method, message.Params, meta);
        else
            DispatchLegacy(id, message.Method, message.Params);
    }

    /// <summary>The handshake-era switch, exactly as it was before the stateless era was added.</summary>
    private void DispatchLegacy(JsonNode id, string? method, JsonNode? requestParams)
    {
        switch (method)
        {
            case "initialize":
                HandleInitialize(id, requestParams);
                break;

            case "tools/list":
                JsonRpcWriter.WriteResult(_output, id, BuildToolsList());
                break;

            case "tools/call":
                if (BuildToolsCall(id, requestParams) is { } callResult)
                    JsonRpcWriter.WriteResult(_output, id, callResult);
                break;

            case "ping":
                JsonRpcWriter.WriteResult(_output, id, new JsonObject());
                break;

            default:
                JsonRpcWriter.WriteError(_output, id, JsonRpcErrorCodes.MethodNotFound,
                    $"Method not found: {method ?? "(no method)"}");
                break;
        }
    }

    /// <summary>
    /// The stateless-era (2026-07-28) switch. Validates the request's own metadata first, then
    /// serves it standalone: nothing here may depend on any earlier request.
    /// </summary>
    private void DispatchModern(JsonNode id, string? method, JsonNode? requestParams, RequestMeta meta)
    {
        // 1. A version we do not serve the modern way. A legacy version string sent in _meta
        //    lands here too: it is a modern-era request naming a non-modern version.
        if (!ModernProtocolVersions.Contains(meta.ProtocolVersion))
        {
            JsonRpcWriter.WriteError(_output, id, JsonRpcErrorCodes.UnsupportedProtocolVersion,
                "Unsupported protocol version",
                new JsonObject
                {
                    ["supported"] = ModernVersionsJson(),
                    ["requested"] = meta.ProtocolVersion,
                });
            return;
        }

        // 2. A request missing a required _meta field is malformed.
        if (!meta.HasClientCapabilities)
        {
            JsonRpcWriter.WriteError(_output, id, JsonRpcErrorCodes.InvalidParams,
                $"Invalid params: _meta must carry an object '{RequestMeta.ClientCapabilitiesKey}'.");
            return;
        }

        switch (method)
        {
            case "server/discover":
                HandleDiscover(id);
                break;

            case "tools/list":
                JsonRpcWriter.WriteResult(_output, id, ModernEnvelope(BuildToolsList(), cacheable: true));
                break;

            case "tools/call":
                if (BuildToolsCall(id, requestParams) is { } callResult)
                    JsonRpcWriter.WriteResult(_output, id, ModernEnvelope(callResult, cacheable: false));
                break;

            case "initialize":
                // The modern era has no handshake. A client that sent this has no way to move
                // forward on its own, so this message may be the only diagnostic it can show.
                JsonRpcWriter.WriteError(_output, id, JsonRpcErrorCodes.MethodNotFound,
                    "Method not found: initialize. This server speaks " + LatestProtocolVersion +
                    " statelessly (no handshake); supported modern versions: " +
                    string.Join(", ", ModernProtocolVersions) + ".");
                break;

            // 'ping' was removed in 2026-07-28, so it falls through with everything else.
            default:
                JsonRpcWriter.WriteError(_output, id, JsonRpcErrorCodes.MethodNotFound,
                    $"Method not found: {method ?? "(no method)"}");
                break;
        }
    }

    private void HandleInitialize(JsonNode id, JsonNode? requestParams)
    {
        string? requested = null;
        if (requestParams is JsonObject parameters &&
            parameters["protocolVersion"] is JsonValue versionValue &&
            versionValue.TryGetValue(out string? versionString))
        {
            requested = versionString;
        }

        string negotiated = requested is not null && SupportedProtocolVersions.Contains(requested)
            ? requested
            : LatestLegacyProtocolVersion;

        var result = new JsonObject
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
            ["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = ServerVersion },
        };
        JsonRpcWriter.WriteResult(_output, id, result);
        _logger.LogVerbose($"initialize: client requested '{requested ?? "(none)"}', negotiated '{negotiated}'");
    }

    private static JsonArray ModernVersionsJson()
    {
        var versions = new JsonArray();
        foreach (string version in ModernProtocolVersions)
            versions.Add(version);
        return versions;
    }

    /// <summary>
    /// Stamps a modern result with what 2026-07-28 requires on every result (<c>resultType</c>),
    /// recommends on every result (server identity in <c>_meta</c>), and requires on cacheable
    /// ones (<c>ttlMs</c> and <c>cacheScope</c>: <c>server/discover</c> and <c>tools/list</c>;
    /// a <c>tools/call</c> result is not cacheable and gets neither).
    /// </summary>
    private static JsonObject ModernEnvelope(JsonObject result, bool cacheable)
    {
        result["resultType"] = "complete";
        result["_meta"] = new JsonObject
        {
            [RequestMeta.ServerInfoKey] = new JsonObject { ["name"] = ServerName, ["version"] = ServerVersion },
        };
        if (cacheable)
        {
            result["ttlMs"] = ToolListTtlMs;
            result["cacheScope"] = ToolListCacheScope;
        }
        return result;
    }

    /// <summary>
    /// Answers <c>server/discover</c>: the modern client's way of asking what this server speaks
    /// before committing. Only modern versions are listed (see <see cref="ModernProtocolVersions"/>).
    /// </summary>
    private void HandleDiscover(JsonNode id)
    {
        var result = new JsonObject
        {
            ["supportedVersions"] = ModernVersionsJson(),
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
        };
        JsonRpcWriter.WriteResult(_output, id, ModernEnvelope(result, cacheable: true));
    }

    /// <summary>Builds the era-agnostic <c>tools/list</c> result; each era's writer finishes it.</summary>
    private JsonObject BuildToolsList()
    {
        var tools = new JsonArray();
        foreach (ToolDefinition tool in _registry.All)
        {
            tools.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                // The registry owns the schema instance; clone it so the list can be served
                // repeatedly (a JsonNode may only have one parent).
                ["inputSchema"] = tool.InputSchema.DeepClone(),
            });
        }
        return new JsonObject { ["tools"] = tools };
    }

    /// <summary>
    /// Runs a tool and builds the era-agnostic <c>tools/call</c> result. Returns null when the
    /// request itself was a protocol error (no name, unknown tool): the error response has then
    /// already been written and the caller must write nothing more.
    /// </summary>
    private JsonObject? BuildToolsCall(JsonNode id, JsonNode? requestParams)
    {
        string? name = null;
        JsonObject? arguments = null;
        if (requestParams is JsonObject parameters)
        {
            if (parameters["name"] is JsonValue nameValue && nameValue.TryGetValue(out string? nameString))
                name = nameString;
            arguments = parameters["arguments"] as JsonObject;
        }

        if (name is null)
        {
            JsonRpcWriter.WriteError(_output, id, JsonRpcErrorCodes.InvalidParams,
                "tools/call requires a string 'name' parameter.");
            return null;
        }

        if (!_registry.TryGet(name, out ToolDefinition? tool))
        {
            // Per the MCP spec, an unknown tool name is a protocol error (the client offered a
            // tool list; calling outside it is a client bug), unlike tool *execution* failures.
            JsonRpcWriter.WriteError(_output, id, JsonRpcErrorCodes.InvalidParams,
                $"Unknown tool: {name}");
            return null;
        }

        JsonObject callResult;
        try
        {
            JsonObject structured = tool.Handler(arguments);
            callResult = new JsonObject
            {
                // Text block for universal client compatibility; structuredContent so the model
                // reasons over real JSON instead of re-parsing prose (spec §3).
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = structured.ToJsonString(),
                }),
                ["structuredContent"] = structured,
            };
            _logger.Log($"tool {name}: ok");
        }
        catch (ToolException ex)
        {
            // Expected refusal (sandbox, bad argument, unreadable file). The message is written
            // for the model so it can self-correct. Tool errors, never protocol errors (spec §2).
            callResult = ToolErrorResult(ex.Message);
            _logger.Log($"tool {name}: refused, {ex.Message}");
        }
        catch (Exception ex)
        {
            // Unexpected failure: human-readable summary to the model, full stack to the log only.
            callResult = ToolErrorResult($"The {name} tool failed: {ex.Message}");
            _logger.Log($"tool {name}: failed, {ex}");
        }

        return callResult;
    }

    private static JsonObject ToolErrorResult(string message) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }),
        ["isError"] = true,
    };
}
