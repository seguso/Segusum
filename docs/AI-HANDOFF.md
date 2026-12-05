# AI Handoff — Segusum

Ultimo aggiornamento: 2026-11-28.

Questo file è il punto di continuità operativo tra ChatGPT, Codex e lo sviluppatore. Va letto insieme ad `AGENTS.md` e, per la storia tecnica dettagliata della DSL/migrazione, a `docs/SEGUSUM-DSL-HANDOUT.md`.

## Repository e relazione col consumer

- Repo: `seguso/Segusum`
- Branch operativo: `main`
- Consumer reale: `seguso/Litgir`, branch `masternew`
- Segusum contiene engine/runtime, DSL SEG, parser/binder/generator, transpiler C# -> SEG, migration tooling, semantic tooling/VS Code extension e web client generico.
- Litgir NON usa un ProjectReference al checkout Segusum: usa package NuGet DEV. Prima di attribuire a Segusum un comportamento osservato in Litgir verificare sempre la provenance del package.

## Stato corrente consolidato

### Gameplay/DSL

La direzione architetturale è: gameplay in SEG; C# resta per engine/runtime/plumbing e contract del game.

Lifecycle SEG già in uso nel consumer:
- `before-room-change`
- `after-action-executed`
- `before-action-executed`
- `start-game`

Le local function/helper gameplay raggiungibili migrano a normali `def`. Non aggiungere primitive ad hoc quando basta una funzione/proprietà/member call/costrutto esistente. Per ora niente syntax lambda SEG salvo task esplicito.

Il transpiler deve fare la traduzione: non tradurre manualmente body gameplay per aggirare un limite.

### Migration tooling

Workflow obbligatorio:
1. frozen input autorevole nel consumer;
2. pure generation;
3. rigenerazione byte-identica;
4. parser/binder diagnostics 0;
5. declaration audit `AlreadyPresent/New/Conflict`;
6. conflict = hard stop;
7. dedup tramite identity/merger, mai concatenazione cieca di output root separati;
8. comment ownership Roslyn limitata alle migration unit selezionate;
9. temporary worktree per lo switch distruttivo;
10. build/test bounded;
11. solo dopo apply al primary.

Gli audit/extract devono escludere genericamente il runtime target già integrato per restare idempotenti.

### Comment preservation

Non basta `comment-loss = 0`: ogni commento deve restare associato semanticamente alla declaration corretta. Il fix recente ha eliminato il leakage da comment inventory globale e usa ownership Roslyn sulle unit selezionate. Preservare anche TODO, codice commentato, rationale, block comments e storia progettuale.

### Semantic tooling / VS Code

Definition, References e Rename condividono identity semantica. Rename verso un nome già occupato deve essere rifiutato semanticamente (`SEGTOOL006`), senza fallback testuale.

Il Tooling Host:
- serializza le RPC semantic tramite gate/coda;
- fa partire il timeout solo quando la request entra in esecuzione;
- propaga cancellation fino a parser, parse cache, semantic workspace e rename validation;
- deve restare responsive anche con overlay editor incompleti/malformati.

La launch action `DSL: Build & Install Segusum VSIX (LSP)` appartiene esclusivamente a Segusum. Il comando npm costruisce client e host, poi crea uno staging temporaneo con versione numerica crescente rispetto a manifest, VSIX locali e installazioni VS Code; non modifica i manifest tracciati. Per ripetere il packaging senza build usare `DSL: Package new VSIX (no rebuild)` e poi `DSL: Install latest VSIX (no rebuild)`. Verificato su Windows: il build/install ha generato e installato `0.1.10-dev`, la generazione senza rebuild `0.1.11-dev` e `install:latest` ha installato `0.1.11`; `code --list-extensions --show-versions` ha confermato entrambe le versioni. Il percorso del repository contiene spazi e non ha impedito npm, vsce o code. I manifest tracciati sono rimasti a 0.1.8 e il working tree è rimasto pulito; i VSIX sono ignorati. Dopo installazione ricaricare la finestra del consumer. La build locale ha emesso warning analyzer/nullability già presenti e npm ha segnalato due vulnerabilità high; non è stato eseguito `npm audit fix`. Eventuali override espliciti del languageServerPath devono essere verificati separatamente.

