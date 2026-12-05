# Segusum DSL — handout operativo

Ultimo aggiornamento: 2026-09-09.

Questo documento riassume lo stato del lavoro sulla DSL `.seg`, sul transpiler C# -> SEG, sul tooling VS Code/LSP e sulla migrazione reale di Litgir. È pensato come punto di ripartenza per un agente o sviluppatore che debba continuare il lavoro senza ricostruire la storia dai commit o dalle chat.

## Repository e branch

- Segusum: `seguso/Segusum`, branch `main`.
- Litgir: `seguso/Litgir`, branch `masternew`.
- Litgir è il consumer reale e il corpus di migrazione.
- Segusum contiene motore, DSL, parser/binder/generator, transpiler C# -> SEG, tooling semantico e VS Code extension.

Commit chiave recenti:

- Segusum `1db13545aa43768bbc8ce093d588b52cd1e46d8d`: materializzazione `IEnumerable<T>` -> `T[]` al boundary di ritorno array.
- Litgir `948b98332788a50ba7bf3aae018cc26db49a27ae`: switch definitivo di `after_action_executed` da C# a SEG.
- Segusum `9a4617d14bbaaf150d9835db0d02f4d2e875adb5`: navigation/definition/references/rename semantico DSL e collision checks.
- Segusum `79a813e8dc2d2d80bb83d08385831111d84c2ea2`: serializzazione RPC del tooling host e timeout per-request dopo effettivo start.

## Principio architetturale

La direzione è che il gameplay viva in SEG; il C# deve restare per engine/runtime/plumbing. Il transpiler deve essere migliorato quando incontra costrutti non supportati: non si devono tradurre manualmente i body C# per aggirare i limiti del transpiler.

Quando un helper o una local function C# contiene gameplay ed è raggiungibile dal codice migrato, deve migrare anch'esso a `def` SEG. Non deve essere parcheggiato in un helper C# residuale solo per rendere più semplice la migrazione.

Preferire il termine "switch definitivo C# -> SEG" per indicare il passaggio del runtime gameplay.

## Regole inderogabili di migrazione

### Frozen input

Gli input storici in `docs/migration-inputs` del repo Litgir sono autorevoli e non vanno modificati da ownership/apply o da script di integrazione.

Il frozen serve a:

- rigenerare deterministicamente il SEG;
- confrontare il comportamento C# originale con quello migrato;
- preservare commenti e storia progettuale;
- evitare che il corpus di migrazione venga alterato dallo switch runtime.

Gli script di removal/apply non devono mai includere `docs/migration-inputs`.

### Commenti

La conservazione dei commenti è obbligatoria: `comment-loss = 0`.

Devono essere preservati, nella posizione semanticamente corrispondente:

- TODO;
- design rationale;
- commenti colloquiali;
- codice disabilitato/commentato;
- commenti di scena/dialogo;
- block comments;
- commenti XML-like;
- storia delle decisioni.

Le stringhe `[[translation]]` non devono essere alterate.

Il merger SEG assegna il leading trivia/comment block alla declaration successiva durante l'estrazione delle sole declaration nuove.

### Declaration audit prima dell'integrazione

Ogni declaration generata deve essere confrontata con tutti i runtime `Gameplay/*.seg` rilevanti e classificata come:

- `AlreadyPresent`: stessa identity/signature e body canonico equivalente -> no-op;
- `New`: non presente -> candidata all'integrazione;
- `Conflict`: stessa identity/signature ma body diverso -> hard stop.

Non si devono duplicare declaration già presenti in un altro file SEG.

Il merger non usa fallback generici del tipo CLR per l'identità delle declaration: per i kind supportati l'identità deve essere esplicita; i kind non supportati devono produrre diagnostica hard, non falsa equivalenza.

### Temporary worktree

Uno switch distruttivo C# -> SEG deve essere provato prima in un worktree temporaneo:

1. pure generation dal frozen;
2. determinismo byte-for-byte;
3. declaration audit;
4. integrazione delle sole `New`;
5. ownership dry-run;
6. ownership apply solo nel worktree;
7. duplicate check;
8. parse/bind/generator/verifier;
9. build bounded;
10. smoke test mirati.

Solo se tutto è verde si applica lo switch al primary.

