// clipmetamcp/Tools/QueueTools.cs
using System.Text.Json.Nodes;
using ClipMetaCore.Logging;
using ClipMetaCore.Schema;
using ClipMetaCore.Watching;
using ClipMetaCore.Write;

namespace ClipMetaMcp.Tools;

/// <summary>
/// Registers the deferred-tag queue tools. A clip that is playing is locked against our write, so
/// these persist a CONFIRMED tag and drain the queue as locks clear. The queue never resolves or
/// guesses, the caller passes an already-resolved path (from library_watching, confirmed with the
/// user when confidence was low). Every drain runs under the cross-process <see cref="WriteGate"/>
/// keyed on the queue file (and each write inside it under the per-clip lock), so a drain can
/// never race another process's enqueue/drain on the queue, nor a direct write at
/// <c>File.Replace</c>.
/// </summary>
public static class QueueTools
{
    /// <summary>
    /// Registers the queue tools against the given sandbox. When <paramref name="pump"/> is supplied,
    /// each enqueue wakes it so the background drain lands the tag the moment the player's lock clears
    /// (zero-touch flush for the last clip); null disables that, the queue still drains
    /// opportunistically on the next watched-clip call and via library_flush_queue. When
    /// <paramref name="journal"/> is supplied, <c>library_flush_queue</c> and <c>library_queue_status</c>
    /// surface any tags the background pump auto-flushed since the last call as <c>autoFlushed</c>
    /// (report-once: <see cref="DrainJournal.TakePending"/> clears the buffer).
    /// </summary>
    /// <remarks>
    /// <paramref name="watcher"/> and <paramref name="ledger"/> feed only <c>library_tag_watching</c>,
    /// which runs the same resolution as <c>library_watching</c> (pass the same instances Program.cs
    /// gives <see cref="ReadTools"/>); null keeps the live-poll fallback, as in ReadTools.
    /// </remarks>
    public static void RegisterAll(
        ToolRegistry registry, LibrarySandbox sandbox,
        QueueDrainPump? pump = null, DrainJournal? journal = null,
        ReviewWatcher? watcher = null, SelfActionLedger? ledger = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(sandbox);

        registry.Register(new ToolDefinition(
            "library_queue_tag",
            "Queues a metadata tag for a clip that is currently being played (and therefore locked " +
            "against writing). Pass the clip 'path' you already resolved with library_watching and " +
            "confirmed, this tool does NOT resolve or guess. 'fields' maps field names to string " +
            "values (empty string deletes), exactly like clip_set_fields. For searchability, put " +
            "people in 'players' and searchable nouns/moments (objects, places, events) in 'tags' " +
            "rather than burying them in free-text 'notes', those three fields ACCUMULATE across " +
            "re-tags of the same clip (notes join as prose; tags/players merge), while game/rating " +
            "replace. The tag is written " +
            "automatically the next time you call a watched-clip tool after the player advances " +
            "(the lock clears), or immediately via library_flush_queue. Requires a configured library. " +
            "Name players up front in the optional 'roster' arg to reduce unknown-player advisories.",
            QueueTagSchema(),
            args => QueueTag(args, sandbox, pump),
            clipPath => new JsonObject
            {
                ["path"] = clipPath,
                ["fields"] = new JsonObject { ["tags"] = "headshot" },
            }));

        registry.Register(new ToolDefinition(
            "library_flush_queue",
            "Writes every queued deferred tag whose clip is no longer locked, use after you stop " +
            "and close the player on the LAST clip, when there is no next watched-clip call to drain " +
            "the queue. Returns what was written, what is still locked (will retry), and what was " +
            "dropped because the clip is gone. Requires a configured library.",
            NoArgsSchema(),
            args => FlushQueue(args, sandbox, journal),
            _ => new JsonObject()));

        registry.Register(new ToolDefinition(
            "library_queue_status",
            "Lists the deferred tags waiting to be written: the clip, which fields will change, how " +
            "long it has waited, and whether it is still locked. Read-only. Requires a configured library.",
            NoArgsSchema(),
            args => QueueStatus(args, sandbox, journal),
            _ => new JsonObject()));

        registry.Register(new ToolDefinition(
            "library_tag_watching",
            "FAST PATH for 'tag this clip' / 'tag what I'm watching' / 'tag the clip I just saved': " +
            "resolves the watched clip AND tags it in ONE call. Prefer this over library_watching " +
            "followed by a write tool. It tags ONLY when the resolver has a single high-confidence " +
            "live target (the same rule library_watching documents for 'you may tag it'); then " +
            "'tagged' is true and 'landed' is 'written' (on disk now), 'queued' (the player still " +
            "holds the clip; it is written automatically when the player advances or closes), or " +
            "'dropped' (the clip disappeared before the write; tell the user). " +
            "Otherwise NOTHING is written: 'tagged' is false, 'reason' says why, and 'watching' holds " +
            "the full library_watching result, so confirm the clip with the user and then call " +
            "library_queue_tag with the chosen path (do not call library_watching again). " +
            "'fields', 'roster' and the accumulate rules are exactly those of library_queue_tag " +
            "(notes/tags/players accumulate, the rest replace, empty string deletes); 'spoken_at' is " +
            "exactly that of library_watching. Mention any 'review' advisories to the user. " +
            "Requires a configured library.",
            TagWatchingSchema(),
            args => TagWatching(args, sandbox, pump, journal, watcher, ledger),
            _ => new JsonObject { ["fields"] = new JsonObject { ["tags"] = "headshot" } }));
    }