### UI assets engine/game

Decisione architetturale consolidata: Segusum NON deve fornire identità grafica game-specific tramite PNG/SVG di default.

Il game deve configurare esplicitamente `SegusumUiAssets`, inclusi:
- Hand
- Feet
- Eyes
- Options
- Talk / TalkAvailable
- Objectives / ObjectivesAvailable
- Thinking
- Target
- Exit / ExitDown
- Separator
- Play / PlayDisabled
- InventoryObjectIconsPath
- Favicons (15 path obbligatori tramite `SegusumFaviconAssets`)

Mancanze/null/vuoti devono fallire a startup con errore esplicito. Non reintrodurre directory/filename convenzionali hardcoded nell'engine.

I favicon/manifest sono anch'essi game assets obbligatori, non convenzioni dell'engine.

### Modalità grafica/testuale del client

- La preferenza viene risolta nel browser: `?textmode=0/1/2` prevale su `localStorage`; senza parametro si ripristina la preferenza browser, con default grafico.
- `main43.js` mantiene il valore tri-state e invia `0/1/2` con `X-Segusum-Text-Mode` dal wrapper centralizzato `doPost`. La risposta aggiorna la scelta client usando `grrPresentationMode`; `grrIsTextMode` resta il booleano derivato per il layout e la compatibilità.
- `ApiBase.auth` risolve l'header per ogni richiesta; il bootstrap `createUserAndStartGame` usa lo stesso resolver perché non passa da `auth`. Modalità assente o non valida significa grafica.
- `SegusumSessionStore.SessionData` contiene solo autenticazione/game mode casuale/game ID; non contiene più `IsTextMode`. `loadGame` può riusare il bearer durante un reload.
- `PresentationModeContext.Mode` è l'enum `Graphics=0`, `Text=1`, `TextWithRoomBackgroundPreview=2`, propagato con `AsyncLocal`. `WorldBase.IsTextMode` è soltanto la vista derivata `Mode != Graphics`; il valore non è una proprietà del World condiviso, non è serializzato e non viene passato ai metodi di restore.
- `GetRoomRes.grrPresentationMode` restituisce il valore effettivo e `grrIsTextMode` la vista derivata. La UI mostra `.roomTextMode` per 1 e 2 e la scena grafica per 0; `narImg` e `narRoom` continuano a usare il contesto booleano derivato.
- `GetRoomRes.grrTextModePreviewImg` è nullable e usa `Room.imgPath()` senza fallback. Solo in modalità 2 il client mostra il fondale configurato sopra il titolo nella colonna testuale; l'immagine è nel flusso, limitata alla colonna e non interattiva.
- Package DEV aggiornato e verificato: `0.1.37-dev.844b101947ca`, prodotto dal commit Segusum `844b101947ca8c3a84c7828e06661bd7fca9adcd`. Litgir ha ripristinato questa versione e il build del consumer è riuscito con output separato perché il server/debugger teneva bloccata la directory `bin` normale.
- `user.canPlayGraphicsMode` e le mappe di `FilePersistence` restano per conservare i record legacy; il campo non viene più letto per autenticazione/rendering né inizializzato sui nuovi account.
- Il gameplay SEG non è stato modificato: le sue condizioni testuali/grafiche restano nel runtime e vedono il contesto corrente durante la richiesta.
- La pagina Razor carica `main43.js?ver=97` e `segusum.css?ver=1` dal package `Segusum.WebClient`.
- La verifica `TextModePresentationTests.GameplayState` in Litgir esclude posizioni/elementi di una lista di oggetti di presentazione dal confronto; non dimostra identita completa del World serializzato. L'utente ha successivamente confermato il funzionamento del cambio modalità e dell'anteprima nel gioco; il limite del confronto automatico dei salvataggi resta documentato.

