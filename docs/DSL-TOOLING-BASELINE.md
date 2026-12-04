# DSL tooling modernization — tranche 1 baseline

Baseline source: Segusum `574d102af35a32186314ed02165d250190326d3d`.
Litgir source inspected: `1092d818d7dbaa82dd0ae6e4c54fcdbaf6a07976`.
The actual standalone call `attraversanoForestaEdIncontranoTilly` is present in Gameplay/ActionHandlers.seg. The exact reason for its navigation failure is not established yet. The regression fixtures independently characterize the missing-required-argument defect for both DSL and C# calls.

## Run locally

Open the Segusum repository in VS Code and run **DSL: baseline Litgir (tranche 1)**. It builds the existing tooling host and runs a read-only benchmark against a sibling Litgir checkout. No environment variables required. If the project is elsewhere:

```sh
dotnet build Segusum.Tooling.Host/Segusum.Tooling.Host.csproj
node Segusum.VSCode/test/semanticBaseline.mjs --project "/path/to/WebApiLitGir.csproj"
dotnet test Segusum.Scripting.Generator.Tests/Segusum.Scripting.Generator.Tests.csproj --filter FullyQualifiedName~Baseline_DefinitionWithMissingRequiredArgument
```

The report goes to the OS temp directory by default (or pass --report). It records commits, tracked working-tree changes, host stderr with existing parser/binder/MSBuild timings, and end-to-end cold/warm, dirty-overlay, completion, references, invalidation and concurrent-request queue timings. Missing definitions are observations, not benchmark crashes. Host/protocol failures produce a nonzero exit code. The regression test intentionally records the current invalid-call behavior; invert that assertion in tranche 2, without weakening the compiler diagnostics.

## Acceptance and scope

- No production parser, binder, host or extension changes in tranche 1.
- Keep the same consumer checkout and machine for comparisons; distinguish cold from warm and include queue time.
- Capture actual baseline before changing the implementation; no performance targets are asserted by automated tests.
- Next: declaration lookup independent of argument validation, followed by LSP/document synchronization, selective invalidation, snapshots/concurrency and measured binding optimization.
- Syntax changes are allowed only after explicit user approval; propose the exact before/after syntax and compatibility implications before implementing any change.