## Stato delle migrazioni del consumer

Le informazioni di dettaglio sul gameplay, gli identificativi delle funzioni e delle scene, gli input frozen e gli artefatti della migrazione risiedono soltanto nel repository privato del gioco. Il motore conserva le procedure generiche e fixture sintetiche.

## Sintassi e convenzioni SEG rilevanti

Esempi di sintassi consolidata:

```seg
world game

def helper arg: int ret bool:
    ret (arg > 0)
end

for obj in objects:
    obj.putInRoom room
end

var result: List<string> = []

var cyc = new-cycle
add cyc someGlobalCycleElementId
    when condition

    nar: Testo narrativo.
end
next cyc
```

Punti importanti:

- application syntax stile ML/F#: `foo a b`, non `foo(a, b)`;
- nested invocation parenthesizzata solo quando serve;
- collection literal: `[...]`;
- empty list senza contesto deve produrre diagnostic invece di diventare implicitamente `List<object>`;
- list comprehension disponibile: `[from collection item where (predicate) select expression]`;
- conditional expression: `if condition then a else b`;
- `this` supportato;
- `nar:` è syntax narrativa;
- `narRoom` / `narImg` restano normali invocation quando serve preservare semantica runtime completa;
- `HandlerInput` è un normale parametro runtime, non una primitive DSL;
- gli ID degli elementi cycle sono globalmente significativi e devono restare univoci;
- `add <cycle> <id>` usa l'ID come identità persistente/runtime.

## Materializzazione array al boundary

Durante la migrazione AfterActionExecuted due helper avevano firma `Room[]` ma il SEG generava semanticamente una pipeline enumerable, per esempio:

```seg
def exampleDistinctRooms rooms: List<Room> ret Room[]:
    ret (rooms.Distinct)
end
```

Il SEG rimane volutamente astratto. Il generator C# materializza `.ToArray()` solo quando:

- il tipo atteso è `T[]`;
- il tipo effettivo è enumerable compatibile;
- il tipo effettivo non è già array.

Il fix è nel commit Segusum `1db13545...` e non altera byte-for-byte l'artifact SEG.

Non aggiungere `.ToArray()` manualmente al SEG generato per risolvere casi analoghi: la materializzazione appartiene al boundary di code generation.

## Scalabilità parser: root cause e fix

Durante la validazione di AfterActionExecuted è comparso un runaway di `csc.exe` che arrivava a molti GB. La causa non era il nuovo SEG ma un package Segusum vecchio usato dal consumer.

La vera root cause storica del parser era `SourceSpan.From(...)`: ricalcolava linea/colonna riscorrendo il testo dall'inizio per molti span narrativi, producendo costo cumulativo superlineare.

Il fix, già presente dal commit `07b91a4`, usa:

- line-start offsets precomputati;
- `SpanAt(...)` con `Array.BinarySearch`;
- lexer dei block comment lineare.

Benchmark sano di riferimento su `ActionHandlers.seg`:

- ~621,518 byte;
- ~69,922 token;
- 583 declaration;
- parser diagnostics 0;
- parse ~106 ms nella misurazione di riferimento;
- peak processo ~50 MB;
- managed allocation ~5.2 MB.

Il generator locale aggiornato ha mostrato circa:

- ActionHandlers: ~2.5 s / ~201 MB;
- tutti i SEG runtime: ~4.0 s / ~218 MB.

Se si rivedono parse di molti secondi/minuti o crescita multi-GB, prima di cambiare parser verificare la versione/package realmente caricata.

## Packaging Segusum -> Litgir

Questo punto è fondamentale.

Litgir **non** consuma il checkout Segusum tramite `ProjectReference`. Consuma package NuGet reali tramite `PackageReference`.

Conseguenze:

- compilare Segusum non aggiorna automaticamente Litgir;
- modificare sorgenti Segusum non significa che un successivo `dotnet build` Litgir userà quelle modifiche;
- `WebApiLitGir` usa `Segusum.AspNetCore` con `Version="$(SegusumVersion)"`;
- nel workflow DEV `SegusumVersion` viene normalmente da `Segusum.dev.version`;
- il fallback è definito in `Directory.Build.props`.