- Il menu Opzioni include un selettore di presentazione (grafica, testo, testo con grafica), distinto da Pro/Casual. Il pulsante usa le stesse classi btnOpt del menu e apre un dialog BootstrapDialog con tre pulsanti a tema (spunta sulla modalità attiva), senza select nativo. Mostra il valore corrente; al cambio aggiorna solo `textmode` nell'URL con `location.replace` preservando gli altri parametri e il frammento. Il bootstrap esistente mantiene la preferenza e riprende la partita. Traduzioni IT/EN/DE nel catalogo engine. Package base incrementata a 0.1.38; verifica runtime locale da eseguire.

- Opzioni: pulsante Lingua a tema, con dialog per Italiano/English (Deutsch visibile se la partita è già sulla route tedesca). Naviga alla route lingua esistente usando ApiPrefix/PathBase, conservando query e frammento. Il bootstrap usa le credenziali/sessione già presenti e invia la nuova lingua alle API; nessun cambio al database o gameplay. Verifica locale da eseguire.

### Ultimo task UX noto

Il click sull'icona occhio/Guarda ora fa lampeggiare una volta gli hotspot già visibili con fade-out -> fade-in. Commit di riferimento su main: `1b37a74d68d170187caa6d497419fc2b1b2fd62c` (`Flash visible hotspots on eye click`).

Non riaprire questo task salvo nuova evidenza di bug.

## Build/package verso Litgir

Il workflow del consumer Litgir è deterministico: `Segusum.version` (SHA completo) e `Segusum.package-base.version` (base SemVer) definiscono la versione DEV esatta, anche in CI. `Segusum.dev.version` è uno specchio diagnostico, non seleziona più il package. L'ultimo package verificato localmente prima del nuovo selettore era `0.1.37-dev.844b101947ca`. Il consumer passa ora alla base 0.1.38 (selettore introdotto nel commit `952f21cc17647aa6f0aacab847b15c4149fe8a4f`); il nuovo package deve ancora essere costruito e provato localmente. Il pin esatto è nei file versionati del consumer, non in questo handoff.

Da VS Code in Litgir:
- `Debug LitGir — Quick`: verifica assets/cache, build senza restore né accesso al feed.
- `Debug LitGir — Restore packages`: verifica il set pinned di sei package, restore/build. Se il feed è assente/incompleto, indica Rebuild Segusum, senza rebuild implicita.
- `Debug LitGir — Rebuild Segusum`: compila il checkout pulito corrente, pubblica i sei package DEV, verifica restore/build e aggiorna SHA/base version tracciati solo dopo successo.
- `scripts/build-litgir-server.ps1 -Mode Check` nel consumer verifica la versione ripristinata senza compilare. Il vecchio script use-latest è un wrapper di Restore, non seleziona per timestamp.

Dopo una modifica funzionale Segusum: commit/push dell'engine, Rebuild Segusum dal consumer, verifica provenance, build/test concordati, commit/push del pin Litgir quando si intende aggiornare il consumer. Non confondere un aggiornamento dell'handoff dell'engine con una nuova versione funzionale del package. La CI verifica che il rebuild pinned non modifichi i pin.

Guardrail:
- no build parallele;
- `UseSharedCompilation=false`;
- `-m:1`;
- `/nodeReuse:false`;
- timeout e process-tree kill;
- niente console esterne visibili; usare terminale integrato / NoNewWindow.

## Coordinamento ChatGPT <-> Codex

Questo file è il **handoff corrente**. Regola:
- ChatGPT/Codex devono leggerlo all'inizio di una nuova sessione;
- dopo un task importante che cambia stato, decisioni, workflow o prossimo lavoro, aggiornare questo file;
- non usarlo come changelog completo: contenere solo stato attuale, decisioni vincolanti, problemi aperti e prossimo lavoro;
- la storia tecnica dettagliata della DSL resta in `SEGUSUM-DSL-HANDOUT.md`;
- se il codice contraddice questo file, verificare il codice/commit corrente e aggiornare il handoff: non perpetuare informazioni stale;
- quando un task è verde, commit + push sempre salvo istruzione esplicita contraria;
- riportare sempre SHA finali di Segusum e, se coinvolto, Litgir.

## Problemi/aperti immediati

