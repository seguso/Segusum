# Archived ANTLR experiment — retained, not used in production

The production parser is handwritten. This project remains standalone, outside the main solution and production build/package graph, for possible future investigation. Historical benchmark and migration commands below are not part of the current Litgir workflow.

# Experimental ANTLR frontend — tranche 7

This standalone project is deliberately not referenced by Core, Semantics,
the source generator, the tooling host or the VS Code extension. It uses
ANTLR 4.13.1 (official C# runtime) and Antlr4BuildTasks 12.8.0 to generate C#
from SegGrammar.g4 at build time. The build tool may download Java and the
ANTLR tool jar on its first run; the running parser itself needs only .NET.

The compatibility token adapter feeds the existing DslLexer tokens into ANTLR,
preserving the old handling of comments, hyphenated names and UTF-16 offsets.
The generated lexer is present as a vocabulary definition/prototype; it is
not the lexer of record. Keyword tokens are contextual, not newly reserved
identifiers. The grammar covers declarations, bodies, handler clauses,
sibling add chains with implicit boundaries, calls and named arguments,
expression precedence, lists/comprehensions, and raw narrative lines.
No change to the author language is intended.

The raw dialogue/insta suffix is retained as a parse-tree context rather
than interpreted yet. The future AST visitor must reconstruct raw strings
from the original source and parse the optional insta expression, preserving
legacy SourceSpan behavior. Chained comparison diagnostics, exact legacy
argument association, ambiguous contextual names, error recovery and full
AST equivalence are not certified by this first grammar-only check.

## Run

From Segusum, use launch action **DSL: ANTLR grammar Litgir (tranche 7)**.

Alternatively:

    dotnet run --project Segusum.Scripting.Antlr/Segusum.Scripting.Antlr.csproj --configuration Benchmark

Optional arguments after `--`: `--root <consumer project directory>` and
`--report <json file>`. The runner reads the actual .seg files and six
small characterization fixtures, runs both parsers, and records diagnostics,
world IDs, declaration counts and declaration start offsets, and timings.
It returns nonzero on any mismatch. The report is written in the OS temp
directory by default. It does not write or build any Litgir source file.
No extension installation is necessary.

A grammar smoke pass is only the entry criterion for the next tranche:
the AST builder and differential AST/generated-C#/translation tests must
still pass before replacing the current parser. A grammar mismatch must
be investigated rather than changing the language silently.

## Prediction diagnostics (7b)

The initial grammar smoke passed the four fixtures, but the largest Litgir
source did not finish in several minutes. This is not an acceptable production
parser. The grammar itself is unchanged in this experiment: isolate the effect
of SLL prediction with bail-on-error and a fresh LL fallback only on a syntax
bail. A timeout does not retry the same input. Default cooperative budget is
8 seconds per attempt; a hard 22-second worker-process deadline also covers
an ATN computation that cannot observe cancellation. Each source gets its
own process, so a failed source cannot prevent the remaining comparisons
or the JSON report.

The report records actual adaptive prediction decisions, rule names, calls,
time, maximum duration, progress locations and worker output, as well as
legacy declaration comparisons. Optional arguments after `--`:
`--file ActionHandlers.seg`, `--mode ll`, `--budget-ms 8000`.
These are cold, instrumented measurements (including adapter and parse tree
construction, not AST building); not directly equivalent to warm production
parser timings. Use the results to decide whether to restructure the grammar,
retain the handwritten parser, or propose a minimal language change for
approval. Do not migrate production based on a grammar-only pass.

On an installation with NuGet.org disabled, restore this experimental project
explicitly with `dotnet restore Segusum.Scripting.Antlr/Segusum.Scripting.Antlr.csproj --source https://api.nuget.org/v3/index.json`,
then use `dotnet run --project Segusum.Scripting.Antlr/Segusum.Scripting.Antlr.csproj --configuration Benchmark --no-restore`.
No global NuGet configuration is changed.

## Structural experiment (7c)

The 7b diagnostic run passed all four fixtures but only two of seven
real files. ActionHandlers timed out after 20.9 s (legacy 85.5 ms);
BeforeActionExecuted and StartGame took about 1.8 s each; the other
five real files did not complete. The most expensive
decisions were rawLine, separators and block/statement loops. Increasing
the timeout or switching prediction modes again is not the next step.

This revision replaces that grammar with a line-oriented internal token
contract. LogicalTokenFramer consumes the existing lexer output without
using the legacy AST: blank lines collapse, expression continuations and
multiline named-cutscene headers are folded, raw narrative is represented
by one opaque token retaining original source offsets. Each logical
statement owns one NL token; block boundaries are disjoint from ordinary
statement starts; implicit consecutive add siblings share one final END.
ANTLR still parses declarations, statements and expressions. The legacy
grammar and diagnostic baseline remain available at acd5abd1.

The new runner also compares statement counts (including nested if/for/add
and named-cutscene bodies), reports original versus normalized token counts,
and exercises explicit versus implicit cycle boundaries and raw punctuation.
No production component uses the new framer or grammar. This is a feasibility
experiment, not a fully compatible parser: same-line block bodies, uncommon
contextual keywords in expression/statement positions, and arbitrary
multiline expressions are not yet certified. Framing can be stricter than
the legacy parser; a corpus mismatch must not be hidden or fixed by silently
editing user sources. Exact AST, diagnostics, raw text and translation
equivalence remain unverified. If the experiment remains substantially
slower, retain the handwritten parser and improve recovery there.

Use the same --no-restore command and send the JSON, even on failure. The
hard worker timeout remains 22 seconds with the default budget.

## Correctness and steady-state comparison (7d)

7c eliminated all timeouts and matched declaration/statement counts on the
seven real Litgir files, but six files had syntax errors. The last argument
of a block condition (e.g. `if objectiveIsCurrent someObjective:`) was
incorrectly eligible for the named-argument predicate. Restore the legacy
lookahead check for NL/EOF after the colon and add a focused regression
fixture. The rest of the grammar and framing design are unchanged.

Default prediction is now LL directly. The profiled cold correctness check
still uses the isolated worker. On a pass, the same worker runs two untimed
warmups per parser and five measured full parses per parser, alternating
order. No previously parsed AST or parse tree is reused. The ANTLR warm
path uses the normal generated parser, not the instrumented simulator;
the timeout checks and parse-tree construction remain enabled. Legacy
optional logging is disabled in the worker; its normal internal counters
are unchanged. Timing excludes post-parse validation and the allocation
count covers the calling thread only. The JSON reports individual runs,
medians, lexer/adaptation cost, allocation medians and a corpus sum of
per-file medians only if every real file succeeds. Each source still has
its own worker, so these are warmed per-source runs, not a shared
whole-project process benchmark.

Run **DSL: ANTLR warm benchmark Litgir (tranche 7d)** after the existing
NuGet restore. Optional `-- --warm-runs 0` disables the repeated benchmark;
`-- --mode sll-ll` retains the earlier SLL/LL strategy for comparison.
The default hard deadline remains 22 seconds per worker including all
repetitions. ANTLR does not yet build Syntax.cs ASTs: even comparable
parse-tree latency is only a feasibility result, not a final migration
decision. Do not compare failed syntax runs as successful parsing.

## Tranche 7e: fused token adaptation

The SLL/LL benchmark passed all 14 cases; four real files used SLL directly,
three fell back to LL. Warm corpus sum of medians was 259.7 ms vs 138.9 ms
legacy; lex/adapt accounted for 145.5 ms. Default to SLL/LL again.
The framer now consumes the original DslToken list directly and allocates
CommonToken only for retained tokens and synthetic boundaries/payloads.
Discarded raw words no longer require a dictionary lookup or ANTLR object.
The original lexer and grammar are unchanged; this is not yet a replacement
lexer. Compare counts, diagnostics, timings and allocations with 7d.
The AST listener experiment is intentionally deferred until this independent
change has been measured. No production integration.


### Paired A/B measurement and token equivalence

The 7d SLL/LL run passed 14/14 checks; four real files succeeded in SLL,
three needed LL fallback. Warm corpus sum of medians was 138.9 ms legacy,
259.7 ms ANTLR, including 145.5 ms lexing/adaptation. Allocations were
30.8 MB and 64.4 MB respectively (calling-thread allocated bytes).
147105 original tokens became 58002 normalized tokens, including
synthetic line and raw-text tokens.

Keep the existing lexer and all framing decisions. Materialize CommonToken
objects only for tokens surviving framing; skip raw payload tokens by their
existing DslTokenKind without classifying their text. The eager reference
route still materializes every original token, using the same updated
framer and token classification. Compare every normalized token's type,
text, UTF-16 offsets, line, column and channel between these routes.
This validates the allocation strategy, not an independent old parser or
full AST equivalence. The production lexer, grammar and DSL syntax are
unchanged.

Run **DSL: ANTLR token optimization Litgir (tranche 7e)** after pull.
The action uses the same SLL/LL mode as the latest baseline. Warm tests
rotate legacy, deferred ANTLR and eager ANTLR, with identical correctness
checks and no reuse of parse trees. Report separate lexer time and
adaptation time (per-sample difference), total parse and allocations,
including both eager and deferred results in the same worker. The existing
hard deadline remains. The eager comparison shares the framer implementation
and is not an exact reproduction of all 7d implementation details.
No AST is built yet. A direct AST builder using listener/actions without
retaining the full parse tree is a separate follow-up experiment; do not
count recognition-only timing as AST production performance.

## Tranche 8a: streaming listener feasibility probe

The 7e report passed 14/14 cases. Warm corpus sum of medians: legacy
127.7 ms, ANTLR 165.1 ms, lex/adapt 66.1 ms. Keep the paired eager/deferred
token comparison and exact framed-token equivalence check.

This experiment adds a generic parse listener with BuildParseTree=false.
It reduces the world ID and declaration/statement start offsets during
parsing, without walking a full parse tree afterward. Every streamed
result must match the validated tree path's statement offset sequence,
the legacy declaration offsets and world ID, and have no diagnostics.
Each prediction attempt owns its listener; failed SLL state is discarded
before LL fallback. The worker rotates legacy, eager tree, deferred tree
and streaming paths with the same warmup/sample counts and deadline.
The report adds separate stream timings and allocations.

This is NOT the actual Syntax.cs AST builder. Rule contexts and terminal
callback nodes may still allocate. The probe tests whether there is a
useful performance benefit to streaming before committing to a more
complex AST builder. If the benefit is small, prefer a visitor. Neither
path is yet a semantically equivalent production parser.

Run **DSL: ANTLR listener benchmark Litgir (tranche 8a)** or the existing
Benchmark --no-restore command. No change to grammar, production parser
or extension.

## Tranche 8c: syntax profiling

Run from the Segusum repository root:

```powershell
dotnet run --project Segusum.Scripting.Antlr/Segusum.Scripting.Antlr.csproj --configuration Benchmark --no-restore -- --syntax-profile
```

This opt-in experiment retains strict AST/span checks and subprocess isolation. Each valid source gets five uninstrumented full-AST runs per prediction mode, alternating order after two warmups, then one detailed warm diagnostic run per mode. The report ranks adaptive decisions across real files and includes bounded slow/conflict examples with original source offsets and excerpts, whole-file SLL bail sites, and LL full-context/ambiguity/context-sensitivity counts. Instrumented timings are diagnostic, not comparable to the uninstrumented end-to-end times. The six query fixtures isolate simple, call and compound predicates, with and without grouping. They do not change grammar or game files. A profile failure is separate from the existing equivalence result but produces a nonzero process exit code. The optional profile extends the per-worker hard deadline; normal runs retain the existing deadline.

## Tranche 8d: grouped WHERE corpus A/B

```powershell
dotnet run --project Segusum.Scripting.Antlr/Segusum.Scripting.Antlr.csproj --configuration Benchmark --no-restore -- --grouped-where
```

This first controlled experiment retains the existing grammar. It identifies list comprehensions from the legacy AST and inserts only missing outer predicate parentheses in memory. It checks migration equivalence (ignoring relocated spans and allowing only the added predicate wrapper), idempotence, and strict legacy/ANTLR AST and spans separately for each variant. Seven interleaved warm full-AST runs per variant, with detailed profiling separately. No changes to author files or exists expressions. The required-parentheses grammar is a separate follow-up after the A/B measurement.

## Tranche 8e: required grouped WHERE

```powershell
dotnet run --project Segusum.Scripting.Antlr/Segusum.Scripting.Antlr.csproj --configuration Benchmark --no-restore -- --syntax-profile
```

The experimental grammar now requires `[from items x where (predicate) select expression]`. `exists` and the space-separated call syntax remain unchanged. The `selectBoundary` argument and its predicates have been removed from the grammar. The AST visitor retains the existing ParenthesizedExpression node and opening-token span. The runner migrates the existing files in memory, checks original vs migrated AST (only added WHERE wrappers and relocated spans allowed), checks idempotence, and alternates the legacy and ANTLR parser on identical grouped sources with strict AST/span checks. Negative fixtures are fed directly to ANTLR without migration to verify rejection. No game files or production parser are changed. The 8d original-vs-grouped A/B is available at commit `97e5693c`; the old `--grouped-where` flag is now an alias for the new profiling run.

## Tranche 8f.1: explicit calls syntax characterization

```powershell
dotnet run --project Segusum.Scripting.Antlr/Segusum.Scripting.Antlr.csproj --configuration Benchmark --no-restore -- --explicit-calls
```

A separate experimental grammar (`ExplicitCalls.g4`) recognizes `(f x y (g z))`, zero-argument `(f)` / `(actor.method)`, parenthesized call statements, and named arguments `name=value`. Bare names and member accesses remain values. The test checks invocation structure and rejects the previous call syntax. The WHERE delimiter is separate from call delimiters: `where (x.isHere)` for a value, `where ((x.isHere))` for a zero-argument call. Compound argument expressions are explicitly grouped. This probe is syntax-only: no migration, AST/binder or performance claims yet. The earlier frontend remains the differential reference; its list literal branch now rejects initial FROM so malformed comprehensions cannot be accepted as ordinary lists. Run `--syntax-profile` separately for the existing corpus and rejection checks.

## Tranche 8f.2: root statement calls

Standalone calls can omit the outer parentheses: `changeRoom r`, `changeRoom (f r)`, `actor.refresh ()`. Zero-argument root calls use `f ()`; nested zero-argument calls use `(f)`. Parenthesized standalone calls remain accepted as an optional equivalent form. All expression calls remain delimited; bare `f` or `actor.property` denote values. The probe now checks root invocation structure as well as nested calls. Both LL frontends use framed-token-compatible error recovery: missing tokens are constructed with the active token source and optional character stream, avoiding a null dereference in ANTLR's default recovery. Unexpected exceptions fail a fixture without preventing the remaining probe fixtures or report from running. Run `--explicit-calls` as before.

## Tranche 8f.3: root expressions versus operation arguments

The assignment RHS is a root expression: `var r = getRoom x`, `r = getRoom ()`, `var r = getRoom (f x)`, `var n = (f x) + 10`. Standalone calls remain root statements. Keywords consume one atom or a parenthesized expression: `ret (getRoom x)`, `if (not (f x)):` and `when ((f x) and (g y))`; their ungrouped compound counterparts are rejected. The same argument rule applies to normal and named call arguments. Conventional arithmetic/logical precedence remains inside an explicit expression context. WHERE retains mandatory delimiters, and the delimiters themselves can enclose a root call, so `where (actor.hasObject x)` needs no redundant parentheses. The parser probe verifies the exact call tree, including RHS calls, and leaves the existing production parser and Litgir files unchanged. Run `--explicit-calls`.

## Tranche 8f.4: one-time on-disk syntax migration

```powershell
dotnet run --project Segusum.Scripting.Antlr/Segusum.Scripting.Antlr.csproj --configuration Benchmark -- --migrate-explicit-calls
```

This explicit command binds the original legacy ASTs against the Litgir project (override with `--root` / `--project`). It changes only AST expression ranges, preserves comments and raw narrative, and disambiguates implicit zero-argument calls using the existing binder. The entire corpus must pass the new grammar and invocation signature check before any `.seg` is replaced. A byte-for-byte backup is created outside the repo and its path is recorded in the JSON report; files retain UTF-8 BOM and original line endings. This is a one-time migration, not part of any normal benchmark. Do not run twice. The production compiler has NOT been switched to the new syntax yet, so the migrated sources are for visual review and may not build in the existing game. Full semantic equivalence is a later gate. The Tooling project reference requires a restore on first run.

The report also gives a temporary preview directory containing proposed texts, including those that fail syntax validation. No author file is written if preflight fails. The migration expands the query collection and cutscene argument grammar to accept the same explicitly delimited values as other operation arguments.

## Tranche 8g: AST equivalence of the approved syntax

Run `--explicit-ast` on the migrated Litgir checkout. It loads the original .seg files from Git commit `1092d818d7dbaa82dd0ae6e4c54fcdbaf6a07976` (override `--baseline-ref` or `--baseline-root`), creates the original AST with the existing parser, and independently builds the new AST from `ExplicitCalls.g4`. This command is read-only. Comparison ignores relocated source spans and grouping wrappers, but not operator tree shape, declaration/statement ordering, receiver or argument order, named labels or literals. The original binder identifies implicit zero-argument calls. Separate binding diagnostics and alternating warm full-AST timings are reported. This is not a same-input timing comparison: the baseline uses the old syntax and the new parser uses the approved migrated files. Production integration is a separate step.

## Tranche 8g.1: equivalence repairs

The new grammar accepts explicit invocation receivers in member assignments, e.g. `(curCutScene).canBeSkipped = true`. The one-time migrator now visits the assignment receiver as well as the value. In the binder, a non-params overload wins a tie with an expanded params overload, preserving genuine ambiguities between normal overloads. Re-run `--explicit-ast` on the corrected Litgir checkout. No production parser cutover yet.
