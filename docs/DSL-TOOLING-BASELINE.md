# DSL tooling modernization — tranche 1 baseline

Baseline source: Segusum `574d102af35a32186314ed02165d250190326d3d`.
Litgir source inspected: `1092d818d7dbaa82dd0ae6e4c54fcdbaf6a07976`.
The actual standalone call `<consumer-symbol>` is present in Gameplay/ActionHandlers.seg. The exact reason for its navigation failure is not established yet. The regression fixtures independently characterize the missing-required-argument defect for both DSL and C# calls.

## Run locally

Open the Segusum repository in VS Code and run **DSL: baseline Litgir (tranche 1)**. It builds the tooling host in the separate Benchmark configuration (bin/Benchmark/net8.0), without replacing DLLs in use by the installed extension, and runs a read-only benchmark against a sibling Litgir checkout. No environment variables required. If the project is elsewhere:

```sh
node Segusum.VSCode/test/semanticBaseline.mjs --build --project "/path/to/consumer.csproj" --source "/path/to/consumer.seg" --symbol "<consumer-symbol>"
dotnet test Segusum.Scripting.Generator.Tests/Segusum.Scripting.Generator.Tests.csproj --filter FullyQualifiedName~DefinitionWithMissingRequiredArgument
```

The report goes to the OS temp directory by default (or pass --report). It records commits, tracked working-tree changes, host stderr with existing parser/binder/MSBuild timings, and end-to-end cold/warm, dirty-overlay, completion, references, invalidation and concurrent-request queue timings. Missing definitions are observations, not benchmark crashes. Host/protocol failures produce a nonzero exit code. The tranche 2 regression now expects navigation to succeed for unique declarations despite missing arguments, while preserving compiler diagnostics and keeping rename/references on bound symbols.

## Acceptance and scope

- No production parser, binder, host or extension changes in tranche 1.
- Keep the same consumer checkout and machine for comparisons; distinguish cold from warm and include queue time.
- Capture actual baseline before changing the implementation; no performance targets are asserted by automated tests.
- Next: declaration lookup independent of argument validation, followed by LSP/document synchronization, selective invalidation, snapshots/concurrency and measured binding optimization.
- Syntax changes are allowed only after explicit user approval; propose the exact before/after syntax and compatibility implications before implementing any change.

## First observed baseline (2026-12-04)

Segusum af713e54, Litgir 1092d818, clean tracked trees, Windows x64, Xeon W-2145. Initialize 9742 ms; invalidate 4765 ms; first definition 1826 ms; warm median 11.7 ms; changed text 805 ms (72.4 ms parse, 703 ms binding); concurrent definition 1051 ms (1043 ms before execution); references 1039 ms. All tested definitions found the C# declaration in worldBeforeRoomChange.cs:80. The original interactive failure was not reproduced. The nominal saved snapshot was treated as an overlay by the host; a UTF-8 BOM mismatch is a plausible explanation, not established from the log alone. The runner now strips a UTF-8 BOM, so the next run may differ in disk/overlay cache behavior. Keep the original report as a historical baseline, not a strictly identical workload for that distinction.

## Tranche 2: declaration-only navigation

Definition first consults a lightweight AST index for explicit unqualified calls and unique DSL function declarations. It shares the parse cache and C# candidate-discovery rules with the binder, without binding arguments or rebuilding all references. Qualified calls, bare expression identifiers, overloads, mixed-world snapshots and syntactically malformed snapshots fall back to the existing semantic workspace. Navigation-only recovery does not participate in rename or Find References. The host retains separate disk/dirty navigation snapshots and clears them on invalidation. The report now logs route=declaration-index or route=semantic-fallback. No syntax changes.

## Tranche 3: LSP and versioned document synchronization

The tranche 2 observed run (b68f7979) resolved all 15 definition calls through the declaration index, zero semantic fallbacks; dirty definition 104.8 ms versus 804.7 ms. The full generator suite had 324 passes and the same 18 pre-existing failures as the baseline (321 passes). No change to syntax.

The 0.1.5 extension uses vscode-languageclient 9.0.1. The C# host supports LSP 3.17 Content-Length framing and standard initialize/shutdown, full text document sync, definitions, completions, references and rename. The old newline protocol stays available only for legacy benchmark comparison and tests. The LSP host's document store includes all open file-backed SEG documents in the selected project, preserves them through disk reloads, rejects stale versions, and scopes snapshots by world. C# still uses the saved Roslyn compilation; client refactor guards require clean C# buffers. The single semantic worker and full MSBuild reload are deliberately retained for tranches 4 and 5. Diagnostics and tolerant syntax recovery remain later work.