- Il workflow Litgir è stato separato in Quick/Restore/Rebuild, con scelta esplicita e pin deterministico; resta da provarlo sul PC Windows dell'utente dopo il pull.
- La prossima grossa migrazione gameplay da `world.cs` non è stata ancora scelta definitivamente. `setStartState` e `configureGameRestrictions` erano stati deliberatamente rimandati; non migrarli senza task esplicito.

## File di riferimento

- `AGENTS.md`: regole operative vincolanti.
- `docs/AI-HANDOFF.md`: questo stato operativo corrente.
- `docs/SEGUSUM-DSL-HANDOUT.md`: handout tecnico/storico dettagliato della DSL e migrazioni.
- Consumer: `seguso/Litgir` -> `AGENTS.md`, `docs/AI-HANDOFF.md`, `docs/ENGINE-CONVENTIONS.md`.


## Room asset catalog (0.1.39)

Optional protected `roomAssetCatalogFileName` on WorldBase selects a JSON at the application content root. Schema: `mapFile` (relative to content root, nullable), `graphicsRoot` (content-root-relative, starting with `wwwroot/`), `rooms` keyed by stable roomId, each with `assetFolderName` (relative to graphicsRoot, or explicit null). The catalog is loaded before reflection registration, and the folder is assigned before Room.registerInWorld parses the graphics. When opted in, missing room IDs are errors, never legacy fallback. Default mapFileName and graphicsRootFolderName derive from the catalog; existing overrides remain supported for non-migrated games. Names, translation annotations, narrative and room IDs remain in C#. No database/save schema changes. Build/runtime validation pending on Windows.


## Local SceneEditor browser link

Optional themed button in Options, emitted only if ASPNETCORE_ENVIRONMENT=Development, Segusum:EnableSceneEditorLink=true, loopback request host and remote IP. On explicit click the client passes only grrCurRoomId and main/tutorial to `segusum-scene://open/<world>/<roomId>`. No server-side process launch or endpoint, no credentials or paths in the URI. SceneEditor owns protocol registration and room lookup. Cache bust main43.js=98. Litgir local launch configurations opt in; production does not. Windows runtime test pending.


## Manual local room graphics reload

Development/loopback/EnableSceneEditorLink opt-in gates both UI and POST api/dev/reloadRoomGraphics (404 otherwise). Uses an existing bearer session and cached world only; no auth bootstrap, database, restore, gameplay handlers, invariant pass, save, focus listener or polling. Requests must match viewing-room state, room ID, logical time and tutorial mode. Parse and validate the replacement layer_data.json, referenced files and alternate positions before assigning the graphics snapshot. Only the current room is reloaded; browser patches graphics fields and reuses rebuildGraphics(true) or refreshes the text+graphics preview. Cache bust main43.js=99. Manual command assumes the export has completed; concurrent export and reload are not an atomic asset transaction. Windows runtime validation pending.

Local graphics reload currently fails on Windows with a cache/session-world mismatch; normal room navigation updates graphics successfully. The development-only endpoint now reports cache miss versus tutorial mismatch, request/session IDs, cached tutorial, cache count, room/time and process ID; no tokens or other users' IDs. No restore or gameplay fallback was added. Await the actual diagnostic before changing cache behavior.

Graphics reload cache miss is now handled by restoring the authenticated user's default autosave using the existing deserializer and requested language/tutorial context. Cached worlds retain the fast path; tutorial mismatch and room/time checks remain. No gameplay action, autosave or invariant pass is invoked by this endpoint. Browser script version 100. Windows runtime validation pending.

Local graphics reload diagnostic: trace MapPathCrossHost calls during ParseCoordFile, compare direct JSON snapshots (absolute paths, UTC timestamp, SHA256, raw sprite/layer entries) from resolved and candidate build/working-directory copies with parser output and final client layers. Browser console emits a JSON diagnostic; script version 101. No path-resolution, parser, cache or gameplay behavior change. Root cause not yet verified at runtime.

Room graphics authoring root: an opted-in host calls Utils.ConfigureRoomGraphicsWebRoot once before creating worlds, with its actual physical web root. ParseCoordFile and graphics reload validation/diagnostics use MapRoomGraphicsPath: the configured root is authoritative even for missing assets, with no build-directory fallback. Hosts without explicit configuration retain the historical MapPathCrossHost behavior. Litgir Development selects its source wwwroot and configures the engine accordingly; Production remains unchanged. Added path resolver regression tests; local build/runtime pending.

