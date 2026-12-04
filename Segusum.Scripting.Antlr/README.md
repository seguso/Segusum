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
`--report <json file>`. The runner reads the actual .seg files and four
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