Prima di attribuire un comportamento del consumer al "Segusum corrente" verificare sempre:

1. `SegusumVersion` effettiva;
2. `project.assets.json`;
3. path package risolto;
4. DLL passate a `csc`;
5. provenance del package/commit.

Durante il runaway di AfterActionExecuted il worktree temporaneo stava inizialmente usando `0.1.37-dev.segminimal4`, package precedente al fix parser. Dopo averlo portato a un package discendente dal fix (`0.1.37-dev.afteraction-ea8`) il runaway è scomparso: build ~25 s e csc ~400 MB.

Per lo switch definitivo è stato poi usato il package DEV:

`0.1.37-dev.1db1354`

Script DEV rilevanti nel repo Litgir:

- `scripts/build-segusum-feed.sh`;
- `scripts/use-latest-segusum-dev.ps1`.

Lo script di build feed attuale richiede checkout Segusum pulito. Non dichiarare che un package identificato solo dal SHA di `HEAD` rappresenti anche modifiche non committate.

## Guardrail build e diagnostica

Per build diagnostiche o migrazioni:

- non eseguire due build contemporaneamente;
- `UseSharedCompilation=false`;
- `-m:1`;
- `/nodeReuse:false`;
- timeout hard;
- memory guard;
- kill dell'intero process tree in caso di runaway;
- buildare CLI/tool una volta e invocare il DLL prodotto, non ripetere `dotnet run` in loop.

Una build Litgir sana recente ha mostrato csc nell'ordine di poche centinaia di MB, non molti GB.

## VS Code / semantic tooling

### Root cause del rename che non trovava i simboli

`Ctrl+R Ctrl+R`, Go to Definition e Find References fallivano con:

`SEGTOOL002: No symbol found at the requested location.`

Il log mostrava:

`matchedReference=<none>`

anche su declaration DSL reali.

Root cause: le declaration DSL non registravano una semantic reference precisa sullo span del token-nome; inoltre il rename aveva fallback testuali.

Il fix in `9a4617d14...` introduce:

- span precisi per funzioni;
- stati;
- cicli;
- parametri;
- local variables;
- cycle element IDs;
- named-cutscene IDs;
- identity semantica condivisa declaration/reference;
- deduplicazione riferimenti;
- rename semantico, non text-search;
- collision check per domain/scope;
- diagnostic `SEGTOOL006` per collisioni.

Un rename DSL deve cambiare soltanto declaration e riferimenti semanticamente associati, senza toccare commenti, narrativa o string literals.

### Collision semantics

Un rename verso un'identità già occupata deve essere rifiutato **prima** di produrre il WorkspaceEdit.

Esempi:

- function -> nome di altra function nello stesso domain: reject;
- local/parameter -> nome già occupato nello stesso scope: reject;
- cycle element ID -> ID globale già esistente: reject;
- stesso testo in scope locali indipendenti: consentito.

Diagnostic attesa:

`SEGTOOL006: Cannot rename 'old' to 'new': a ... symbol with that identity already exists.`

### Host runtime stale

La VS Code extension avvia il tooling host direttamente dal checkout locale Segusum, per esempio:

`Segusum.Tooling.Host/bin/Debug/net8.0/Segusum.Tooling.Host.dll`

Quindi reinstallare il VSIX **non** garantisce che il semantic host sia aggiornato.

Dopo modifiche a Core/Semantics/Tooling/Host:

1. terminare il vecchio host;
2. buildare esplicitamente `Segusum.Tooling.Host/Segusum.Tooling.Host.csproj`;
3. verificare che le DLL in `bin/Debug/net8.0` siano aggiornate;
4. `Developer: Reload Window` in VS Code.

Questa distinzione ha spiegato un caso in cui il sorgente conteneva il fix rename ma il runtime continuava a loggare `matchedReference=<none>`.

## RPC concurrency / timeout del semantic host

Dopo il fix rename è emerso un secondo bug: due richieste `definition` concorrenti e un `rename` potevano essere eseguiti contemporaneamente sullo stato semantic condiviso. Inoltre il timeout client partiva già all'invio, quindi includeva il tempo passato in coda.

Effetto osservato:

- una `definition` lenta superava 15 s;
- il client marcava l'host unhealthy;
- le altre pending RPC venivano respinte;
- il rename mostrava erroneamente `RPC 'definition' timed out` invece della propria collision diagnostic.

Il fix in `79a813e8...`:

- serializza le RPC semantic con `rpcGate`;
- il comando `cancel` resta fuori dalla coda e può cancellare una richiesta in esecuzione;
- l'host invia un evento `started` quando la richiesta entra davvero in esecuzione;
- il timeout client parte solo dopo `started`;
- il timeout/cancel riguarda la singola richiesta;
- il client non marca più automaticamente morto l'intero host per il timeout di una RPC;
- logging overlay include path, size, SHA256, parse start/completion, declaration count e diagnostics.

Il test manuale successivo ha mostrato che il rename normale funziona; il test collisione, ripetuto dopo il fix, non ha più manifestato il precedente timeout e risulta operativo nella prova manuale corrente.

Se ricompare un problema simile, il log sano deve mostrare la distinzione:

- `RPC start` = richiesta ricevuta/accodata;
- `RPC execute` = richiesta entrata effettivamente in esecuzione;
- il timeout interactive deve decorrere da `RPC execute`, non da `RPC start`.

## Semantic workspace: aspettative

Definition, References e Rename devono usare la stessa symbol identity.

Categorie già coperte dal lavoro recente:

- DSL functions;
- parameters/local variables;
- states;
- cycles;
- cycle element IDs;
- named-cutscene IDs;
- riferimenti cross-file;
- simboli C# referenziati dalla DSL tramite Roslyn.

Non introdurre regex/text-search come fallback del rename.

Il collision check deve riusare le stesse regole semantic/domain/scope del binder, non inventare una seconda semantica.

## Performance semantic tooling

Su Litgir il semantic workspace completo contiene circa:

- 4 file SEG runtime principali;
- ~781 declaration;
- ~1.1 MB di sorgenti SEG;
- ~15k-17k semantic references, a seconda dello snapshot.

Build semantic tipica osservata dopo i fix: ~0.7-1.7 s, con parse dei singoli file nell'ordine di decine/centinaia di ms.

Gli hotspot principali storici sono binder/Roslyn symbol resolution, non il parser sano.

Evitare di reintrodurre scansioni globali ripetute come `Compilation.GetSymbolsWithName` negli hot path. Il type index e le cache dei C# members sono stati introdotti proprio per evitare questo tipo di regressione.

## Problemi e failure note

### Test tedeschi

Due failure Litgir note e non correlate alla migrazione SEG:

- `GermanCatalogues_KeepEverySourceEntryInSourceOrder`;
- `GermanClient_UsesItalianFallbackInsteadOfEnglishInheritance`.

Non usarle come segnale di regressione SEG senza evidenza aggiuntiva.

### Testhost

In alcune esecuzioni complete sono comparsi abort/orphan di `testhost`. Le suite mirate sono preferibili durante iterazioni del tooling; al termine verificare sempre che non restino processi `csc`, `MSBuild`, `VBCSCompiler` o `testhost` residui.

### Antivirus / PowerShell diagnostico

Windows Defender ha una volta classificato come `Trojan:Win32/ClickFix...` un comando PowerShell diagnostico inline che caricava `Segusum.Scripting.Core.dll` via reflection e invocava `DslParser`. Il contenuto corrispondeva al probe diagnostico usato durante il debugging.

Per evitare falsi positivi e script opachi:

- non usare PowerShell inline complesso con `Assembly.LoadFrom`/reflection per benchmark del parser;
- preferire piccoli tool C# temporanei o test xUnit con reference normali;
- non disabilitare Defender e non aggiungere esclusioni globali.

## Checklist per una futura migrazione C# -> SEG