## Static room declarations — tranche 13A

Engine support adds `room` declarations, reflection registration, semantic
definition/references/rename across C# and SEG, and AST-based translator
extraction. The generic `migrate-rooms` CLI now builds; the room-focused
generator/tooling tests pass (20/20). Validation found and fixed compile
defects in both the CLI and migrator. Litgir's temporary worktree now builds
against a DEV package from this branch. Its 113 declarations match the room
catalog IDs and source order; the real translator extractor reports exact
string-set parity for the room file and full runtime, with catalog files
unchanged. No private game corpus belongs in Segusum.

The full Segusum solution test run is not green: Admin test compilation has
PresentationMode/bool mismatches, and existing generator/transpiler tests
fail outside room coverage. Do not treat those failures as room regressions
without further evidence. Future room aspects preserve the original ordered
branches and explicit fallback; never globally reset every character.

## Regression stabilization after tranche 13A

The validated room feature is fast-forwarded into main; new work belongs on
main (consumer remains on masternew). Windows regression baseline: 361/368
passed. Candidate fixes on main: System import for generated static types;
outer expression delimiter normalization in migration equivalence; ordered
collection-builder flattening over Roslyn nodes; corrected obsolete helper,
condition and unresolved-title expectations; separate binder and downstream
compiler location checks. New synthetic coverage for nested collection
arguments. Full regression rerun pending on Windows; do not claim green yet.
Admin test compilation remains a separate issue. The next room syntax cleanup
will infer translation from text properties, never from roomId, with legacy
translation fallback preserved; do not rewrite translation catalogs implicitly.

## Room text cleanup and bounded verification

User confirmed 370/370 generator/tooling regression tests passed after the
stabilization fixes (414.6 s). Subsequent tranches must use targeted tests
with a combined hard 120 s budget, not the full suite. Room text properties
nameForMap, whatToSayWhenEnteringRoom and toTheRoom are now implicitly
translatable; explicit markers in SEG are rejected. The migration strips
old C# markers, preserves values/comments/order, and the generator adds
markers for all three text properties. Both translators use shared room
property semantics; no catalog writes. XDocIndexed excludes '+' entries,
so untranslated generic entries do not hide legacy ID-based translations.
This change is on main; local targeted tests and consumer build pending.

## Room aspects tranche 13B (pending local validation)

Approved syntax: aspects inside room, optional when guard, default-room-aspects
and before-dialog-aspects at world scope. Existing overrides and all engine
call sites unchanged. No implicit reset; fallback only when no room/guard
matches. Candidate generator, binder, parser, migration preview and synthetic
tests on main. Migration tool checks unique room dispatch with structural
body/guard verification and comment association; author source not deleted
until consumer build. Targeted tests only (120 s total). Private game sources
must remain in the private repository.

## Preparation hook rename (13B follow-up)

13B passed the consumer migration and build. The author approved `prepare-room`, `default-prepare-room`, `prepare-dialog` and C# `prepareRoom` / `prepareDialog`. The rename changes no scheduling or gameplay behavior. AST, generator, ownership, translators, tests, sample overrides and the migration output follow the new names. The historical C# migration input remains supported; old SEG keywords are intentionally not supported. Targeted regression verification is pending; keep the combined test budget at 120 seconds.

## Room behavior blocks (13B follow-up)

Approved nested dynamic-name, room-cycle and room-changed. The existing
room handler model is normalized for binding and generation, not replaced.
Value dispatch overrides preserve null fallback; implicit literal name
translation and handler extraction supported. New generic preview tool
emits three SEG groups (rooms and helper functions), residual C# sources
and AST verification. No private game contents in engine. Local tests and
consumer migration/build pending; combined test budget 120 seconds.

## Tranche 13C — invariant conditions