    private static JsonObject TagWatchingSchema()
    {
        JsonObject schema = QueueTagSchema();
        var properties = (JsonObject)schema["properties"]!;
        properties.Remove("path");
        properties["spoken_at"] = new JsonObject
        {
            ["type"] = "string",
            ["description"] = "Optional ISO-8601 time the user dictated this tag; binds the clip that " +
                              "was playing at that instant (see library_watching).",
        };
        schema["required"] = new JsonArray("fields");
        return schema;
    }

    private static JsonObject QueueTagSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["path"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "Path to the .mp4 you already resolved and confirmed. " +
                                  "Absolute, or relative to the library root.",
            },
            ["fields"] = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "Field name → string value. Empty string deletes the field.",
                ["additionalProperties"] = new JsonObject { ["type"] = "string" },
            },
            ["roster"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Optional: tonight's player names. A 'players' value outside this list " +
                                  "and the library's known players is flagged (not blocked) so you can " +
                                  "confirm it's a person and not a tag. Name players up front to reduce flags.",
            },
        },
        ["required"] = new JsonArray("path", "fields"),
    };

    private static JsonObject NoArgsSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(),
    };

    // ── Handlers ─────────────────────────────────────────────────────────────────────────

    private static JsonObject QueueTag(JsonObject? args, LibrarySandbox sandbox, QueueDrainPump? pump = null)
    {
        // Library-sandbox check IS the "dumb queue" guard: the path must be a real .mp4 in-library.
        string fullPath = sandbox.ResolveWritePath(ReadTools.GetRequiredString(args, "path"));

        if (args?["fields"] is not JsonObject fieldArgs || fieldArgs.Count == 0)
            throw new ToolException(
                "The 'fields' argument is required: an object mapping field names to string values, " +
                "e.g. { \"tags\": \"headshot\" }.");

        var mutation = new MetadataMutation();
        foreach (var pair in fieldArgs)
        {
            if (pair.Value is not JsonValue value || !value.TryGetValue(out string? text))
                throw new ToolException($"Field '{pair.Key}' must have a string value (use \"\" to delete it).");

            string atom = ClipMetaSchema.AtomName(pair.Key);
            // Per-field semantics so re-tagging a clip ACCUMULATES instead of overwriting: notes
            // (prose), tags and players (lists) append; game/rating/timecode/custom replace. An
            // empty value is always the delete idiom (a set that Normalizer turns into a delete).
            if (text.Length > 0 && ClipMetaSchema.QueueAppendFields.Contains(pair.Key))
                mutation.AppendFields[atom] = text;
            else
                mutation.SetFields[atom] = text;
        }

        // Capture players value for advisory check before the drain/enqueue steps.
        string? playersValue = fieldArgs[ClipMetaSchema.Players] is JsonValue pv &&
            pv.TryGetValue(out string? pvs) ? pvs : null;

        string root = sandbox.RequireRoot();
        DrainReport drain = DrainUnderGate(root);   // opportunistic: land anything already freed
        TagQueue.Enqueue(root, fullPath, mutation, confidence: "high");

        // Wake the background pump ONLY for a clip that is currently LOCKED, that is the case the
        // pump exists for (zero-touch landing when the player closes). An UNLOCKED queued tag is left
        // for the foreground drain (the next watched-clip call or an explicit library_flush_queue) so
        // it reports under `written`, not `autoFlushed`. The pump idles on an event, so not waking it
        // means it never races that foreground flush. (dogfood §4.4)
        if (LockProbe.IsInUse(fullPath))
            pump?.Wake();

        var result = new JsonObject
        {
            ["queued"] = fullPath,
            ["pending"] = TagQueue.Status(root, LockProbe.IsInUse).Count,
            ["drained"] = DrainJson(drain),
        };
        if (ReadTools.UnknownPlayerReview(playersValue, root, args?["roster"] as JsonArray) is { } review)
            result["review"] = review;
        return result;
    }

    /// <summary>
    /// The one-call fast path: resolve the watched clip, and when (and only when) the resolver's own
    /// verdict is a single confident live target, tag it through the same queue path as
    /// <c>library_queue_tag</c>, then drain once so an unlocked clip lands in this same call.
    /// The decision is the resolver's, not a new heuristic: see <see cref="AutoTagTarget"/>.
    /// </summary>
    private static JsonObject TagWatching(
        JsonObject? args, LibrarySandbox sandbox, QueueDrainPump? pump, DrainJournal? journal,
        ReviewWatcher? watcher, SelfActionLedger? ledger)
    {
        // Refuse a bad 'fields' BEFORE resolving: resolution marks the bound segment as consumed,
        // which must not happen for a call that was never going to tag anything.
        if (args?["fields"] is not JsonObject fields || fields.Count == 0)
            throw new ToolException(
                "The 'fields' argument is required: an object mapping field names to string values, " +
                "e.g. { \"tags\": \"headshot\" }.");

        var watchArgs = new JsonObject();
        if (args["spoken_at"] is { } spokenAt)
            watchArgs["spoken_at"] = spokenAt.DeepClone();
        JsonObject watching = ReadTools.Watching(watchArgs, sandbox, watcher, ledger, journal);

        if (AutoTagTarget(watching, out string reason) is not { } target)
            return new JsonObject { ["tagged"] = false, ["reason"] = reason, ["watching"] = watching };

        var queueArgs = new JsonObject { ["path"] = target, ["fields"] = fields.DeepClone() };
        if (args["roster"] is { } roster)
            queueArgs["roster"] = roster.DeepClone();
        JsonObject queued = QueueTag(queueArgs, sandbox, pump);

        // QueueTag drains BEFORE it enqueues, so an unlocked target is still sitting in the queue:
        // drain once more so it lands now and reports under 'written' (never a silent later flush).
        DrainReport drain = DrainUnderGate(sandbox.RequireRoot());
        string fullPath = queued["queued"]!.GetValue<string>();
        bool written = drain.Written.Contains(fullPath, StringComparer.OrdinalIgnoreCase);

        var result = new JsonObject
        {
            ["tagged"] = true,
            ["path"] = fullPath,
            ["name"] = Path.GetFileName(fullPath),
            ["source"] = watching["candidates"]![0]!["source"]!.GetValue<string>(),
            // 'dropped' = the clip vanished between resolve and write; never report that as queued.
            ["landed"] = written ? "written"
                : drain.Dropped.Contains(fullPath, StringComparer.OrdinalIgnoreCase) ? "dropped"
                : "queued",
        };

        // Advisories from both halves ride along (resolver review flags + unknown-player flags).
        var review = new JsonArray();
        foreach (JsonObject source in new[] { watching, queued })
            if (source["review"] is JsonArray flags)
                foreach (JsonNode? flag in flags)
                    review.Add(flag!.DeepClone());
        if (review.Count > 0)
            result["review"] = review;
        if (watching["advisory"] is { } advisory)
            result["advisory"] = advisory.DeepClone();
        if (watching["autoFlushed"] is JsonArray { Count: > 0 } autoFlushed)
            result["autoFlushed"] = autoFlushed.DeepClone();
        return result;
    }

    /// <summary>
    /// Decides whether a <c>library_watching</c> response names a clip that may be tagged without
    /// asking the user, and returns its path; otherwise null with a model-readable
    /// <paramref name="reason"/>. Pure function over the response JSON, so it applies exactly the
    /// rule the <c>library_watching</c> description gives the model: a live target exists, no
    /// blocking warning, and the top candidate is high-confidence with no note to confirm.
    /// </summary>
    internal static string? AutoTagTarget(JsonObject watching, out string reason)
    {
        if (watching["warning"] is JsonObject warning)
        {
            reason = warning["message"]?.GetValue<string>() ?? "The resolver raised a warning.";
            return null;
        }
        if (watching["anyLiveTarget"]?.GetValue<bool>() != true)
        {
            reason = "No clip is open in a player or freshly saved, so every candidate is only a " +
                     "recency guess. Confirm the exact clip with the user.";
            return null;
        }
        if (watching["candidates"] is not JsonArray { Count: > 0 } candidates ||
            candidates[0] is not JsonObject top)
        {
            reason = "The resolver found no candidate clip.";
            return null;
        }
        if (top["confidence"]?.GetValue<string>() != "high")
        {
            reason = "More than one clip could be the one meant. Confirm which with the user.";
            return null;
        }
        if (top["note"] is JsonValue note)
        {
            reason = note.GetValue<string>();
            return null;
        }
        reason = string.Empty;
        return top["path"]!.GetValue<string>();
    }

    private static JsonObject FlushQueue(JsonObject? args, LibrarySandbox sandbox, DrainJournal? journal = null)
    {
        string root = sandbox.RequireRoot();
        DrainReport drain = DrainUnderGate(root);
        var result = DrainJson(drain);
        result["autoFlushed"] = AutoFlushedJson(journal);
        return result;
    }

    private static JsonObject QueueStatus(JsonObject? args, LibrarySandbox sandbox, DrainJournal? journal = null)
    {
        string root = sandbox.RequireRoot();
        var entries = new JsonArray();
        foreach (QueueStatusEntry e in TagQueue.Status(root, LockProbe.IsInUse))
        {
            var fields = new JsonArray();
            foreach (string f in e.ChangedFields) fields.Add(f);
            entries.Add(new JsonObject
            {
                ["path"] = e.ClipPath,
                ["changedFields"] = fields,
                ["ageSeconds"] = Math.Round(e.AgeSeconds, 1),
                ["locked"] = e.Locked,
            });
        }
        return new JsonObject
        {
            ["pending"] = entries.Count,
            ["entries"] = entries,
            ["autoFlushed"] = AutoFlushedJson(journal),
        };
    }

    /// <summary>
    /// Builds the <c>autoFlushed</c> array from the journal: tags the background pump wrote
    /// since the last foreground call. Report-once, <see cref="DrainJournal.TakePending"/> clears.
    /// Called from both queue tools and <see cref="ReadTools.Watching"/> (DRY single source of shape).
    /// <c>agoSeconds</c> is clamped to ≥ 0 so a sub-millisecond race never emits -0.0.
    /// </summary>
    internal static JsonArray AutoFlushedJson(DrainJournal? journal)
    {
        var arr = new JsonArray();
        foreach (DrainedTag t in journal?.TakePending() ?? Array.Empty<DrainedTag>())
        {
            var fields = new JsonArray();
            foreach (string f in t.Fields) fields.Add(f);
            arr.Add(new JsonObject
            {
                ["path"] = t.Path,
                ["fields"] = fields,
                ["agoSeconds"] = Math.Max(0.0, Math.Round((DateTimeOffset.UtcNow - t.WhenUtc).TotalSeconds, 1)),
            });
        }
        return arr;
    }

    /// <summary>
    /// Drains the queue under the shared cross-process gate (keyed on the queue file, so drains
    /// from other clipmeta processes serialize too), with the real probe/engine. The gate is
    /// reentrant with the lock <see cref="TagQueue.Drain"/> takes internally.
    /// </summary>
    private static DrainReport DrainUnderGate(string root)
    {
        using IDisposable gate = WriteGate.Acquire(TagQueue.QueuePath(root));
        return TagQueue.Drain(root, new Mp4Writer(), NullLogger.Instance, LockProbe.IsInUse);
    }

    private static JsonObject DrainJson(DrainReport drain) => new()
    {
        ["written"] = ToArray(drain.Written),
        ["stillQueued"] = ToArray(drain.StillQueued),
        ["dropped"] = ToArray(drain.Dropped),
    };

    private static JsonArray ToArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (string v in values) array.Add(v);
        return array;
    }
}