Run the new LSP smoke launch action before installing the VSIX. See Segusum.VSCode/README.md. No syntax changes and no changes to the compiler's binding rules in this tranche.

## Tranche 4: selective disk invalidation

Tranche 3 was smoke-tested against Litgir and the user confirmed F12, references,
rename and completion in installed 0.1.5. The previous observed DSL notification
caused a 5142 ms definition including a complete MSBuild reload.

Tranche 4 (extension 0.1.6): coalesce DSL paths, read only those files, compare
actual text, update the source inventory and world directives, and keep the
current C# context. Preserve the LSP snapshot if its effective sources are
unchanged (e.g. saving an already analyzed buffer), and reuse the AST across
disk/overlay cache slots. C# and structural project changes still reload
MSBuild. Because generated C# can be stale after a real DSL disk change, a
subsequent C# query or cross-language/unknown-target refactoring may trigger
a deferred reload. This conservative boundary is deliberate; no generator
or grammar changes. The legacy RPC invalidation remains unchanged.

Use **DSL: selective invalidation Litgir (tranche 4)** to verify actual
MSBuild load count and collect timings. It runs the existing LSP smoke tests
plus a unique temporary disk fixture (created exclusively, cleaned up in finally).
Only startup and the explicit project notification should open MSBuild.

## Tranche 5: ordered snapshots and concurrent navigation

Tranche 4 observed on Litgir (8bec6f10): all 14 smoke checks passed;
two MSBuild opens (initialization and the deliberately triggered
structural reload), five DSL-only refreshes and two effective snapshot
reuses. Unchanged-file notification followed by F12: 7.30 ms rather
than 5142 ms in tranche 3. Already analyzed buffer save followed by
F12: 1.77 ms; saved-buffer close followed by F12: 0.66 ms.
The installed extension also passed the user's save/F12 check.

Tranche 5 (0.1.7): a coordinator owns live document state and the
navigation index; a separate serialized semantic lane consumes captured
snapshots with immutable input text, compilation and version metadata.
Semantic cache publication happens only after successful uncancelled
construction. Rename ranges/versions are obtained from that captured
snapshot, not from live buffers. LSP responses are framed under an
output semaphore. Completion requests are coalesced by cancellation;
document changes cancel old requests, and watched-file notifications
conservatively cancel active requests before the next staged disk read.
LSP deadlines begin on receipt (15 s, 60 s for rename). Binder traversal
and Roslyn rename/validation honor cancellation where supported.
Structural reloads and deferred generated-C# refactoring checks remain
coordinator barriers. Fallback semantic definitions still use the
semantic lane. This is intentionally not parallel binding or incremental
binding (tranche 6). No syntax changes; legacy RPC remains available.

Run **DSL: concurrent semantic snapshots Litgir (tranche 5)**. In addition
to the tranche 4 tests, a cold completion must be overtaken by a valid
F12, explicit cancellation must preserve host usability, and an edited
snapshot must cancel its obsolete completion. References and versioned
rename are verified afterwards. No artificial delay or simulated
binding is used. The output JSON includes concurrency measurements.

## Tranche 6: reuse compilation-owned C# lookup results

Tranche 5 passed 18 checks, including F12 1.63 ms while cold completion
took 1402 ms, explicit cancellation 11.24 ms, obsolete completion 13.98 ms.
Warm complete binding still cost approximately 700–800 ms. The user
pointed out that intentionally triggering F12 during completion is not
a useful workflow by itself; the practical value is discarding obsolete
editor work. The next optimization targets actual completion latency.

Rather than introducing incremental DSL binding, reuse pure C# resolution
results across snapshots of the same compilation: metadata name (including
null), accessible world members and accessibility scoped by world, and
raw receiver members. Each binder still independently binds all DSL
declarations, with independent mutable semantic state and diagnostics.
Shared caches are concurrent and tied to the compilation lifetime; text-key
maps have a soft 16384-entry admission limit. Restore the original public
Bind(IReadOnlyList<DslDeclaration>) overload removed in tranche 5.
The missing generated trees in that run could result from a binary
signature mismatch with Litgir's packaged generator; this is a hypothesis
to verify, not a confirmed diagnosis.

The new smoke action records completion latencies on three changed
snapshots, equivalence of completion names/references, binding profiles
and generated C# output presence. Unit tests compare diagnostics, bound
references and completion names with/without shared caches and across
different worlds. No DSL grammar changes.

## Tranche 7: experimental ANTLR grammar

Tranche 6 passed 19 smoke checks, including median 239 ms completion
after new snapshots; generated trees returned to two.
The user confirmed installed 0.1.8 works. Full incremental binding is
deferred because the measured shared-cache solution is sufficient.

