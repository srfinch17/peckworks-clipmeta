Tag your game clips by voice, the moment they happen. clipmeta writes searchable metadata **inside** your MP4 files, so the tags travel with the clip.

## What's new in v1.2.0

This release makes voice tagging quicker and brings the Claude Desktop extension up to the current MCP protocol. It builds on v1.1.0; your files and existing tags are untouched by the upgrade.

- **Tag the clip you're watching in one step.** A new `library_tag_watching` tool finds the clip you are watching (or just saved from a game) and tags it in a single call. Before, Claude needed two calls for this, and each call is a pause while it thinks. It tags only when there is exactly one confident match. In every other case it writes nothing and asks you which clip you meant.
- **Speaks the current MCP protocol (2026-07-28).** The extension now answers both the newer stateless style and the older handshake style, so it works with current and older hosts alike. Nothing changes in how you use it.
- **All earlier safety carries forward.** Verified, all-or-nothing writes; the hard clips-folder sandbox; refusal on damaged or non-standard files.

**Project site:** https://srfinch17.github.io/peckworks-clipmeta/

> Windows 10 / 11 (64-bit). The binaries are self-contained, so you do **not** need to install .NET.

## Which file do I download?

| File | What it is |
|---|---|
| **`clipmeta.mcpb`** | The Claude Desktop extension for voice tagging. **Start here.** This is the whole thing; it does not need anything else. |
| `clipmeta-unpacked.zip` | The same extension, unpacked. Use this **only** if installing the `.mcpb` does nothing (a known bug in the Microsoft Store build of Claude Desktop). |
| `clipmeta-cli-win-x64.zip` | Optional command-line tools (`clipmetascribe`, `clipmetaview`) for people who prefer a terminal. **Not required** for the Claude Desktop experience. |

## Install for Claude Desktop (the main way)

1. Download **`clipmeta.mcpb`** below.
2. Open Claude Desktop, go to **Settings** then **Extensions**.
3. Open **Advanced settings**, then **Extension Developer**, then **Install Extension...**
4. Pick the `clipmeta.mcpb` you downloaded.
5. When prompted, choose your **clips folder**. clipmeta can only ever read or write files inside this folder (a hard sandbox).

That is the entire install. No terminal. In any conversation you can now say *"tag that last clip..."* and Claude resolves which clip you mean and tags it.

**If step 4 does nothing** (the Microsoft Store build of Claude Desktop has a known install bug): download `clipmeta-unpacked.zip`, extract it, and use **Install Unpacked Extension** pointed at the extracted folder instead.

## Install the command-line tools (optional)

1. Download and extract **`clipmeta-cli-win-x64.zip`**.
2. Run from a terminal, for example: `.\clipmetascribe.exe "clip.mp4" --list`
3. Optional: add the folder to your PATH to call the tools from anywhere. See the included `README.txt`.

## Good to know

- **Windows only** for now. Reading, writing, and search are portable, but the live "which clip am I watching" resolution is Windows-only in this v1.x line.
- The binaries are **not code-signed**, so Windows SmartScreen may warn "unknown publisher" on first run. Click **More info**, then **Run anyway**. (Real code signing needs a paid certificate.)
- **Your footage is safe by design.** Every write goes to a temp file that is re-parsed and verified byte-for-byte before an all-or-nothing swap; if any check fails, your original is left untouched. Try it on copies until you trust it.

Full source, the safety engineering, and the gaming-vs-review decision trees are on the [project site](https://srfinch17.github.io/peckworks-clipmeta/).