1. Identificare il file/method corpus C# e congelarlo in `docs/migration-inputs`.
2. Verificare che il frozen non venga modificato dai tool.
3. Eseguire `migrate-csharp` sul frozen.
4. `Manual = 0` come obiettivo; se qualcosa non traduce, migliorare il transpiler genericamente.
5. Doppia generazione byte-identica.
6. Parse generated SEG: diagnostics 0.
7. Declaration audit contro tutti i `Gameplay/*.seg`.
8. `Conflict = 0`.
9. Estrarre/integrare solo `New`, preservando leading comments.
10. Ownership dry-run con lista esatta dei metodi da rimuovere.
11. Apply solo in worktree temporaneo.
12. Duplicate declaration check = 0.
13. Parse/bind/generator/verifier verdi.
14. Verificare **prima** che il consumer stia usando il package DEV Segusum giusto.
15. Build bounded Litgir.
16. Smoke test mirati.
17. Solo allora switch sul primary.
18. Build/test primary.
19. Commit/push Segusum prima del package DEV quando il consumer deve usare nuovi fix.
20. Commit/push Litgir.

## Checklist per bug VS Code semantic tooling

1. Verificare che il Tooling Host sia realmente stato ricompilato.
2. `Developer: Reload Window`.
3. Controllare nel log il path esatto della DLL host avviata.
4. Controllare `matchedReference=<symbol>`; se è `<none>`, il problema è prima del rename.
5. Per collisioni, aspettarsi `SEGTOOL006`, non edit parziali.
6. Distinguere `RPC start` da `RPC execute`.
7. Una richiesta in coda non deve consumare il proprio timeout interactive.
8. Un timeout/cancel di una RPC non deve avvelenare tutte le altre.
9. Dopo un rename/collision test, fare subito Go to Definition per verificare che l'host resti sano.
10. Non usare fallback text-search.

## Prossimo lavoro consigliato

Il candidato naturale per la prossima migrazione è `beforeWalkPathResetVariables` nel vecchio `worldBeforeRoomChange.cs`, perché era rimasto come lifecycle override non mappato.

Prima di iniziare, verificare lo stato corrente del corpus: parti del vecchio C# potrebbero essere state già migrate in altri SEG. Applicare sempre declaration audit `AlreadyPresent/New/Conflict` invece di assumere che il file target debba contenere tutto l'output.

In alternativa, se la priorità è il tooling, consolidare ulteriormente:

- test live/automatici per la sequenza rename valido -> rename in collisione -> definition;
- coalescing di richieste `definition` identiche se diventa necessario per latenza;
- eventuale riduzione del costo di ricostruzione semantic workspace, senza riaprire la concorrenza non protetta sullo stesso stato.

## Regola di fondo

Quando un comportamento osservato sembra contraddire un test locale, prima di cambiare codice verificare sempre **quale assembly/package/processo stia realmente girando**.

Questa singola regola ha spiegato due dei problemi più costosi incontrati durante questo lavoro:

- Litgir che usava un package Segusum vecchio e faceva esplodere `csc`;
- VS Code che usava un Tooling Host stale nonostante il sorgente rename fosse già corretto.

## Static room declarations

```seg
world game

room sampleRoom:
    roomId = "stable-id"
    nameForMap = "Sample name"
    whatToSayWhenEnteringRoom = "Sample arrival"
end
```

The room is emitted as a private instance C# Room field with its original
initializer and stable roomId. Required properties: roomId, nameForMap,
whatToSayWhenEnteringRoom. Optional: toTheRoom. All are constant strings;
duplicate names, IDs, properties, missing required properties, unsupported
members and C# name collisions are errors. No dynamic room behavior is added
in this tranche. The three text properties are implicitly translatable. SEG source must not contain a .translatable() marker; generated C# can retain it automatically for the text properties only. Both translators extract them directly from SEG. roomId is never extracted; legacy roomId-based translations remain untouched.

Migration CLI preview:
`migrate-rooms <file.cs> --world WORLD --output NEW.seg [--class NAME]`.
The input is never overwritten. The Roslyn migration checks ordered room
names, properties, decoded values against the parsed
preview. Comments are emitted in source order. Validate that all previous translation keys remain and that all text properties are extracted, generated fields, registration and save/load in the private
consumer before deleting the original C# file. Public fixtures are synthetic
only. Legacy and ANTLR verification parsers are not extended in this tranche.

The next tranche may attach aspects to rooms. Its fallback must execute
only when the original final else would execute; do not reset every
character, and preserve the original guard-dependent fallback behavior.

## Room and dialog preparation (13B)