The new standalone Segusum.Scripting.Antlr project builds an ANTLR 4 grammar
against the existing lexer token stream. This isolates parser migration from
lexical changes and preserves UTF-16 source spans. No production project
references the experimental frontend. Run **DSL: ANTLR grammar Litgir
(tranche 7)** for a read-only comparison of four syntax fixtures and the
consumer .seg corpus. Compare diagnostics, world ID, declaration counts and
declaration start offsets; these are not a substitute for AST equivalence.
The next tranche adds the visitor mapping to Syntax.cs; only later can
differential generated C#, translation, and diagnostic tests authorize
replacement. Existing syntax remains unchanged. See
Segusum.Scripting.Antlr/README.md for scope and known limitations.

### Tranche 7b: bounded prediction experiment

The initial ANTLR build succeeded; all four small fixtures passed. The first
large file, ActionHandlers.seg, did not finish after 5–6 minutes. Do not switch
the production parser on this evidence. Add SLL/bail with LL fallback on
syntax failure, per-attempt cooperative cancellation and isolated hard
worker deadlines. Record decision/rule-level prediction costs and progress.
The grammar and author syntax are unchanged. Compare the resulting report
before further grammar changes; if SLL still exhibits pathological costs,
prefer a structural redesign or retain the handwritten parser over repeated
local predicate patches. Adoption is conditional on measured performance,
correctness, recovery and maintainability.

### Tranche 7c: deterministic logical token framing

7b results: 6/11 total (4 fixtures, 2/7 real files). ActionHandlers:
rawLine 14.6 s, separators 2.6 s, nonAddStatement 1.8 s,
handlerDeclaration 1.6 s, timeout at 20.9 s. WorldFunctions stalled in
separators immediately after the world directive. This points to
structural ambiguity rather than primarily expression parsing.

Replace the experimental grammar with a normalized line-oriented
token stream, single-owner explicit line boundaries, disjoint block
termination, opaque raw payloads and explicit grammar structure for
implicit sibling add chains. Use the existing lexer, not the existing
parser, to produce the experimental input. The original source and
UTF-16 token positions remain available. Add statement-count comparisons
and two fixtures; retain bounded workers and decision profiling. No
production syntax or parser changes. The prototype intentionally does not
claim compatibility for every legacy same-line or contextual-keyword case.
Evaluate corpus correctness and elapsed times before deciding whether
further ANTLR migration is worthwhile. If not, retain the existing parser
and improve its recovery and editor diagnostics.

### Tranche 7d: named-argument boundary and warm timings

7c completed all sources without timeout, matching all declaration and
statement counts, but six of seven real files had syntax errors. Restore
the legacy named-argument check (colon must not be followed by NL/EOF).
Add a regression fixture with positional conditions, named arguments
and for/elif headers. Default to LL directly. Keep the bounded profiled
cold correctness check, then for each passing source run two warmups and
five measured parses of each frontend in the same isolated worker.
Alternate execution order, disable ANTLR adaptive-decision instrumentation
during warm runs, retain cancellation and parse-tree generation, verify
each repeated result. Report medians and thread allocations and only
aggregate valid complete corpus runs. Existing parser and source syntax
are unchanged. ANTLR still has no AST builder; final apples-to-apples
performance and semantic equivalence remain to be established.

### Tranche 7e: defer CommonToken allocation

7d SLL/LL completed 14/14 checks (4/7 real files SLL, 3/7 fallback).
Warm sums: legacy 138.9 ms, ANTLR 259.7 ms, lexer/adaptation 145.5 ms.
The user accepts a small measured performance cost if maintainability,
language extension and error recovery demonstrably improve. Optimize
framing before allocating discarded ANTLR tokens. Keep shared legacy
lexer and grammar, compare complete framed token sequences with eager
materialization and benchmark both strategies in the same warmed worker,
including allocation and separated lexer/adaptation costs. No production
changes. Direct AST construction without retaining a full parse tree is
the next separate experiment, still subject to full AST equivalence.

### Tranche 8a: listener feasibility experiment

The 7e corpus report passed 14/14, with 165.1 ms vs 127.7 ms legacy
(sum of warm per-file medians). Before implementing the complete AST,
compare a generic parse listener (BuildParseTree=false) with the normal
tree path. Preserve the paired eager/deferred materialization comparison
and exact token equality validation from d8956b3e. Rotate four paths
within each bounded worker; verify listener world, declaration and
statement offsets. Record timings and allocations separately.
No AST equivalence claim; use results to choose listener vs visitor
for the actual AST builder. No production changes.

Consumer-specific navigation probes now receive `--source`, `--symbol` and optional `--definition-file` from the local invocation. The default LSP smoke retains the synthetic navigation, references, rename and invalidation probes; it does not embed or require a private gameplay symbol.
