using System.Text.Json.Nodes;
using ClipMetaCore;
using ClipMetaMcp.Protocol;
using ClipMetaMcp.Tests.Helpers;

namespace ClipMetaMcp.Tests;

/// <summary>Protocol-shape tests: handshake, negotiation, dispatch, and error behavior.</summary>
[TestClass]
public class McpSessionTests
{
    private static string InitializeWithVersion(string version) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = version,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "tests", ["version"] = "1.0" },
            },
        }.ToJsonString();

    // ── 2026-07-28 stateless era (served beside the handshake era, decided per request) ────

    private static string Modern(int id, string method,
        string version = McpSession.LatestProtocolVersion, bool withCapabilities = true) =>
        McpHarness.ModernRequest(id, method, parameters: null, version, withCapabilities);

    private static void AssertModernEnvelope(JsonNode result, bool cacheable)
    {
        Assert.AreEqual("complete", result["resultType"]!.GetValue<string>());
        JsonNode serverInfo = result["_meta"]![RequestMeta.ServerInfoKey]!;
        Assert.AreEqual(McpSession.ServerName, serverInfo["name"]!.GetValue<string>());
        Assert.AreEqual(McpSession.ServerVersion, serverInfo["version"]!.GetValue<string>());
        if (cacheable)
        {
            Assert.IsTrue(result["ttlMs"]!.GetValue<int>() >= 0);
            Assert.AreEqual("public", result["cacheScope"]!.GetValue<string>());
        }
        else
        {
            Assert.IsNull(result["ttlMs"], "a tools/call result is not cacheable");
            Assert.IsNull(result["cacheScope"], "a tools/call result is not cacheable");
        }
    }

    [TestMethod]
    public void Discover_Cold_AdvertisesOnlyModernVersions()
    {
        var responses = McpHarness.Run(null, Modern(1, "server/discover"));

        JsonNode result = responses[0]["result"]!;
        var versions = result["supportedVersions"]!.AsArray().Select(v => v!.GetValue<string>()).ToList();
        // Only versions usable with _meta may appear: a client reads this list and then SENDS one.
        CollectionAssert.AreEqual(McpSession.ModernProtocolVersions.ToList(), versions);
        Assert.IsInstanceOfType<JsonObject>(result["capabilities"]!["tools"]);
        AssertModernEnvelope(result, cacheable: true);
    }

    [TestMethod]
    public void Discover_WithoutMeta_IsLegacy_MethodNotFound()
    {
        // No _meta means a legacy request, and the legacy era has no server/discover.
        var responses = McpHarness.Run(null, McpHarness.Request(1, "server/discover"));

        Assert.AreEqual(JsonRpcErrorCodes.MethodNotFound, responses[0]["error"]!["code"]!.GetValue<int>());
    }

    [TestMethod]
    public void ModernToolsList_Cold_HasFullToolSetAndEnvelope()
    {
        var modern = McpHarness.Run(null, Modern(1, "tools/list"));
        var legacy = McpHarness.Run(null, McpHarness.Request(1, "tools/list"));

        JsonNode result = modern[0]["result"]!;
        Assert.AreEqual(legacy[0]["result"]!["tools"]!.AsArray().Count, result["tools"]!.AsArray().Count,
            "a stateless request needs no initialize first and serves the same tool set");
        AssertModernEnvelope(result, cacheable: true);
    }

    [TestMethod]
    public void ModernToolsCall_Cold_HasEnvelopeButNoCacheHints()
    {
        // An unconfigured-sandbox refusal is enough to see the result shape.
        var responses = McpHarness.Run(null, McpHarness.ModernRequest(1, "tools/call",
            new JsonObject { ["name"] = "library_list", ["arguments"] = new JsonObject() }));

        JsonNode result = responses[0]["result"]!;
        Assert.IsTrue(result["isError"]!.GetValue<bool>());
        AssertModernEnvelope(result, cacheable: false);
    }

    [TestMethod]
    public void Modern_UnsupportedVersion_ReturnsMinus32022WithSupportedList()
    {
        var responses = McpHarness.Run(null, Modern(1, "tools/list", version: "1900-01-01"));

        JsonNode error = responses[0]["error"]!;
        Assert.AreEqual(-32022, error["code"]!.GetValue<int>());
        Assert.AreEqual("1900-01-01", error["data"]!["requested"]!.GetValue<string>());
        CollectionAssert.AreEqual(McpSession.ModernProtocolVersions.ToList(),
            error["data"]!["supported"]!.AsArray().Select(v => v!.GetValue<string>()).ToList());
    }

    [TestMethod]
    public void Modern_LegacyVersionInMeta_IsUnsupported()
    {
        // A modern-era request naming a legacy version: modern era, not a modern version.
        var responses = McpHarness.Run(null,
            Modern(1, "server/discover", version: McpSession.LatestLegacyProtocolVersion));

        Assert.AreEqual(-32022, responses[0]["error"]!["code"]!.GetValue<int>());
    }

    [TestMethod]
    public void Modern_MissingClientCapabilities_IsInvalidParams()
    {
        var responses = McpHarness.Run(null, Modern(1, "tools/list", withCapabilities: false));

        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, responses[0]["error"]!["code"]!.GetValue<int>());
    }

    [TestMethod]
    public void Modern_Ping_IsMethodNotFound()
    {
        var responses = McpHarness.Run(null, Modern(1, "ping"));

        Assert.AreEqual(JsonRpcErrorCodes.MethodNotFound, responses[0]["error"]!["code"]!.GetValue<int>());
    }

    [TestMethod]
    public void Modern_Initialize_IsMethodNotFound_AndNamesTheModernVersion()
    {
        var responses = McpHarness.Run(null, Modern(1, "initialize"));

        JsonNode error = responses[0]["error"]!;
        Assert.AreEqual(JsonRpcErrorCodes.MethodNotFound, error["code"]!.GetValue<int>());
        StringAssert.Contains(error["message"]!.GetValue<string>(), "2026-07-28");
    }

    [TestMethod]
    public void Legacy_InitializeRequestingModernVersion_AnswersLatestLegacy()
    {
        // R7: bumping LatestProtocolVersion must never change what the legacy handshake says.
        var responses = McpHarness.Run(null, InitializeWithVersion("2026-07-28"));

        Assert.AreEqual("2025-11-25", responses[0]["result"]!["protocolVersion"]!.GetValue<string>());
    }

    [TestMethod]
    public void Legacy_ToolsList_CarriesNoModernFields()
    {
        var responses = McpHarness.Run(null, McpHarness.Request(1, "tools/list"));

        JsonNode result = responses[0]["result"]!;
        foreach (string key in new[] { "resultType", "ttlMs", "cacheScope", "_meta" })
            Assert.IsNull(result[key], $"legacy tools/list must not carry '{key}' (byte-for-byte guard)");
    }

    [TestMethod]
    public void LegacyAndModern_Interleaved_EachResponseHasItsOwnErasShape()
    {
        // The test that proves the design: it fails the moment the session remembers an era.
        var responses = McpHarness.Run(null,
            Modern(1, "tools/list"),
            McpHarness.InitializeRequest.Replace("\"id\":1", "\"id\":2"),
            Modern(3, "server/discover"),
            McpHarness.Request(4, "ping"),
            McpHarness.ModernRequest(5, "tools/call",
                new JsonObject { ["name"] = "library_list", ["arguments"] = new JsonObject() }),
            McpHarness.Request(6, "tools/list"));

        AssertModernEnvelope(responses[0]["result"]!, cacheable: true);
        Assert.AreEqual("2025-11-25", responses[1]["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.IsNull(responses[1]["result"]!["resultType"], "initialize stays a legacy result");
        AssertModernEnvelope(responses[2]["result"]!, cacheable: true);
        Assert.AreEqual(0, ((JsonObject)responses[3]["result"]!).Count, "legacy ping answers an empty result");
        AssertModernEnvelope(responses[4]["result"]!, cacheable: false);
        Assert.IsNull(responses[5]["result"]!["resultType"], "a legacy request after modern ones stays legacy");
    }

    [TestMethod]
    public void Initialize_LatestVersion_EchoesIt()
    {
        var responses = McpHarness.Run(null, McpHarness.InitializeRequest);

        Assert.AreEqual(1, responses.Count);
        Assert.AreEqual("2025-11-25", responses[0]["result"]?["protocolVersion"]?.GetValue<string>());
    }

    [TestMethod]
    public void Initialize_OlderSupportedVersion_EchoesIt()
    {
        var responses = McpHarness.Run(null, InitializeWithVersion("2025-06-18"));

        Assert.AreEqual("2025-06-18", responses[0]["result"]?["protocolVersion"]?.GetValue<string>());
    }

    [TestMethod]
    public void Initialize_UnknownVersion_RespondsWithLatest()
    {
        var responses = McpHarness.Run(null, InitializeWithVersion("9999-01-01"));

        Assert.AreEqual(McpSession.LatestLegacyProtocolVersion,
            responses[0]["result"]?["protocolVersion"]?.GetValue<string>());
    }

    [TestMethod]
    public void Initialize_AdvertisesToolsCapability()
    {
        var responses = McpHarness.Run(null, McpHarness.InitializeRequest);

        Assert.IsInstanceOfType<JsonObject>(responses[0]["result"]?["capabilities"]?["tools"]);
    }

    [TestMethod]
    public void Initialize_IdentifiesServer()
    {
        var responses = McpHarness.Run(null, McpHarness.InitializeRequest);

        Assert.AreEqual(McpSession.ServerName,
            responses[0]["result"]?["serverInfo"]?["name"]?.GetValue<string>());
    }

    [TestMethod]
    public void Initialize_AdvertisesServerVersion()
    {
        var responses = McpHarness.Run(null, McpHarness.InitializeRequest);

        Assert.AreEqual(ClipMetaVersion.Current,
            responses[0]["result"]?["serverInfo"]?["version"]?.GetValue<string>());
    }

    [TestMethod]
    public void Initialize_EchoesRequestId()
    {
        var responses = McpHarness.Run(null, McpHarness.InitializeRequest);

        Assert.AreEqual(1, responses[0]["id"]?.GetValue<int>());
    }

    [TestMethod]
    public void ToolsList_ContainsClipGetMetadata_WithInputSchema()
    {
        var responses = McpHarness.Run(null,
            McpHarness.InitializeRequest,
            McpHarness.Request(2, "tools/list"));

        var tools = (JsonArray)responses[1]["result"]!["tools"]!;
        JsonNode? tool = tools.SingleOrDefault(t => t?["name"]?.GetValue<string>() == "clip_get_metadata");

        Assert.IsNotNull(tool, "clip_get_metadata not present in tools/list");
        Assert.IsFalse(string.IsNullOrWhiteSpace(tool["description"]?.GetValue<string>()));
        Assert.AreEqual("object", tool["inputSchema"]?["type"]?.GetValue<string>());
        var required = (JsonArray)tool["inputSchema"]!["required"]!;
        Assert.IsTrue(required.Any(r => r?.GetValue<string>() == "path"));
    }

    [TestMethod]
    public void ToolsList_ServedTwice_ReturnsSameTools()
    {
        // Guards the schema-DeepClone behavior: serving the registry twice must not throw
        // (a JsonNode can only have one parent) and must return identical content.
        var responses = McpHarness.Run(null,
            McpHarness.InitializeRequest,
            McpHarness.Request(2, "tools/list"),
            McpHarness.Request(3, "tools/list"));

        Assert.AreEqual(
            responses[1]["result"]!["tools"]!.ToJsonString(),
            responses[2]["result"]!["tools"]!.ToJsonString());
    }

    [TestMethod]
    public void Ping_ReturnsEmptyResult()
    {
        var responses = McpHarness.Run(null,
            McpHarness.InitializeRequest,
            McpHarness.Request(2, "ping"));

        Assert.AreEqual(2, responses[1]["id"]?.GetValue<int>());
        Assert.IsInstanceOfType<JsonObject>(responses[1]["result"]);
        Assert.IsNull(responses[1]["error"]);
    }

    [TestMethod]
    public void UnknownMethod_ReturnsMethodNotFound()
    {
        var responses = McpHarness.Run(null,
            McpHarness.InitializeRequest,
            McpHarness.Request(2, "resources/list"));

        Assert.AreEqual(JsonRpcErrorCodes.MethodNotFound,
            responses[1]["error"]?["code"]?.GetValue<int>());
    }

    [TestMethod]
    public void UnknownNotification_IsIgnoredSilently()
    {
        var responses = McpHarness.Run(null,
            McpHarness.InitializeRequest,
            """{"jsonrpc":"2.0","method":"notifications/whatever"}""",
            McpHarness.Request(2, "ping"));

        // Only the initialize and ping responses, nothing for the notification.
        Assert.AreEqual(2, responses.Count);
        Assert.AreEqual(2, responses[1]["id"]?.GetValue<int>());
    }

    [TestMethod]
    public void MalformedJson_ReturnsParseError_AndSessionSurvives()
    {
        var responses = McpHarness.Run(null,
            McpHarness.InitializeRequest,
            "{this is not json",
            McpHarness.Request(2, "ping"));

        Assert.AreEqual(3, responses.Count);
        Assert.AreEqual(JsonRpcErrorCodes.ParseError, responses[1]["error"]?["code"]?.GetValue<int>());
        // JSON-RPC requires id null when the request id could not be read.
        Assert.IsNull(responses[1]["id"], "parse-error response must carry id null");
        // The session kept going: the ping after the garbage was answered.
        Assert.AreEqual(2, responses[2]["id"]?.GetValue<int>());
    }

    [TestMethod]
    public void ToolsCall_UnknownTool_ReturnsInvalidParams()
    {
        var responses = McpHarness.Run(null,
            McpHarness.InitializeRequest,
            McpHarness.ToolCall(2, "no_such_tool", new JsonObject()));

        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams,
            responses[1]["error"]?["code"]?.GetValue<int>());
    }

    [TestMethod]
    public void ToolsCall_MissingName_ReturnsInvalidParams()
    {
        var responses = McpHarness.Run(null,
            McpHarness.InitializeRequest,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{}}""");

        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams,
            responses[1]["error"]?["code"]?.GetValue<int>());
    }

    [TestMethod]
    public void ExplicitNullId_ReturnsInvalidRequest()
    {
        // MCP forbids null ids; without explicit handling this parses identically to an absent
        // id and the request would be silently dropped as a notification.
        var responses = McpHarness.Run(null,
            """{"jsonrpc":"2.0","id":null,"method":"ping"}""");

        Assert.AreEqual(1, responses.Count);
        Assert.AreEqual(JsonRpcErrorCodes.InvalidRequest, responses[0]["error"]?["code"]?.GetValue<int>());
        Assert.IsNull(responses[0]["id"]);
    }

    [TestMethod]
    public void Initialize_BatchOnlyVersion20250326_IsNotClaimed()
    {
        // 2025-03-26 mandates batch-receive support this parser does not have; claiming it
        // would be a lie. A client requesting it gets our latest instead.
        var responses = McpHarness.Run(null, InitializeWithVersion("2025-03-26"));

        Assert.AreEqual(McpSession.LatestLegacyProtocolVersion,
            responses[0]["result"]?["protocolVersion"]?.GetValue<string>());
    }

    [TestMethod]
    public void StringRequestId_IsEchoedAsString()
    {
        var responses = McpHarness.Run(null,
            """{"jsonrpc":"2.0","id":"abc-123","method":"ping"}""");

        Assert.AreEqual("abc-123", responses[0]["id"]?.GetValue<string>());
    }
}