A room can contain at most one optional `prepare-room:` block, or
`prepare-room when (condition):` with a boolean guard. Optional singleton
world declarations `default-prepare-room:` and `prepare-dialog:`
use the normal statement syntax and end with end. A room match is tested
before its guard; no matching applicable room executes the explicit default
if present. No implicit character reset. Each body has its own local scope.
The generator implements the existing two WorldBase overrides, with no
runtime scheduling changes. Duplicate blocks and collisions with authored
C# overrides are errors. Existing C#-only worlds remain unaffected.

`migrate-room-aspects <source.cs> <rooms.seg> --output NEW.seg` previews an
existing single dispatch chain over unique room fields, preserving static
room properties and registration order, checking guard and nested-body
round trips and retaining associated comments. Unsupported dispatch shapes
fail closed. Preview does not delete or overwrite either input. Branch
order is derived from room declarations: this is equivalent for distinct
room instances with identity tests before guards. Consumers must not alias
room fields when using this migration. Validate the preview and build the
consumer before deleting the original override source.

The runtime hooks are named `prepareRoom(Room roomTarget)` and `prepareDialog()`. Room preparation runs before arrival narration and when building room responses, including without movement. These are preparation hooks, not room-change events. Historical C# names are accepted only by the migration tool.

## Room behaviors

Room declarations may contain one optional `dynamic-name:` (returns string),
`room-cycle:` (returns Cycle), `room-changed:` (existing room-changed handler
semantics), and `prepare-room:` block, each closed by end. The value blocks must
return on every path; an absent block uses the existing null fallback in the
generated override. Returned literal names are implicit translation entries.
The room-changed block uses the existing handler registration and context,
including i. Duplicate global/nested handlers for one room are rejected.
Global room-changed handlers remain supported for worlds with C# room fields.
The transition-oriented before-room-change stays global. Keep genuinely shared
helpers as top-level def declarations.

The preview command `migrate-room-behaviors <rooms.seg> <handlers.seg> <names.cs> <cycles.cs> --output NEW_DIR`
relocates handler source, checks span-independent AST equivalence, verifies the
C# name and cycle dispatches and named arguments, keeps all existing room data
and preparation blocks, and emits three ordered SEG groups plus the residual
C# files. It does not write to the original source paths. Local consumer build
is required before committing migration output.

## Invariant conditions

Optional singleton world lifecycle `invariant-conditions:` ... `end`
implements the existing parameterless public override `invariantConditions()`.
Statements run in their authored order; engine invocation sites do not change.
Duplicate declarations and authored C# override collisions are errors. Ordinary
helpers use `def`. The existing `mark-happened-once` supports C# ref timestamp
migration, including qualified Seg.Utils calls.

`migrate-invariants <file.cs> --world WORLD --output NEW.seg` previews a partial
class containing only the invariant override and parameterless bool helpers.
The preview checks nested condition/statement equivalence, comment inventory
and order; the original file is not modified. Validate consumer compilation
before removing the original C# source. Helpers become ordinary private SEG
definitions; callers outside the partial world class require separate review.

## Objective declarations (14A)

`objective NAME:` ... `end` declares a private instance Objective field.
Required constant string properties: serId, nameReadable. Optional constant
strings: CustomExplanationsIntro, CustomExplanationsFailureTemplate,
ContainedSubject. All except serId are implicit translation entries. Preserve
serId verbatim; renaming the field never changes its serialization ID. Binder
rejects duplicate IDs, names, properties, missing required values, C# field
collisions and nonconstant values. Existing C# objective fields may coexist.

`migrate-objectives <file.cs> --world WORLD --output NEW.seg [--class NAME]`
uses the shared static entity migration with Roslyn, retains property order,
field names, values and comments, and checks parser round-trip. Preview only.
Apply in the private consumer after targeted tests and successful build.

## Object and character declarations (14B)

```seg
object exampleItem:
    name = "Example item"
    loId = "stable-item"
    IsPickableHint = true
    genderNumber = GenderNumber.It
    HotspotPriority = -1
end
character exampleActor:
    name = "Example actor"
    loId = "stable-actor"
    isMale = false
end
```

Both declare private instance fields, with unchanged engine defaults. Metadata values are compile-time strings, bools, integers or enum members. User-facing text is implicitly translatable; IDs and icon paths are not. `name` and `loId` are required; loId is unique across both kinds. The selective Roslyn command `migrate-objects INPUT.cs --world WORLD --output NEW_DIR --remaining-csharp NEW.cs` preserves non-object C# members and checks constant round-trips. No manual-coordinate support.

