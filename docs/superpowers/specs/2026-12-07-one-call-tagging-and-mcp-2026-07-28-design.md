# One-call tagging and the MCP 2026-07-28 upgrade

Date: 2026-12-07. Status: implemented on branch `feat/one-call-tag-and-mcp-2026-07-28`.
Short design (a small change), written the same day as the build.

## Problem

The owner rarely uses ClipMeta through Claude because "the tool calls and responses are just too
slow by a bit." He asked whether the new MCP revision, the Jev decision model, or "code mode"
could make it feel smooth.

## What was measured first

Timed over real stdio against the published server and a 15-clip library:

| Step | Time |
|---|---|
| Process start to first answer (once per host launch) | about 950 ms |
| `library_watching`, first call | 276 ms |
| `library_watching`, later calls | about 15 ms |
| `library_list`, `library_vocab`, `library_queue_status` | 1 to 25 ms |

The server is not the slow part. Tagging the watched clip costs the model two tool calls
(`library_watching`, then a write tool), and each tool call is a full model turn of several
seconds. The lever is the NUMBER OF MODEL TURNS, not server speed.

## Approaches considered

1. **Adopt the Jev model** (TypeSafe's non-generative decision model: given an input and a fixed
   list of options it returns probabilities in roughly 70 to 500 ms). Rejected. The decision in
   this workflow ("is there exactly one clip I may tag?") is already made by `WatchingResolver`
   with plain rules in about 15 ms. A hosted model would add a network hop, a paid dependency, and
   break the zero-dependency rule, to re-decide something the code already knows.
2. **Code mode** (the host lets the model write one script that makes several tool calls in one
   turn). The right idea, but it is a HOST feature. Nothing found says Claude Desktop does this for
   local stdio servers, and a server cannot switch it on.
3. **Collapse the turns server-side** (chosen). One tool does resolve + decide + tag. This is the
   Jev idea rolled by hand: the fast deterministic decider (the resolver) acts alone when it is
   confident, and hands the question back to the slow model only when it is not. It is also what
   code mode would have bought, without needing the host.
4. **Protocol upgrade to 2026-07-28.** Done because it was asked for and a step plan already
   existed (the maintainer's private working notes, not in this repo), NOT as a speed fix: it
   changes no per-call latency.

## Design

### `library_tag_watching` (tool 19, in `QueueTools`)

Arguments: `fields` (required), `roster`, `spoken_at`. Flow:

1. Validate `fields` before resolving (resolution marks a review segment as consumed).
2. Run the exact `library_watching` handler (`ReadTools.Watching`, now `internal`).
3. `QueueTools.AutoTagTarget` (pure, over the response JSON) returns a path only when:
   no `warning`, `anyLiveTarget` true, at least one candidate, top candidate `confidence` is
   `high`, and it carries no `note`. This is the rule the `library_watching` description already
   gives the model. No new heuristic.
4. Confident: call the `library_queue_tag` handler with that path (same accumulate semantics,
   same roster advisory), then drain once more so an unlocked clip lands now. Response:
   `tagged: true`, `path`, `name`, `source`, `landed` (`written`, `queued`, or `dropped`), plus
   any `review`, `advisory`, `autoFlushed`.
5. Not confident: write nothing. Response: `tagged: false`, `reason`, and the whole `watching`
   result, so the model confirms with the user and calls `library_queue_tag` without a second
   `library_watching`.

Non-goals: no change to the resolver, the queue, or the existing 18 tools. The self-action ledger
is not marked by this path, matching `library_queue_tag` today.

### MCP 2026-07-28, served beside the handshake era

Era is decided per request and never remembered (the revision forbids relying on earlier
requests). A request whose `params._meta` names `io.modelcontextprotocol/protocolVersion` is
stateless-era; `initialize` and everything else is handshake-era and byte-identical to before.

- `server/discover`: `supportedVersions`, `capabilities`, `ttlMs`, `cacheScope`, stamped.
- Stateless results are stamped with `resultType: "complete"` and server identity in `_meta`.
- Stateless `tools/list` adds `ttlMs` (300000) and `cacheScope` ("public": same list for every
  caller, no user data).
- A version other than `2026-07-28` in `_meta`: error `-32022` with `data.supported` and
  `data.requested`. Missing `clientCapabilities`: `-32602`.
- `ping` answers handshake-era callers only; a stateless `ping` is Method not found.

## Risks

| Risk | Mitigation |
|---|---|
| The fast path tags the wrong clip | It tags only on the resolver's existing "may tag" verdict; every other case writes nothing. Pure-function test covers each refusal branch. |
| The model keeps using the two-call flow | The description says "prefer this" and leads with the trigger phrases. Unverified until dogfooded in a real host. |
| No real 2026-07-28 client has been tried | Covered by our own tests and a raw stdio probe only. An MCP Inspector run against the built server is still open. |
| Handshake-era regressions | Interleaved legacy/modern test; all pre-existing protocol tests unchanged and passing. |

## Definition of done

- `dotnet build`: 0 warnings, 0 errors. `clipmetamcp.Tests`: full project green (151), including
  the surface-order test and the end-to-end single-fresh-save test.
- Docs updated in the same change: `CLAUDE.md`, `README.md`, `docs/index.html`, migration notes.
- Not done here: version bump, release notes, repack, reinstall. The installed bundle keeps the
  old behaviour until those run.