The room behavior relocation completed on the consumer. Approved world-level
invariant-conditions syntax, no scheduling changes. Implemented parser,
binder, generator, indexing/ownership, extraction and structural preview
migration with synthetic tests. Qualified ref timestamp calls map to the
existing mark-happened-once statement. Preserve ordered rules, helper bodies
and comments. Local validation pending; 120 s total test/preview budget.

## Tranche 14A — objectives

Approved objective declarations with static text properties and explicit stable
IDs. Parser, binder, generator, semantic tooling, translator extraction and
shared static entity migration implemented with synthetic tests. Local
migration/build pending. No runtime, serialization, or hint logic changes.
Keep targeted verification under 120 seconds. Private game data stays private.

## Tranche 14B — objects and characters

Static `object` and `character` declarations use constant text, bool, int and enum metadata. Both share the stable loId domain. Selective migration via `migrate-objects` writes preview SEG files and residual C#; other declaration types remain authored in C#. Manual hotspot coordinates are retired from the runtime and client. Build/test validation must run locally before applying consumer migration.

## Tranche 14C — visual declarations

Approved `aspect` and `alternate-position` declarations each require a nonempty constant `serId`. They generate private instance fields of the existing runtime types; IDs are never translated and are unique within each type's separate savegame domain. No rendering, asset or registration logic changes. The generic `migrate-visuals` CLI shares selective Roslyn migration with objects/characters, preserving comments, source order and residual C# members. Local consumer validation remains required.

## Tranche 14D — constructor-backed explanation and text-input declarations

The approved `explanation`, `explanation-with-cont` and `text-input` declarations emit private instance fields using the original runtime constructors. Preserve exact IDs (including trailing spaces), original translated text, annotations and omitted optional arguments. Only the text properties are implicit translation entries. Template, Filler, verbs and named cutscene IDs are outside this migration. The selective `migrate-text-entities` command previews Explanations.seg, TextInputs.seg and residual C# with comment/AST/value audits; consumer must validate before applying. Public tests use synthetic examples only.

## Tranche 15A — object dynamic-name blocks

Nested object/character dynamic-name uses the original boolean withArticle/isForDialog context and null fallback; generated override retains its C# signature and reference identity. Literal return texts are implicitly translated. The generic migrate-object-names preview verifies every branch body against the C# source and preserves existing declarations and comments. Shared dispatch body replicated for each unique target with comments once; detached comments stay in residual C#. Tests use synthetic fixtures only. Consumer must validate locally.

## Tranche 15B — explanation visibility

Approved visible-when on explanation and exclude-exp on text-input; default true. Strict selective migration of explanationIsVisible and explanationIsVisibleForTextInput preserves unrelated C# (including dormant feature overrides), text metadata and comments. Public tests use synthetic examples only. Consumer applies locally after targeted tests and translation audit.

## Tranche 15C — explanation links

Approved exp-group, exp-family, exp-context, exclude-exp-from-objectives and default-text-input-exp-group, expanded exclude-exp to object/objective, and typed link properties. The generator keeps getGlobalExplanations fresh-array semantics and configures links in the existing phase, before action handlers and game restrictions; explicit exclusions precede general ones, and correct explanations precede text-input defaults. Dynamic context callbacks retain query-time evaluation. Generic migration validates source patterns and SEG round-trips and retains historical comments in residual C#. Public fixtures are entirely synthetic. Consumer validation is required.

## Tranche 16A — conservative existing-syntax helper migration

Selective private helper preview using existing statement emitter and helper verification. Public API is preserved by leaving public/protected/static/override methods in C#; no new syntax. Unsupported/uncertified functions remain untouched, including lambda/cycle construction, using and ref calls. Actual migration count is determined locally by the preview; do not force conversion of the entire inventory. Residual AST/comment audit, deterministic preview, translation audit and consumer compilation required. Public test fixtures synthetic only.

## Explicit named cutscene IDs

Approved named-cutscene-id blocks with mandatory serId and title. Explicit declaration uses original private runtime field shape and stable ID, leaves C# calls and existing inline cutscene grammar intact, and rejects duplicate stable IDs and conflicting titles. Reuse existing selective entity migration for remaining authored fields, preserving comments and unrelated members. Public tests use synthetic examples only. Consumer must validate local compilation and translation set before applying.