## Aspect and alternate-position declarations (14C)

```seg
aspect examplePose:
    serId = "stable-pose"
end
alternate-position examplePosition:
    serId = "stable-position"
end
```

Both declare private instance fields of the existing `Aspect` and `AlternatePosition` types. The sole required property is a constant nonempty string `serId`; it is not translated. IDs are unique within each type's own domain, including coexisting authored C# initializers. Rename changes field names and semantic references, never the ID. Runtime registration and savegame lookups remain unchanged.

`migrate-visuals INPUT.cs --world WORLD --output NEW_DIR --remaining-csharp NEW.cs` uses the shared selective Roslyn migration to produce `Aspects.seg` and residual C# without editing the input. It accepts parameterless object initializers, preserves source order, associated comments including XML documentation, and verifies decoded values and residual C# equivalence. Other declarations remain C#. Validate locally before applying.

## Explanation and text-input declarations (14D)

```seg
explanation exampleReason:
    serId = "stable-reason"
    text = "Example reason"
end
explanation-with-cont exampleContinuation:
    serId = "stable-continuation"
    text = "Example continuation..."
end
text-input exampleQuestion:
    serId = "stable-question"
    shortTitle = "Example title"
    longIntro = "Example prompt"
    preamboloExplanation = "Example follow-up"
end
```

All values are constant strings. The explanation kinds require serId and text; text-input requires serId, shortTitle, longIntro and optionally introBeforeSecondTextbox and preamboloExplanation. Omitted arguments retain the existing runtime constructor defaults. The generator uses the existing constructors and applies implicit translation to all text fields, not IDs. IDs are compared ordinally, never trimmed or rewritten on rename; uniqueness is checked per reflection lookup domain, including constant IDs of coexisting authored C# fields. No changes to handler registration, continuation logic, serialization or rendering.

`migrate-text-entities INPUT.cs --world WORLD --output NEW_DIR --remaining-csharp NEW.cs` selectively previews constructor-only declarations (explicit or target-typed new), with positional explanation arguments and positional or named TextInput arguments. It rejects unexpected translation markers, unsupported argument forms and missing required values instead of changing semantics. It verifies parsed declaration values, preserves associated comments and residual C# members, and writes Explanations.seg and TextInputs.seg separately. It never writes to the original source. Templates, fillers, verbs and cutscene IDs are not selected.

## Object/character dynamic names (15A)

```seg
object exampleItem:
    loId = "item-id"
    name = "Item"
    dynamic-name:
        if withArticle:
            ret "the item"
        elif (IsTextMode and (not isForDialog)):
            ret "item on the shelf"
        else:
            ret null
        end
    end
end
```

A single optional dynamic-name block is valid on object and character. It returns string or null on every path; the existing boolean context names withArticle and isForDialog are available only in the block. The generator emits the existing dynamicObjectName(LogicObj lo, bool withArticle, bool isForDialog) override, using reference identity and null for objects without a block. Literal returned names are implicit translation entries. An authored override cannot coexist with SEG blocks. The migration assumes dispatch targets are distinct stable instance fields, as for room dispatch.

`migrate-object-names NAMES.cs OBJECTS.seg... --output NEW_DIR` accepts a single identity dispatch chain, including SwitchHelper.equals and OR groups of unique targets. It verifies source condition/return equivalence, unchanged SEG metadata and unrelated declarations, and residual C# member and comment equality. A shared branch is expanded to identical bodies; associated comments are emitted once, while detached disabled branches remain in residual C#. The original sources are not modified by the preview. No runtime or presentation mode changes.

## Explanation visibility (15B)

```seg
explanation exampleReason:
    serId = "reason-id"
    text = "Example reason"
    visible-when (ready and (not blocked))
end
text-input exampleQuestion:
    serId = "question-id"
    shortTitle = "Question"
    longIntro = "Prompt"
    exclude-exp exampleReason
end
```

