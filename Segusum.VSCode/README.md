# Segusum DSL VS Code extension (0.1.5)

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
host into the VSIX in a separate Lsp configuration, and installs 0.1.5.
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
documents, tests changes and stale versions, reloads the disk workspace,
checks definition/references/completion/versioned rename, then closes the
documents. No game files are modified. A JSON report is printed at the end.
The previous baseline launch action remains available for legacy-protocol
performance comparison. Invalidation is still a full MSBuild reload;
semantic requests are still serialized in this tranche.

## Development

From this directory, `npm run build:dev` installs dependencies and builds
both extension and server. The extension-host launch action runs this build.
Generated node_modules, out and server directories are no longer checked in.
