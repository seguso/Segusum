# Segusum

Segusum è un engine .NET per giochi di avventura con interazioni e logica di mondo. Il frontend può essere testuale, grafico o un'altra interfaccia. Questo repository
contiene soltanto il motore generico e la sua integrazione web: non contiene un
gioco, contenuti narrativi o asset di un progetto specifico.

Stato: 0.1.0, early development. Richiede .NET 10 ed è distribuito con licenza
MIT.

## Package

- `Segusum`: tipi e logica base dell'engine;
- `Segusum.Persistence`: persistenza standard, inclusa la modalità file;
- `Segusum.AspNetCore`: controller e infrastruttura ASP.NET Core standard.

## Quick start

Un gioco definisce il proprio `WorldBase` e la propria logica narrativa. Il suo
host può restare minimale:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSegusum((language, tutorialMode) =>
    new MyGame.World(language));
builder.Services.AddSegusumStorage(options =>
    options.UseFile("data/my-game.json"));

var app = builder.Build();
app.UseSegusumInfrastructure();
app.MapControllers();
app.Run();
```

Non servono controller custom né la registrazione manuale degli application
part: gli endpoint standard sono forniti dall'integrazione `Segusum.AspNetCore`.
L'host decide autonomamente come ottenere il percorso, il nome del database o
la connection string e li passa esplicitamente a `UseFile`, `UseInMemory` o
`UseSqlServer`. Segusum non legge direttamente file di configurazione,
environment variables o `IConfiguration`. SQL Server è supportato, ma
provisioning e migrazioni automatiche saranno rifiniti e verificati in una
fase successiva su Windows.

### SEG regression checks after the explicit-call syntax migration

The production parser is handwritten; `Segusum.Scripting.Antlr` is an isolated retained experiment, not a production dependency. The C# to SEG conversion tool emits explicit zero-argument and nested calls, `name=value`, and grouped operation arguments. The VS Code launch actions `DSL: Parser and generator regression report` and `DSL: C# to SEG transpiler regression report` run separate categories and write `TestResults/DSL/parser.trx` and `TestResults/DSL/transpiler.trx` respectively. The TRX files contain failing test names and diagnostic messages; no console transcript is needed. The prior AST/binding and LSP verification commands remain available.

### World state and initial setup

`state name: Type` declares an ordinary private instance field with the CLR default; `state name: Type = value` retains an explicit initializer. For existing saves, preserve the original C# field's spelling and type. `start-state:` / `end` implements the parameterless `WorldBase.setStartState()` override; it is distinct from `start-game:` (the opening cutscene). Declare each at most once per world, and do not retain the corresponding C# override. `migrate-world-state` in `Segusum.Migration.Cli` produces a SEG preview and residual C# preview, without overwriting the input. It deliberately selects only simple private instance fields of bool/int/DateTime with safe initializers, plus the supported setup method. The context root is needed to prove qualified constant initializers. Compile and verify both previews together before applying them. The old ANTLR benchmarks remain historical and do not understand new syntax.