`visible-when` is optional and unique on an explanation; it evaluates a boolean expression at query time. `exclude-exp` may be repeated on a text-input, referencing distinct Explanation instance fields. Each rule is independent; unlisted entities are visible by default. Existing C# overrides can coexist only when the corresponding SEG rule family is absent. The generated overrides keep the existing runtime API. No new translation entries. Template and Filler are outside this migration.

`migrate-explanation-visibility VISIBILITY.cs EXPLANATIONS.seg TEXTINPUTS.seg --output NEW_DIR` strictly accepts an identity dispatch with true fallback and conjunctions of exclusion inequalities. Conditions are checked against the original C# AST; all text metadata, unrelated C# members and comments are preserved. Shared conditions are copied per target, with comments once. Disabled/detached branches stay in the residual C#.

## Explanation groups and links (15C)

```seg
exp-group exampleGroup:
    global = true
    intro = "What happens next?"
    exampleReason
    anotherReason
end
exp-family exampleFamily:
    exampleAction
    anotherAction
end
exclude-exp-from-objectives exampleReason:
    except exampleGoal
end
default-text-input-exp-group exampleGroup
```

An exp-group preserves its member order. An intro registers the group with the existing engine; omitting it leaves a reusable array without group registration. At most one group is global; its getter returns a fresh array on every call. exp-family registers its object members. Object and objective declarations may contain CustomExplanations = GROUP and repeated exclude-exp REASON entries. Existing CustomExplanationsIntro and CustomExplanationsFailureTemplate strings retain their translation semantics and, with a custom group, are assigned in the link configuration phase. explanation-with-cont supports Continuations = GROUP, and text-input supports tiCorrectExplanation = REASON. The default-text-input-exp-group rule applies only to text inputs having a non-null correct explanation, after individual assignments. General objective exclusions are applied after specific ones, to all current objectives except the listed references.

```seg
character exampleActor:
    loId = "actor"
    name = "Actor"
    exp-context exampleFamily:
        when (ready and (not blocked))
        group = exampleGroup
        intro = "Optional context prompt"
    end
end
```

Context conditions are evaluated dynamically via the existing callback, not at initialization. The optional intro is translated; omission passes null. All links use the existing configureObjectLinks override after entity construction. The generated group/family arrays are not serialized state. An authored configureObjectLinks cannot coexist with SEG link rules; the global getter is only generated when a global group is declared.

`migrate-exp-links LINKS.cs ENTITIES.seg... --output NEW_DIR` strictly accepts the supported C# configuration patterns, generates ExplanationGroups.seg and inserts links into the original entity declarations. Checks ordered group membership, conditions, references, original metadata and residual C# member/comment equality. Historical comments in the two removed methods are retained in the residual C# file. Preview only; the consumer performs transactional apply and build validation.

## Selective helper migration (16A)

`migrate-private-helpers FUNCTIONS.seg HELPERS.cs... --output NEW_DIR` appends only verified existing-syntax private instance helpers to an existing functions-only SEG document. The original C# method body is removed only after the existing helper verifier and parser certify its translation. Public/protected/override/static methods, overloads, lambdas, using blocks, local functions and by-reference arguments stay in C#. Unsupported constructs are reported individually, not converted partially. The residual C# member and comment inventory and combined SEG AST are checked. Exterior comments remain in C#, interior comments move once to the beginning of their function. No grammar, generator or runtime changes. A consumer build and translation audit are still necessary before committing the actual migration.

## Explicit named cutscene IDs

```seg
named-cutscene-id exampleScene:
    serId = "historical-scene-id"
    title = "Example scene"
end
```

Both properties are mandatory constant strings. The title is implicitly translated; serId is not. The explicit declaration generates one private NamedCutSceneId field, preserving the historic save identity independently of the symbol name. Existing inline named-cutscene blocks and C# calls retain their syntax. If an inline block uses an explicitly declared ID, it reuses that field and its existing quoted title must match; no second field is created. Inline-only declarations continue to work as before. Cross-language navigation and rename apply to the explicit field, never to the serId literal.

`migrate-named-cutscene-ids OBJECTS.cs --world WORLD --output NEW_DIR --remaining-csharp NEW.cs` selectively migrates constant private NamedCutSceneId initializers with explicitly translated titles, using the existing entity migration and comment/AST verification. Other declarations remain unchanged.
