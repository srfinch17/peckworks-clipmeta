using System.Text.Json.Nodes;
using ClipMetaCore.Logging;
using ClipMetaCore.Watching;
using ClipMetaMcp.Protocol;
using ClipMetaMcp.Tools;

namespace ClipMetaMcp.Tests.Helpers;

/// <summary>
/// Drives a complete <see cref="McpSession"/> in-process over string streams, no child process,
/// no Claude, and returns the parsed response lines in order.
/// </summary>
internal static class McpHarness
{
    /// <summary>
    /// A standard initialize request. Derives the version from the session's own constant so a
    /// protocol bump cannot leave the tests silently pinned to a stale version.
    /// </summary>
    public static readonly string InitializeRequest = new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = 1,
        ["method"] = "initialize",
        ["params"] = new JsonObject
        {
            ["protocolVersion"] = McpSession.LatestLegacyProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "tests", ["version"] = "1.0" },
        },
    }.ToJsonString();

    /// <summary>
    /// Feeds <paramref name="requestLines"/> through a fresh session whose tools are sandboxed
    /// to <paramref name="libraryRoot"/> (null = unconfigured) and returns one parsed JsonObject
    /// per response line.
    /// </summary>
    public static IReadOnlyList<JsonObject> Run(string? libraryRoot, params string[] requestLines)
    {
        var registry = new ToolRegistry();
        var sandbox = new LibrarySandbox(libraryRoot);
        ReadTools.RegisterAll(registry, sandbox);
        WriteTools.RegisterAll(registry, sandbox);
        QueueTools.RegisterAll(registry, sandbox);

        using var input = new StringReader(string.Concat(requestLines.Select(line => line + "\n")));
        using var output = new StringWriter();
        new McpSession(input, output, registry, NullLogger.Instance).Run();

        return output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => (JsonObject)JsonNode.Parse(line)!)
            .ToList();
    }

    /// <summary>
    /// Like <see cref="Run"/>, but wires a shared <paramref name="ledger"/> into both
    /// <see cref="ReadTools"/> and <see cref="WriteTools"/>. Use this when a test needs to
    /// verify that a write marks the ledger and a subsequent watch call honours that mark, 
    /// the same instance must back both, mirroring <c>Program.cs</c> production wiring.
    /// </summary>
    public static IReadOnlyList<JsonObject> RunWithLedger(
        string? libraryRoot, SelfActionLedger ledger, params string[] requestLines)
    {
        var registry = new ToolRegistry();
        var sandbox = new LibrarySandbox(libraryRoot);
        ReadTools.RegisterAll(registry, sandbox, watcher: null, ledger: ledger);
        WriteTools.RegisterAll(registry, sandbox, ledger);
        QueueTools.RegisterAll(registry, sandbox);

        using var input = new StringReader(string.Concat(requestLines.Select(line => line + "\n")));
        using var output = new StringWriter();
        new McpSession(input, output, registry, NullLogger.Instance).Run();

        return output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => (JsonObject)JsonNode.Parse(line)!)
            .ToList();
    }

    /// <summary>
    /// Like <see cref="Run"/>, but wires a shared <paramref name="journal"/> into
    /// <see cref="ReadTools"/> so <c>library_watching</c> surfaces pump auto-flushes as
    /// <c>autoFlushed</c> (report-once). Use this to verify drain-visibility behaviour, 
    /// the same journal instance must back both the pump and the tool registration, mirroring
    /// <c>Program.cs</c> production wiring.
    /// </summary>
    public static IReadOnlyList<JsonObject> RunWithJournal(
        string? libraryRoot, DrainJournal journal, params string[] requestLines)
    {
        var registry = new ToolRegistry();
        var sandbox = new LibrarySandbox(libraryRoot);
        ReadTools.RegisterAll(registry, sandbox, watcher: null, ledger: null, journal: journal);
        WriteTools.RegisterAll(registry, sandbox);
        QueueTools.RegisterAll(registry, sandbox, pump: null, journal: journal);

        using var input = new StringReader(string.Concat(requestLines.Select(line => line + "\n")));
        using var output = new StringWriter();
        new McpSession(input, output, registry, NullLogger.Instance).Run();

        return output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => (JsonObject)JsonNode.Parse(line)!)
            .ToList();
    }

    /// <summary>
    /// Like <see cref="Run"/>, but wires a real <paramref name="pump"/> + shared <paramref name="journal"/>
    /// into the queue tools (and the journal into <see cref="ReadTools"/>), mirroring <c>Program.cs</c>
    /// production wiring. Use this to exercise the background-pump path the plain harness never wires
    /// (its <c>pump:null</c> hides §4.4). The caller owns the pump's lifecycle (Start/Dispose).
    /// </summary>
    public static IReadOnlyList<JsonObject> RunWithPump(
        string? libraryRoot, QueueDrainPump pump, DrainJournal journal, params string[] requestLines)
    {
        var registry = new ToolRegistry();
        var sandbox = new LibrarySandbox(libraryRoot);
        ReadTools.RegisterAll(registry, sandbox, watcher: null, ledger: null, journal: journal);
        WriteTools.RegisterAll(registry, sandbox);
        QueueTools.RegisterAll(registry, sandbox, pump: pump, journal: journal);

        using var input = new StringReader(string.Concat(requestLines.Select(line => line + "\n")));
        using var output = new StringWriter();
        new McpSession(input, output, registry, NullLogger.Instance).Run();

        return output.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => (JsonObject)JsonNode.Parse(line)!)
            .ToList();
    }

    /// <summary>Builds a tools/call request line for <paramref name="tool"/>.</summary>
    public static string ToolCall(int id, string tool, JsonObject arguments) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments },
        }.ToJsonString();

    /// <summary>
    /// Builds a stateless-era (2026-07-28) request line: <paramref name="parameters"/> (or an empty
    /// object) stamped with the required per-request <c>_meta</c>. <paramref name="version"/>
    /// defaults to the newest revision; <paramref name="withCapabilities"/> false omits the
    /// required capabilities key, to exercise the malformed-request refusal.
    /// </summary>
    public static string ModernRequest(
        int id, string method, JsonObject? parameters = null,
        string version = McpSession.LatestProtocolVersion, bool withCapabilities = true)
    {
        var meta = new JsonObject { [RequestMeta.ProtocolVersionKey] = version };
        if (withCapabilities)
            meta[RequestMeta.ClientCapabilitiesKey] = new JsonObject();
        parameters ??= new JsonObject();
        parameters["_meta"] = meta;
        return new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters,
        }.ToJsonString();
    }

    /// <summary>Builds a parameterless request line (tools/list, ping).</summary>
    public static string Request(int id, string method) =>
        new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method }.ToJsonString();
}
