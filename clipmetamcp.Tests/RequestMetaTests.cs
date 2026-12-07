using System.Text.Json.Nodes;
using ClipMetaMcp.Protocol;

namespace ClipMetaMcp.Tests;

/// <summary>
/// Pure parse tests for <see cref="RequestMeta"/>: what makes a request stateless-era ("modern")
/// versus legacy is decided here, from one request's params and nothing else.
/// </summary>
[TestClass]
public class RequestMetaTests
{
    private static JsonNode Params(string json) => JsonNode.Parse(json)!;

    [TestMethod]
    public void TryParse_NoModernVersion_IsLegacy()
    {
        Assert.IsNull(RequestMeta.TryParse(null), "no params");
        Assert.IsNull(RequestMeta.TryParse(Params("""{"name":"x"}""")), "params without _meta");
        Assert.IsNull(RequestMeta.TryParse(Params("""{"_meta":{"progressToken":1}}""")), "_meta without the version key");
        Assert.IsNull(RequestMeta.TryParse(Params("""{"_meta":{"io.modelcontextprotocol/protocolVersion":7}}""")),
            "a non-string version is not a modern request");
    }

    [TestMethod]
    public void TryParse_VersionPresent_ParsesVersionAndCapabilities()
    {
        RequestMeta? withCaps = RequestMeta.TryParse(Params(
            """{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}"""));
        Assert.AreEqual("2026-07-28", withCaps!.ProtocolVersion);
        Assert.IsTrue(withCaps.HasClientCapabilities);

        RequestMeta? noCaps = RequestMeta.TryParse(Params(
            """{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}"""));
        Assert.IsFalse(noCaps!.HasClientCapabilities, "absent capabilities");

        RequestMeta? wrongType = RequestMeta.TryParse(Params(
            """{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":"yes"}}"""));
        Assert.IsFalse(wrongType!.HasClientCapabilities, "capabilities must be a JSON object");
    }

    [TestMethod]
    public void TryParse_NestedObjectTrap_IsLegacy()
    {
        // The keys are FLAT strings containing a slash. A nested object is not the same thing.
        Assert.IsNull(RequestMeta.TryParse(Params(
            """{"_meta":{"io":{"modelcontextprotocol":{"protocolVersion":"2026-07-28"}}}}""")));
    }
}
