# Segusum DSL VS Code extension

The extension uses the official VS Code language client and the standard LSP
stdio protocol. The C# server runs the shared parser, binder, and declaration
index. All open file-backed .seg buffers for the selected project are synchronized
with versions, including newly opened files. Definitions, completion, references
and rename use the same current set of buffers. C# source is read from the saved
Roslyn project; save modified C# documents before cross-language references or
rename. Untitled buffers and files outside the consumer project are not indexed.

## Build and install

Open the Segusum repository root in VS Code and run **DSL: Build & Install Segusum
VSIX (LSP)**. Alternatively, in Segusum.VSCode run `npm run package:install`.
This requires Node/npm, the .NET SDK, the existing `vsce` CLI and `code` on PATH.
The script installs locked dependencies, builds TypeScript, publishes the LSP
host in a separate Lsp configuration, then stages the extension in a temporary directory, packages and installs a fresh numeric patch version above the manifest, installed extensions and local VSIX files. Source package.json and package-lock.json remain unchanged. The VSIX is retained in this directory (ignored by Git). Run only one build/package operation at a time.
If packaging succeeded but installation failed, use **DSL: Install latest VSIX (no rebuild)** (`npm run install:latest`). To bypass a locked version without rebuilding, run **DSL: Package new VSIX (no rebuild)** (`npm run package:dev`), then install latest. The extension requires the ordinary VS Code CLI and default local extension directory; custom profiles/directories are not explicitly scanned.
Reload the Litgir VS Code window after installation. No host-path configuration
is needed. The old `segusum.toolingHostPath` setting is deprecated and ignored
so that an older 0.1.4 host cannot accidentally be started with the new client;
use `segusum.languageServerPath` only for an explicitly LSP-enabled external host.

F12, Shift+F12, F2 and Ctrl+Space use native VS Code language features in .seg
files. The Segusum context-menu commands remain available in C# files, without
overriding the C# language extension's own providers.

## Smoke test

Run **DSL: LSP smoke test Litgir (tranche 3)** from the Segusum repository.
It builds the host in the separate Benchmark configuration and exercises
standard LSP messages directly against Litgir. It opens two virtual unsaved
documents, tests changes and stale versions, checks unchanged disk notifications,
definition/references/completion/versioned rename, then closes the documents.
No game files are modified by this default test.

Run **DSL: selective invalidation Litgir (tranche 4)** for the expanded test.
It additionally creates one uniquely named temporary .seg in Gameplay, tests
create/change/save/close/external change/delete and an unchanged project-file
notification to exercise a structural reload. It removes the temporary file
in finally; no existing game file is overwritten. Avoid running a game build
during the test. The report verifies the number of actual MSBuild loads and
records individual timings. If forcibly terminated, remove the temporary file
named "Lsp tranche4 disk fixture ... .seg" if it remains.

## Invalidation

DSL save/watch events are coalesced by path and read on the next semantic query.
Unchanged text does not invalidate anything. Saving already analyzed open text
preserves the declaration index and bound model; cached ASTs are reusable across
disk and overlay slots. Real disk changes update the source inventory and world
directives without reopening MSBuild. C# changes and watched project/build
configuration changes still reopen MSBuild. Cross-language references/rename
and queries originating in C# may also trigger a deferred reload after a
real DSL disk change, because Roslyn's generated C# can be stale. Ordinary
DSL navigation/completion and purely DSL refactoring do not require this reload.
Unsaved C# remains unsupported; the existing refactor guards remain in place.
## Concurrent queries

The LSP coordinator applies document updates in arrival order and captures
immutable text/version/compilation snapshots. Unique F12 definitions run
on the coordinator's navigation path, independently of the serialized
semantic lane (completion, fallback definitions, references and rename).
A change to the document set cancels outstanding old-snapshot requests;
new completion requests cancel older completion work. Request deadlines
start on receipt: 15 seconds for definition/completion/references and
60 seconds for rename. Cancellation is cooperative; a Roslyn operation
or cache access that cannot be interrupted may still take time to finish.
Structural reloads, and the conservative generated-C# refactoring refresh,
drain active requests before accessing or disposing the old compilation.
The parser cache and Roslyn internals can still introduce short waits.

Run **DSL: concurrent semantic snapshots Litgir (tranche 5)** to run the
previous smoke checks and additional concurrent completion/F12,
cancellation and versioned-rename checks. This includes the temporary
disk fixture described above. The JSON report records completion and
definition latencies, actual response order and lane activity.

The previous baseline launch action remains available for legacy-protocol
performance comparison.

## Development

From this directory, `npm run build:dev` installs dependencies and builds
both extension and server. The extension-host launch action runs this build.
Generated node_modules, out and server directories are no longer checked in.

## Binding cache (tranche 6)

The binder caches C# metadata-name lookups (including misses), and editor
snapshots share compilation-owned world member, accessibility and receiver
member caches. C# compilation replacement discards all shared entries.
No DSL symbols, diagnostics, bound calls, or local scopes are shared.
The original one-argument DslBinder.Bind signature is retained for
binary compatibility with previously compiled source generators.

Run **DSL: binding cache Litgir (tranche 6)**. In addition to the earlier
checks it measures completion on three newly edited snapshots, compares
their completion names and references to the original, and records
binder profiles and generated-tree counts. It does not impose a timing
threshold because host load varies. Missing generated trees are explicitly
reported and must be investigated before comparing compiler performance.

Private consumer symbols are not committed in the engine. Supply `--source`, `--symbol` and optionally `--definition-file` for the additional real-consumer definition probe. The public default runs the synthetic fixtures. The protocol baseline takes `--symbol` explicitly.
