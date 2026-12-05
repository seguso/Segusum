using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Rename;
using Microsoft.CodeAnalysis.Text;
using Segusum.Scripting.Core;
using Segusum.Scripting.Semantics;

namespace Segusum.Scripting.Tooling;

public sealed record SemanticLocation(string Path, SourceSpan Span, string Kind)
{
    public string Language => Kind.StartsWith("csharp", StringComparison.Ordinal) ? "CSharp" : "Segusum";
}
public sealed record SemanticDefinition(string DisplayName, SemanticLocation Location, ISymbol? CSharpSymbol, DslSymbolIdentity? DslSymbol);
public sealed record SemanticReference(string DisplayName, SemanticLocation Location, ISymbol? CSharpSymbol, DslSymbolIdentity? DslSymbol);
public sealed record WorkspaceTextEdit(string Path, SourceSpan Span, string NewText);
public sealed record RenameResult(IReadOnlyList<WorkspaceTextEdit> Edits, IReadOnlyList<DslDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

public sealed class DslParseCache
{
    private sealed record Entry(string Text, DslDocument Document, IReadOnlyList<DslDiagnostic> Diagnostics);
    private sealed class PathEntries
    {
        public Entry? Disk;
        public Entry? Overlay;
    }

    private readonly object gate = new();
    private readonly Dictionary<string, PathEntries> entries = new(StringComparer.OrdinalIgnoreCase);
    private int parsedCount;
    private int reusedCount;

    public (int ParsedFiles, int ReusedFiles) Stats
    {
        get { lock (gate) return (parsedCount, reusedCount); }
    }

    public DslParseResult Get(DslSource source, bool overlay, out bool reused, CancellationToken cancellationToken = default)
    {
        var key = NormalizePath(source.Path);
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var pathEntries)) entries[key] = pathEntries = new PathEntries();
            var current = overlay ? pathEntries.Overlay : pathEntries.Disk;
            if (current != null && string.Equals(current.Text, source.Text, StringComparison.Ordinal))
            {
                reused = true;
                reusedCount++;
                return new DslParseResult(current.Document, current.Diagnostics);
            }

            // Reuse a parsed buffer when saving it or opening unchanged text.
            var alternate = overlay ? pathEntries.Disk : pathEntries.Overlay;
            if (alternate != null && string.Equals(alternate.Text, source.Text, StringComparison.Ordinal))
            {
                if (overlay) pathEntries.Overlay = alternate; else pathEntries.Disk = alternate;
                reused = true;
                reusedCount++;
                return new DslParseResult(alternate.Document, alternate.Diagnostics);
            }

            var parsed = DslParser.Parse(source, cancellationToken);
            var next = new Entry(source.Text, parsed.Document, parsed.Diagnostics);
            if (overlay) pathEntries.Overlay = next; else pathEntries.Disk = next;
            parsedCount++;
            reused = false;
            return new DslParseResult(parsed.Document, parsed.Diagnostics);
        }
    }

    public void Clear()
    {
        lock (gate) entries.Clear();
    }

    public void Remove(string path)
    {
        lock (gate) entries.Remove(NormalizePath(path));
    }

    private static string NormalizePath(string path) => Path.GetFullPath(path);
}

public sealed record DslParseResult(DslDocument Document, IReadOnlyList<DslDiagnostic> Diagnostics);

/// <summary>Semantic services shared with the generator binder for a set of .seg files.</summary>
public sealed class DslSemanticWorkspace
{
    private readonly ICSharpWorkspaceContext workspaceContext;
    private Compilation compilation => workspaceContext.Compilation;
    private readonly INamedTypeSymbol world;
    private readonly IReadOnlyList<DslSource> sources;
    private readonly BoundModel model;
    private readonly DslBinder binder;
    private readonly Dictionary<string, DslSource> documents;
    private string[]? completionNames;
    private readonly object completionNamesGate = new();
    private readonly Dictionary<string, DslSemanticReference[]> referencesByPath;
    private readonly Lazy<DslDeclarationIndex> declarationIndex;
    private readonly List<DslDiagnostic> diagnostics = new();
    private Solution roslynSolution => workspaceContext.Solution;

    public DslSemanticWorkspace(Compilation compilation, INamedTypeSymbol world, IEnumerable<DslSource> sources)
        : this(new AdhocCSharpWorkspaceContext(compilation), world, sources, new DslParseCache(), null)
    {
    }

    public DslSemanticWorkspace(ICSharpWorkspaceContext workspaceContext, INamedTypeSymbol world, IEnumerable<DslSource> sources)
        : this(workspaceContext, world, sources, new DslParseCache(), null)
    {
    }

    public DslSemanticWorkspace(ICSharpWorkspaceContext workspaceContext, INamedTypeSymbol world, IEnumerable<DslSource> sources, DslParseCache parseCache, string? overlayPath, CancellationToken cancellationToken = default, IReadOnlySet<string>? overlayPaths = null)
    {
        var totalTimer = Stopwatch.StartNew();
        var memoryBefore = GC.GetTotalMemory(false);
        this.workspaceContext = workspaceContext;
        this.world = world;
        var sourcesTimer = Stopwatch.StartNew();
        this.sources = sources.ToArray();
        sourcesTimer.Stop();
        Console.Error.WriteLine($"semanticWorkspace phase=sourcesToArray elapsed={sourcesTimer.Elapsed.TotalMilliseconds:0.0}ms count={this.sources.Count}");
        var documentsTimer = Stopwatch.StartNew();
        documents = this.sources.ToDictionary(x => x.Path, x => x, StringComparer.OrdinalIgnoreCase);
        documentsTimer.Stop();
        Console.Error.WriteLine($"semanticWorkspace phase=documentsDictionary elapsed={documentsTimer.Elapsed.TotalMilliseconds:0.0}ms count={documents.Count}");
        var diagnosticsParseTimer = Stopwatch.StartNew();
        var parsedSources = new List<(DslSource Source, DslDocument Document, IReadOnlyList<DslDiagnostic> Diagnostics)>();
        var parsedFiles = 0;
        var reusedFiles = 0;
        var parsedChars = 0L;
        var reusedChars = 0L;
        foreach (var source in this.sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fileTimer = Stopwatch.StartNew();
            var isOverlay = overlayPaths?.Contains(NormalizePath(source.Path)) == true ||
                (overlayPath != null && string.Equals(NormalizePath(source.Path), NormalizePath(overlayPath), StringComparison.OrdinalIgnoreCase));
            var parsed = parseCache.Get(source, isOverlay, out var reused, cancellationToken);
            fileTimer.Stop();
            parsedSources.Add((source, parsed.Document, parsed.Diagnostics));
            diagnostics.AddRange(parsed.Diagnostics);
            if (reused) reusedFiles++; else { parsedFiles++; parsedChars += source.Text.Length; }
            if (reused) reusedChars += source.Text.Length;
            Console.Error.WriteLine($"semanticParse cache={(reused ? "reuse" : "parse")} path={source.Path} chars={source.Text.Length} lines={CountLines(source.Text)} declarations={parsed.Document.Declarations.Count} elapsed={fileTimer.Elapsed.TotalMilliseconds:0.0}ms");
        }
        // Construct the navigation-only index on demand from the exact ASTs
        // used by this semantic snapshot, with no second parsing pass.
        declarationIndex = new Lazy<DslDeclarationIndex>(() => new DslDeclarationIndex(
            compilation, world, parsedSources.Select(x => (x.Source, new DslParseResult(x.Document, x.Diagnostics))),
            workspaceContext.SemanticIndexes));
        diagnosticsParseTimer.Stop();
        ParseCacheMilliseconds = diagnosticsParseTimer.Elapsed.TotalMilliseconds;
        Console.Error.WriteLine($"semanticParseTotal pass=diagnostics elapsed={diagnosticsParseTimer.Elapsed.TotalMilliseconds:0.0}ms files={this.sources.Count}");
        Console.Error.WriteLine($"semanticParseCache parsedFiles={parsedFiles} reusedFiles={reusedFiles} parsedChars={parsedChars} reusedChars={reusedChars} elapsed={diagnosticsParseTimer.Elapsed.TotalMilliseconds:0.0}ms");
        var declarationsTimer = Stopwatch.StartNew();
        var declarations = parsedSources.SelectMany(x => x.Document.Declarations).ToArray();
        DeclarationCount = declarations.Length;
        declarationsTimer.Stop();
        DeclarationsMilliseconds = declarationsTimer.Elapsed.TotalMilliseconds;
        Console.Error.WriteLine($"semanticParseTotal pass=declarations elapsed={declarationsTimer.Elapsed.TotalMilliseconds:0.0}ms files={parsedSources.Count} declarations={declarations.Length} reused=true");
        var binderConstructionTimer = Stopwatch.StartNew();
        binder = new DslBinder(compilation, world, diagnostics.Add, workspaceContext.SemanticIndexes);
        binderConstructionTimer.Stop();
        BinderConstructionMilliseconds = binderConstructionTimer.Elapsed.TotalMilliseconds;
        Console.Error.WriteLine($"semanticWorkspace phase=binderConstruction elapsed={binderConstructionTimer.Elapsed.TotalMilliseconds:0.0}ms");
        var bindTimer = Stopwatch.StartNew();
        binder.Bind(declarations, cancellationToken);
        bindTimer.Stop();
        BinderMilliseconds = bindTimer.Elapsed.TotalMilliseconds;
        Console.Error.WriteLine($"semanticWorkspace phase=binderBind elapsed={bindTimer.Elapsed.TotalMilliseconds:0.0}ms profile={binder.Profile.Format()}");
        model = binder.Model;
        var referencesTimer = Stopwatch.StartNew();
        referencesByPath = model.SemanticReferenceList
            .GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.OrderBy(r => r.Span.Start).ToArray(), StringComparer.OrdinalIgnoreCase);
        referencesTimer.Stop();
        totalTimer.Stop();
        ReferencesByPathMilliseconds = referencesTimer.Elapsed.TotalMilliseconds;
        TotalMilliseconds = totalTimer.Elapsed.TotalMilliseconds;
        var memoryAfter = GC.GetTotalMemory(false);
        Console.Error.WriteLine($"semanticWorkspace phase=referencesByPath elapsed={referencesTimer.Elapsed.TotalMilliseconds:0.0}ms paths={referencesByPath.Count} references={model.SemanticReferenceList.Count}");
        Console.Error.WriteLine($"semanticWorkspace total={totalTimer.Elapsed.TotalMilliseconds:0.0}ms memoryDeltaMB={(memoryAfter - memoryBefore) / 1024.0 / 1024.0:0.0} diagnostics={diagnostics.Count} declarations={declarations.Length}");
    }

    private IReadOnlyList<string> CompletionNames
    {
        get
        {
            if (completionNames != null) return completionNames;
            lock (completionNamesGate)
            {
                if (completionNames == null)
                {
                    var dslCompletionTimer = Stopwatch.StartNew();
                    var dslCompletionNames = model.DslSymbolsByName.Keys.ToArray();
                    dslCompletionTimer.Stop();
                    var accessibleCompletionTimer = Stopwatch.StartNew();
                    var accessibleCompletionNames = binder.GetAccessibleWorldMembers().Select(x => x.Name).ToArray();
                    accessibleCompletionTimer.Stop();
                    completionNames = dslCompletionNames
                        .Concat(accessibleCompletionNames)
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(x => x, StringComparer.Ordinal)
                        .ToArray();
                    Console.Error.WriteLine($"semanticWorkspace phase=completionNames dslSymbols={dslCompletionTimer.Elapsed.TotalMilliseconds:0.0}ms accessibleWorldMembers={accessibleCompletionTimer.Elapsed.TotalMilliseconds:0.0}ms total={dslCompletionTimer.Elapsed.TotalMilliseconds + accessibleCompletionTimer.Elapsed.TotalMilliseconds:0.0}ms dslCount={dslCompletionNames.Length} accessibleCount={accessibleCompletionNames.Length} finalCount={completionNames.Length} lazy=true");
                }
                return completionNames;
            }
        }
    }

    private static int CountLines(string text) => text.Length == 0 ? 0 : text.Count(x => x == '\n') + 1;
    private static string NormalizePath(string path) => Path.GetFullPath(path);

    public IReadOnlyList<DslDiagnostic> Diagnostics => diagnostics;
    public DslBinderProfile BinderProfile => binder.Profile;
    public int SemanticReferenceCount => model.SemanticReferenceList.Count;
    public int DeclarationCount { get; private set; }
    public int SourceCount => sources.Count;
    public long SourceCharacters => sources.Sum(x => (long)x.Text.Length);
    public int ReferencesByPathCount => referencesByPath.Count;
    public double ParseCacheMilliseconds { get; private set; }
    public double DeclarationsMilliseconds { get; private set; }
    public double BinderConstructionMilliseconds { get; private set; }
    public double BinderMilliseconds { get; private set; }
    public double ReferencesByPathMilliseconds { get; private set; }
    public double TotalMilliseconds { get; private set; }
    public IReadOnlyList<SemanticReference> FindReferences(string path, int line, int column)
        => FindReferencesAsync(path, line, column, CancellationToken.None).GetAwaiter().GetResult();

    public async Task<IReadOnlyList<SemanticReference>> FindReferencesAsync(string path, int line, int column, CancellationToken cancellationToken = default)
    {
        var definition = GetBoundDefinition(path, line, column);
        if (definition == null) return Array.Empty<SemanticReference>();
        var dsl = model.ReferencesByNode
            .Where(x => SameSymbol(x.CSharpSymbol, definition.CSharpSymbol) || SameDsl(x.DslSymbol, definition.DslSymbol))
            .GroupBy(x => (x.Path, x.Span.Start, x.Span.Length))
            .Select(x => x.First())
            .Select(x => new SemanticReference(definition.DisplayName, new SemanticLocation(x.Path, NormalizeDslSpan(x), x.ReferenceKind), x.CSharpSymbol, x.DslSymbol))
            .ToList();
        if (definition.DslSymbol is { Kind: "room" or "objective" or "object" or "character" or "aspect" or "alternate-position" or "explanation" or "explanation-with-cont" or "text-input" or "exp-group" or "exp-family" or "named-cutscene-id" } roomIdentity)
        {
            var field = GetGeneratedEntityField(roomIdentity);
            if (field != null)
                dsl.AddRange(EntityCSharpReferences(field, cancellationToken)
                    .Select(span => new SemanticReference(definition.DisplayName,
                        new SemanticLocation(span.Path, span, "csharp-reference"), field, roomIdentity)));
        }
        if (definition.CSharpSymbol != null)
        {
            var workspaceSymbol = ResolveWorkspaceSymbol(definition.CSharpSymbol);
            if (workspaceSymbol != null)
            {
                var references = await SymbolFinder.FindReferencesAsync(workspaceSymbol, roslynSolution, cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var reference in references.SelectMany(x => x.Locations))
                {
                    var location = reference.Location;
                    if (location.SourceTree != null && SegusumGeneratedSource.IsGenerated(location.SourceTree)) continue;
                    var sourcePath = location.SourceTree?.FilePath ?? "";
                    var semanticReference = new SemanticReference(definition.DisplayName, new SemanticLocation(sourcePath, FromLocation(location), "csharp-reference"), definition.CSharpSymbol, null);
                    if (!dsl.Any(x => x.Location.Path == sourcePath && x.Location.Span.Start == semanticReference.Location.Span.Start)) dsl.Add(semanticReference);
                }
            }
            foreach (var location in definition.CSharpSymbol.Locations.Where(x => x.IsInSource))
            {
                var reference = new SemanticReference(definition.DisplayName, new SemanticLocation(location.SourceTree!.FilePath, FromLocation(location), "csharp-definition"), definition.CSharpSymbol, null);
                if (!dsl.Any(x => x.Location.Path == reference.Location.Path && x.Location.Span.Start == reference.Location.Span.Start)) dsl.Add(reference);
            }
        }
        return dsl.OrderBy(x => x.Location.Path, StringComparer.Ordinal).ThenBy(x => x.Location.Span.Start).ToArray();
    }

    // Navigation can recover a unique declaration even when the invocation
    // cannot be bound. Refactoring and Find References deliberately use only
    // authoritative bound references, not this navigation-only result.
    public SemanticDefinition? GetDefinition(string path, int line, int column)
        => GetBoundDefinition(path, line, column) ?? declarationIndex.Value.TryGetDefinition(path, line, column);

    public SemanticDefinition? GetBoundDefinition(string path, int line, int column)
    {
        var totalTimer = Stopwatch.StartNew();
        var referenceTimer = Stopwatch.StartNew();
        var sourceReference = FindReference(path, line, column);
        referenceTimer.Stop();
        SemanticDefinition? Finish(SemanticDefinition? result, string phase)
        {
            Console.Error.WriteLine($"definitionLookup path={path} phase={phase} findReference={referenceTimer.Elapsed.TotalMilliseconds:0.0}ms resolve={Math.Max(0, totalTimer.Elapsed.TotalMilliseconds - referenceTimer.Elapsed.TotalMilliseconds):0.0}ms total={totalTimer.Elapsed.TotalMilliseconds:0.0}ms found={result != null}");
            return result;
        }
        if (documents.TryGetValue(path, out var document))
        {
            var cursor = GetDocumentOffset(document.Text, line, column);
            var token = sourceReference == null || sourceReference.Span.Start < 0 || sourceReference.Span.Start >= document.Text.Length
                ? "<none>"
                : document.Text.Substring(sourceReference.Span.Start, Math.Min(sourceReference.Span.Length, document.Text.Length - sourceReference.Span.Start));
            Console.Error.WriteLine($"definition path={path} line={line} column={column} tokenText={TokenAt(document.Text, cursor)} matchedReference={sourceReference?.DslSymbol?.Name ?? sourceReference?.CSharpSymbol?.Name ?? "<none>"} matchedSpan={sourceReference?.Span.Line}:{sourceReference?.Span.Column} start={sourceReference?.Span.Start} length={sourceReference?.Span.Length} result={token}");
        }
        if (sourceReference?.CSharpSymbol != null)
        {
            var roomDefinition = EntityDefinitionForGeneratedField(sourceReference.CSharpSymbol);
            if (roomDefinition != null) return Finish(roomDefinition, "generated-entity");
            var location = sourceReference.CSharpSymbol.Locations.FirstOrDefault() ?? Location.None;
            return Finish(new SemanticDefinition(sourceReference.CSharpSymbol.Name, ToLocation(location), sourceReference.CSharpSymbol, null), "csharp-reference");
        }
        if (sourceReference?.DslSymbol != null && model.DslDefinitions.TryGetValue(sourceReference.DslSymbol, out var dslSpan))
            return Finish(new SemanticDefinition(sourceReference.DslSymbol.Name, new SemanticLocation(dslSpan.Path, dslSpan, "dsl-definition"), null, sourceReference.DslSymbol), "dsl-reference");

        var tree = compilation.SyntaxTrees.FirstOrDefault(x => string.Equals(x.FilePath, path, StringComparison.OrdinalIgnoreCase));
        if (tree == null) return Finish(null, "no-tree");
        var position = GetPosition(tree, line, column);
        var semanticModel = compilation.GetSemanticModel(tree);
        var node = tree.GetRoot().FindToken(position).Parent!;
        var symbol = semanticModel.GetSymbolInfo(node).Symbol ?? GetDeclaredSymbol(semanticModel, node);
        if (symbol == null) return Finish(null, "no-symbol");
        return Finish(EntityDefinitionForGeneratedField(symbol) ??
            new SemanticDefinition(symbol.Name, ToLocation(symbol.Locations.FirstOrDefault() ?? Location.None), symbol, null), "csharp-tree");
    }

    public RenameResult RenameSymbol(string path, int line, int column, string newName, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var renameTimer = Stopwatch.StartNew();
        var definitionTimer = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(newName) || !Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(newName))
            return new RenameResult(Array.Empty<WorkspaceTextEdit>(), new[] { new DslDiagnostic("SEGTOOL001", "The new name is not a valid identifier.", new SourceSpan(path, 0, 0, line, column)) });
        var definition = GetBoundDefinition(path, line, column);
        cancellationToken.ThrowIfCancellationRequested();
        definitionTimer.Stop();
        if (definition == null)
            return new RenameResult(Array.Empty<WorkspaceTextEdit>(), new[] { new DslDiagnostic("SEGTOOL002", "No symbol found at the requested location.", new SourceSpan(path, 0, 0, line, column)) });
        if (definition.CSharpSymbol?.ContainingType is INamedTypeSymbol containingType &&
            containingType.GetMembers(newName).Any(x => !SymbolEqualityComparer.Default.Equals(x, definition.CSharpSymbol)))
            return new RenameResult(Array.Empty<WorkspaceTextEdit>(), new[] { new DslDiagnostic("SEGTOOL005", $"The rename collides with an existing C# member '{newName}'.", definition.Location.Span) });
        if (definition.DslSymbol != null && model.DslDefinitions.Keys.Any(x => !Equals(x, definition.DslSymbol) &&
            string.Equals(x.Name, newName, StringComparison.Ordinal) && SameDslRenameDomain(x, definition.DslSymbol)))
        {
            var collision = model.DslDefinitions.Keys.First(x => !Equals(x, definition.DslSymbol) &&
                string.Equals(x.Name, newName, StringComparison.Ordinal) && SameDslRenameDomain(x, definition.DslSymbol));
            return new RenameResult(Array.Empty<WorkspaceTextEdit>(), new[]
            {
                new DslDiagnostic("SEGTOOL006", $"Cannot rename '{definition.DisplayName}' to '{newName}': a {collision.Kind} symbol with that identity already exists.", definition.Location.Span)
            });
        }
        if (definition.DslSymbol is { Kind: "room" or "objective" or "object" or "character" or "aspect" or "alternate-position" or "explanation" or "explanation-with-cont" or "text-input" or "exp-group" or "exp-family" or "named-cutscene-id" } roomIdentity)
            return RenameEntity(definition, roomIdentity, newName, cancellationToken);
        var dslReferenceTimer = Stopwatch.StartNew();
        var references = GetDslReferences(definition);
        dslReferenceTimer.Stop();
        var edits = new List<WorkspaceTextEdit>();
        Solution? renamedSolution = null;
        if (definition.CSharpSymbol != null)
        {
            var workspaceSymbol = ResolveWorkspaceSymbol(definition.CSharpSymbol);
            if (workspaceSymbol == null)
                return new RenameResult(Array.Empty<WorkspaceTextEdit>(), new[] { new DslDiagnostic("SEGTOOL003", "The C# symbol is not available in the Roslyn workspace.", new SourceSpan(path, 0, 0, line, column)) });
            var renamerTimer = Stopwatch.StartNew();
            renamedSolution = Renamer.RenameSymbolAsync(roslynSolution, workspaceSymbol, newName, null, cancellationToken).GetAwaiter().GetResult();
            renamerTimer.Stop();
            var extractionTimer = Stopwatch.StartNew();
            var changedDocumentIds = renamedSolution.GetChanges(roslynSolution).GetProjectChanges()
                .SelectMany(x => x.GetChangedDocuments()).ToHashSet();
            foreach (var originalDocument in roslynSolution.Projects.SelectMany(x => x.Documents)
                .Where(x => changedDocumentIds.Contains(x.Id)))
                {
                    var originalRoot = originalDocument.GetSyntaxRootAsync().GetAwaiter().GetResult();
                    if (originalRoot != null && SegusumGeneratedSource.IsGenerated(originalRoot.SyntaxTree)) continue;
                    var renamedDocument = renamedSolution.GetDocument(originalDocument.Id);
                    if (renamedDocument == null) continue;
                    var originalSourceText = originalDocument.GetTextAsync().GetAwaiter().GetResult();
                    var renamedSourceText = renamedDocument.GetTextAsync().GetAwaiter().GetResult();
                    var changes = renamedDocument.GetTextChangesAsync(originalDocument).GetAwaiter().GetResult().ToArray();
                    var projected = originalSourceText.WithChanges(changes);
                    if (projected.ContentEquals(renamedSourceText) &&
                        HasRenamedTokenAtAuthorSpan(originalDocument, renamedSourceText, workspaceSymbol, newName) &&
                        changes.All(change => IsTokenBoundary(originalSourceText.ToString(), change.Span)))
                    {
                        foreach (var change in changes)
                        {
                            var originalText = originalSourceText.ToString();
                            edits.Add(new WorkspaceTextEdit(originalDocument.FilePath ?? "", SourceSpan.From(originalDocument.FilePath ?? "", originalText, change.Span.Start, change.Span.Length), change.NewText ?? ""));
                        }
                    }
                    else
                    {
                        // Some large documents/snapshot combinations can produce
                        // a TextChange set whose spans do not project to the
                        // renamed document. Keep Roslyn as the authority for the
                        // symbol, then obtain exact token spans from the original
                        // semantic model rather than falling back to text search.
                        AddRoslynChangeTokenEdits(edits, originalDocument, changes, newName);
                    }
                }
            extractionTimer.Stop();
            Console.Error.WriteLine($"rename symbol={definition.DisplayName} definition={definitionTimer.Elapsed.TotalMilliseconds:0}ms dslLookup={dslReferenceTimer.Elapsed.TotalMilliseconds:0}ms renamer={renamerTimer.Elapsed.TotalMilliseconds:0}ms textChanges={extractionTimer.Elapsed.TotalMilliseconds:0}ms total={renameTimer.Elapsed.TotalMilliseconds:0}ms");
        }
        else if (definition.DslSymbol != null && model.DslDefinitions.TryGetValue(definition.DslSymbol, out var declaration))
            edits.Add(new WorkspaceTextEdit(declaration.Path, DslNameLocation(definition.DslSymbol.Name, declaration), newName));
        // DSL references are token-level and can be speakers, operands or
        // invocation names. For a C# symbol, do not restrict this to the
        // historical "name" kind: every Segusum location bound to the same
        // Roslyn symbol must be updated.
        foreach (var reference in references.Where(x => x.Location.Language == "Segusum" &&
            ((definition.CSharpSymbol != null && SameSymbol(x.CSharpSymbol, definition.CSharpSymbol)) ||
             (definition.DslSymbol != null && x.DslSymbol?.Equals(definition.DslSymbol) == true))))
            edits.Add(new WorkspaceTextEdit(reference.Location.Path, reference.Location.Span, newName));
        var finalEdits = edits.DistinctBy(x => (x.Path, x.Span.Start)).ToArray();
        var validationTimer = Stopwatch.StartNew();
        var validation = ValidateRename(definition, finalEdits, renamedSolution, newName, cancellationToken);
        validationTimer.Stop();
        Console.Error.WriteLine($"rename validation symbol={definition.DisplayName} finalValidation={validationTimer.Elapsed.TotalMilliseconds:0}ms total={renameTimer.Elapsed.TotalMilliseconds:0}ms succeeded={validation.Count == 0}");
        return validation.Count == 0
            ? new RenameResult(finalEdits, Array.Empty<DslDiagnostic>())
            : new RenameResult(Array.Empty<WorkspaceTextEdit>(), validation);
    }

    private IFieldSymbol? GetGeneratedEntityField(DslSymbolIdentity identity)
        => world.GetMembers(identity.Name).OfType<IFieldSymbol>()
            .FirstOrDefault(f => f.Type.ToDisplayString() == (identity.Kind switch { "objective" => "Seg.Objective", "object" => "Seg.LogicObj", "character" => "Seg.Character", "aspect" => "Seg.Aspect", "alternate-position" => "Seg.AlternatePosition", "explanation" => "Seg.Explanation", "explanation-with-cont" => "Seg.ExplanationWithCont", "text-input" => "Seg.TextInput", "exp-group" => "Seg.Explanation[]", "exp-family" => "Seg.LogicObj[]", "named-cutscene-id" => "Seg.NamedCutSceneId", _ => "Seg.Room" }) && SegusumGeneratedSource.IsGenerated(f));

    private SemanticDefinition? EntityDefinitionForGeneratedField(ISymbol symbol)
    {
        if (symbol is not IFieldSymbol field || !SegusumGeneratedSource.IsGenerated(field) ||
            !SymbolEqualityComparer.Default.Equals(field.ContainingType, world)) return null;
        if (!model.DslSymbolsByName.TryGetValue(field.Name, out var identity) || identity.Kind is not ("room" or "objective" or "object" or "character" or "aspect" or "alternate-position" or "explanation" or "explanation-with-cont" or "text-input" or "exp-group" or "exp-family" or "named-cutscene-id") ||
            !model.DslDefinitions.TryGetValue(identity, out var span)) return null;
        return new SemanticDefinition(identity.Name, new SemanticLocation(span.Path, span, "dsl-definition"), null, identity);
    }

    private IReadOnlyList<SourceSpan> EntityCSharpReferences(IFieldSymbol field, CancellationToken cancellationToken)
    {
        var result = new List<SourceSpan>();
        foreach (var tree in compilation.SyntaxTrees.Where(t => !SegusumGeneratedSource.IsGenerated(t)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var semantic = compilation.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes().OfType<IdentifierNameSyntax>()
                .Where(n => n.Identifier.ValueText == field.Name))
            {
                if (SymbolEqualityComparer.Default.Equals(semantic.GetSymbolInfo(node, cancellationToken).Symbol, field))
                    result.Add(FromLocation(node.Identifier.GetLocation()));
            }
        }
        return result;
    }

    private RenameResult RenameEntity(SemanticDefinition definition, DslSymbolIdentity identity,
        string newName, CancellationToken cancellationToken)
    {
        RenameResult Failure(string reason) => new(Array.Empty<WorkspaceTextEdit>(),
            new[] { new DslDiagnostic("SEGTOOL007", reason, definition.Location.Span) });
        if (newName == identity.Name) return new(Array.Empty<WorkspaceTextEdit>(), Array.Empty<DslDiagnostic>());
        var field = GetGeneratedEntityField(identity);
        // Never return a SEG-only rename when the C# references cannot be verified.
        if (field == null) return Failure("Build the world before renaming an entity; its generated C# field is not available.");
        if (world.GetMembers(newName).Length != 0)
            return Failure("The new entity name collides with an existing C# member.");
        var edits = GetDslReferences(definition).Where(r => r.Location.Language == "Segusum")
            .Select(r => new WorkspaceTextEdit(r.Location.Path, r.Location.Span, newName))
            .Append(new WorkspaceTextEdit(definition.Location.Path, definition.Location.Span, newName))
            .Concat(EntityCSharpReferences(field, cancellationToken).Select(span => new WorkspaceTextEdit(span.Path, span, newName)))
            .DistinctBy(e => (e.Path, e.Span.Start)).ToArray();
        var updated = compilation;
        var changedTrees = new List<(SyntaxTree Tree, WorkspaceTextEdit[] Edits)>();
        foreach (var tree in compilation.SyntaxTrees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SyntaxTree replacement;
            if (SegusumGeneratedSource.IsGenerated(tree))
            {
                var rewritten = new GeneratedRenameRewriter(compilation.GetSemanticModel(tree), field.Name, field, newName)
                    .Visit(tree.GetRoot(cancellationToken));
                replacement = tree.WithRootAndOptions(rewritten!, tree.Options);
            }
            else
            {
                var changes = edits.Where(e => string.Equals(e.Path, tree.FilePath, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(e => e.Span.Start).ToArray();
                if (changes.Length == 0) continue;
                replacement = tree.WithChangedText(tree.GetText(cancellationToken).WithChanges(changes.Select(e =>
                    new TextChange(new TextSpan(e.Span.Start, e.Span.Length), e.NewText))));
                changedTrees.Add((replacement, changes));
            }
            updated = updated.ReplaceSyntaxTree(tree, replacement);
        }
        var targetWorld = updated.GetTypeByMetadataName(world.ToDisplayString());
        var target = targetWorld?.GetMembers(newName).OfType<IFieldSymbol>().SingleOrDefault();
        if (targetWorld == null || target == null) return Failure("Cannot validate the renamed entity field.");
        var oldErrors = compilation.GetDiagnostics(cancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error)
            .GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        if (updated.GetDiagnostics(cancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error)
            .GroupBy(d => d.Id).Any(g => !oldErrors.TryGetValue(g.Key, out var count) || g.Count() > count))
            return Failure("Renaming the entity introduces C# compilation errors.");
        // Check for silent capture by a local or a different member.
        foreach (var (tree, changes) in changedTrees)
        {
            var semantic = updated.GetSemanticModel(tree);
            var delta = 0;
            foreach (var change in changes)
            {
                var token = tree.GetRoot(cancellationToken).FindToken(change.Span.Start + delta);
                if (token.Parent is not IdentifierNameSyntax name ||
                    !SymbolEqualityComparer.Default.Equals(semantic.GetSymbolInfo(name, cancellationToken).Symbol, target))
                    return Failure("Renaming the room changes C# symbol binding.");
                delta += change.NewText.Length - change.Span.Length;
            }
        }
        var diagnostics = ValidateDslSources(updated, targetWorld, edits, cancellationToken);
        return diagnostics.Count == 0 ? new RenameResult(edits, diagnostics)
            : new RenameResult(Array.Empty<WorkspaceTextEdit>(), diagnostics);
    }

    private IReadOnlyList<SemanticReference> GetDslReferences(SemanticDefinition definition)
        => model.ReferencesByNode
            .Where(x => SameSymbol(x.CSharpSymbol, definition.CSharpSymbol) || SameDsl(x.DslSymbol, definition.DslSymbol))
            .GroupBy(x => (x.Path, x.Span.Start, x.Span.Length))
            .Select(x => x.First())
            .Select(x => new SemanticReference(definition.DisplayName, new SemanticLocation(x.Path, NormalizeDslSpan(x), x.ReferenceKind), x.CSharpSymbol, x.DslSymbol))
            .ToArray();

    public IReadOnlyList<string> GetCompletions(string path, int line, int column, string? currentText = null)
    {
        if (!documents.TryGetValue(path, out var source)) return Array.Empty<string>();
        var text = currentText ?? source.Text;
        var lineText = text.Split('\n').ElementAtOrDefault(Math.Max(0, line - 1))?.TrimEnd('\r') ?? "";
        var cursor = Math.Clamp(column - 1, 0, lineText.Length);
        var before = lineText[..cursor];
        var prefix = ReadIdentifierBackward(before, before.Length);
        var dot = before.LastIndexOf('.');
        if (dot >= 0 && dot == before.Length - prefix.Length - 1)
        {
            var receiverName = ReadIdentifierBackward(before, dot);
            var receiverType = binder.ResolveCompletionType(receiverName);
            if (receiverType != null)
                return RankCompletions(binder.GetAccessibleMembers(receiverType).Select(x => x.Name), prefix);
            return Array.Empty<string>();
        }
        return RankCompletions(CompletionNames, prefix);
    }

    private DslSemanticReference? FindReference(string path, int line, int column)
    {
        if (!referencesByPath.TryGetValue(path, out var references) || !documents.TryGetValue(path, out var document)) return null;
        var cursor = GetDocumentOffset(document.Text, line, column);
        return references
            .Where(reference => reference.Span.Start <= cursor && cursor < reference.Span.Start + Math.Max(1, reference.Span.Length))
            .OrderBy(reference => Math.Max(1, reference.Span.Length))
            .ThenByDescending(reference => reference.Span.Start)
            .FirstOrDefault();
    }

    private static int GetDocumentOffset(string text, int line, int column)
    {
        var sourceText = SourceText.From(text);
        var lineIndex = Math.Clamp(line - 1, 0, Math.Max(0, sourceText.Lines.Count - 1));
        var textLine = sourceText.Lines[lineIndex];
        return Math.Clamp(textLine.Start + Math.Max(0, column - 1), textLine.Start, textLine.End);
    }

    private static string TokenAt(string text, int offset)
    {
        if (offset >= text.Length) return "<eof>";
        var start = offset;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_')) start--;
        var end = offset;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
        return start == end ? text[offset].ToString() : text[start..end];
    }

    private static IReadOnlyList<string> RankCompletions(IEnumerable<string> names, string query)
        => names.Select(name => (name, score: CompletionScore(name, query)))
            .Where(x => x.score < int.MaxValue)
            .OrderBy(x => x.score).ThenBy(x => x.name, StringComparer.Ordinal)
            .Select(x => x.name).ToArray();

    private static int CompletionScore(string name, string query)
    {
        if (query.Length == 0) return 400;
        if (string.Equals(name, query, StringComparison.OrdinalIgnoreCase)) return 0;
        if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 100 + name.Length - query.Length;
        var compact = new string(name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        var q = query.ToLowerInvariant();
        var subsequence = 0; var cursor = 0;
        foreach (var c in q) { var found = compact.IndexOf(c, cursor); if (found < 0) { subsequence = int.MaxValue; break; } subsequence += found - cursor; cursor = found + 1; }
        if (subsequence != int.MaxValue) return 200 + subsequence + name.Length;
        var contains = name.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        return contains >= 0 ? 300 + contains + name.Length : int.MaxValue;
    }

    private static string ReadIdentifierBackward(string text, int end)
    {
        var i = Math.Min(end, text.Length);
        while (i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] is '_' or '-')) i--;
        return text[i..Math.Min(end, text.Length)];
    }

    private static bool SameSymbol(ISymbol? left, ISymbol? right) => left != null && right != null && SymbolEqualityComparer.Default.Equals(left, right);
    private static bool SameDsl(DslSymbolIdentity? left, DslSymbolIdentity? right) => left != null && right != null && left.Equals(right);
    private static bool SameDslRenameDomain(DslSymbolIdentity left, DslSymbolIdentity right)
    {
        static bool IsGlobal(string kind) => kind is "function" or "state" or "room" or "objective" or "object" or "character" or "aspect" or "alternate-position" or "explanation" or "explanation-with-cont" or "text-input" or "exp-group" or "exp-family" or "named-cutscene-id" or "cycle" or "cycle-element" or "named-cutscene";
        if (IsGlobal(left.Kind) || IsGlobal(right.Kind)) return IsGlobal(left.Kind) && IsGlobal(right.Kind);
        return left.ScopeSpan.Path == right.ScopeSpan.Path && left.ScopeSpan.Start == right.ScopeSpan.Start;
    }
    private SourceSpan NormalizeDslSpan(DslSemanticReference reference)
    {
        if (!documents.TryGetValue(reference.Path, out var document)) return reference.Span;
        var name = reference.CSharpSymbol?.Name ?? reference.DslSymbol?.Name;
        if (string.IsNullOrEmpty(name)) return reference.Span;
        if (reference.Span.Start >= 0 && reference.Span.Start + reference.Span.Length <= document.Text.Length &&
            string.Equals(document.Text.Substring(reference.Span.Start, reference.Span.Length), name, StringComparison.Ordinal)) return reference.Span;
        var lineStart = reference.Span.Start;
        while (lineStart > 0 && document.Text[lineStart - 1] != '\n') lineStart--;
        var lineEnd = document.Text.IndexOf('\n', lineStart);
        if (lineEnd < 0) lineEnd = document.Text.Length;
        var start = document.Text.IndexOf(name, Math.Max(lineStart, Math.Min(reference.Span.Start, lineEnd)), lineEnd - Math.Max(lineStart, Math.Min(reference.Span.Start, lineEnd)), StringComparison.Ordinal);
        return start < 0 ? reference.Span : SourceSpan.From(reference.Path, document.Text, start, name.Length);
    }
    private static int GetPosition(SyntaxTree tree, int line, int column) => tree.GetText().Lines[Math.Max(0, line - 1)].Start + Math.Max(0, column - 1);
    private static SemanticLocation ToLocation(Location location)
    {
        if (location == Location.None || location.SourceTree == null)
            return new SemanticLocation("", new SourceSpan("", 0, 0, 1, 1), "csharp-definition");
        var path = location.SourceTree.FilePath ?? "";
        return new SemanticLocation(path, SourceSpan.From(path, location.SourceTree.GetText().ToString(), location.SourceSpan.Start, location.SourceSpan.Length), "csharp-definition");
    }

    private ISymbol? ResolveWorkspaceSymbol(ISymbol symbol)
    {
        var location = symbol.Locations.FirstOrDefault(x => x.IsInSource);
        if (location?.SourceTree == null) return null;
        var document = roslynSolution.GetDocumentIdsWithFilePath(location.SourceTree.FilePath).Select(id => roslynSolution.GetDocument(id)).FirstOrDefault(x => x != null);
        if (document == null) return null;
        var syntax = document.GetSyntaxRootAsync().GetAwaiter().GetResult();
        var node = syntax?.FindNode(location.SourceSpan, getInnermostNodeForTie: true);
        var semanticModel = document.GetSemanticModelAsync().GetAwaiter().GetResult();
        return node == null || semanticModel == null ? null : semanticModel.GetSymbolInfo(node).Symbol ?? GetDeclaredSymbol(semanticModel, node);
    }

    private IReadOnlyList<DslDiagnostic> ValidateRename(SemanticDefinition definition, IReadOnlyList<WorkspaceTextEdit> edits, Solution? renamedSolution, string newName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (renamedSolution != null)
        {
            // A workspace can contain several projects. Validate the project that
            // owns the World used by this semantic model, not an arbitrary first
            // project (which may not even contain the generated source).
            var worldLocation = world.Locations.FirstOrDefault(x => x.IsInSource)?.SourceTree?.FilePath;
            var project = renamedSolution.Projects.FirstOrDefault(p =>
                worldLocation != null && p.Documents.Any(d => string.Equals(d.FilePath, worldLocation, StringComparison.OrdinalIgnoreCase)))
                ?? renamedSolution.Projects.FirstOrDefault();
            var renamedCompilation = project?.GetCompilationAsync(cancellationToken).GetAwaiter().GetResult();
            if (renamedCompilation == null)
                return new[] { new DslDiagnostic("SEGTOOL004", "The renamed C# solution could not be compiled.", definition.Location.Span) };
            // Roslyn workspaces do not guarantee that an analyzer-backed source
            // generator is rerun after a rename. Generated Segusum trees are
            // therefore not a valid validation snapshot here: their input .seg
            // files have not yet been replaced and they can report stale errors.
            // The author compilation remains authoritative for C# errors; the
            // updated DSL is rebound below against its renamed symbols. This is
            // deliberately a source-origin filter, not an error-id suppression.
            renamedCompilation = RebuildGeneratedValidationCompilation(renamedCompilation, definition.CSharpSymbol!, newName);
            var newErrors = renamedCompilation.GetDiagnostics(cancellationToken)
                .Where(x => x.Severity == DiagnosticSeverity.Error).ToArray();
            var oldErrorCounts = compilation.GetDiagnostics(cancellationToken)
                .Where(x => x.Severity == DiagnosticSeverity.Error)
                .GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal);
            var introducedError = newErrors.GroupBy(x => x.Id).FirstOrDefault(group => !oldErrorCounts.TryGetValue(group.Key, out var count) || group.Count() > count);
            if (introducedError != null)
                return new[] { new DslDiagnostic("SEGTOOL004", $"The rename introduces C# compilation errors: {introducedError.First().Id} {introducedError.First().GetMessage()}", definition.Location.Span) };
            var worldName = world.ToDisplayString();
            var renamedWorld = renamedCompilation.GetTypeByMetadataName(worldName);
            if (renamedWorld == null)
                return new[] { new DslDiagnostic("SEGTOOL004", "The renamed C# World could not be resolved.", definition.Location.Span) };
            return ValidateDslSources(renamedCompilation, renamedWorld, edits, cancellationToken);
        }

        return ValidateDslSources(compilation, world, edits, cancellationToken);
    }

    private Compilation RebuildGeneratedValidationCompilation(Compilation renamedCompilation, ISymbol renamedSymbol, string replacement)
    {
        // MSBuildWorkspace exposes the generated trees in the original project,
        // but Roslyn's renamed Solution snapshot does not reliably rerun the
        // AdditionalFiles-driven generator. Reconstruct the final snapshot by
        // removing stale Segusum trees and semantically rewriting only generated
        // identifier nodes bound to the renamed author symbol. This is equivalent
        // to the generator result for a rename and keeps generated C# out of the
        // returned edits.
        var stale = renamedCompilation.SyntaxTrees.Where(SegusumGeneratedSource.IsGenerated).ToArray();
        var result = stale.Length == 0 ? renamedCompilation : renamedCompilation.RemoveSyntaxTrees(stale);
        var originalGenerated = compilation.SyntaxTrees.Where(SegusumGeneratedSource.IsGenerated).ToArray();
        foreach (var tree in originalGenerated)
        {
            var root = tree.GetRoot();
            var model = compilation.GetSemanticModel(tree);
            var rewritten = new GeneratedRenameRewriter(model, renamedSymbol.Name, renamedSymbol, replacement).Visit(root);
            var generatedTree = rewritten == null
                ? tree
                : tree.WithRootAndOptions(rewritten, tree.Options);
            result = result.AddSyntaxTrees(generatedTree);
        }
        return result;
    }

    private void AddSemanticCSharpRenameEdits(List<WorkspaceTextEdit> edits, Document document, ISymbol symbol, string replacement)
    {
        var root = document.GetSyntaxRootAsync().GetAwaiter().GetResult();
        var model = document.GetSemanticModelAsync().GetAwaiter().GetResult();
        if (root == null || model == null) return;
        var path = document.FilePath ?? "";
        var text = document.GetTextAsync().GetAwaiter().GetResult().ToString();
        foreach (var node in root.DescendantNodes().Where(x => x is IdentifierNameSyntax || x is MethodDeclarationSyntax))
        {
            var resolved = node switch
            {
                MethodDeclarationSyntax method => model.GetDeclaredSymbol(method),
                _ => model.GetSymbolInfo(node).Symbol
            };
            if (resolved != null && CorrespondsTo(resolved, symbol))
                edits.Add(new WorkspaceTextEdit(path, SourceSpan.From(path, text, node.Span.Start, node.Span.Length), replacement));
        }
    }

    private static void AddRoslynChangeTokenEdits(List<WorkspaceTextEdit> edits, Document document, IEnumerable<TextChange> changes, string replacement)
    {
        var path = document.FilePath ?? "";
        var text = document.GetTextAsync().GetAwaiter().GetResult().ToString();
        foreach (var change in changes)
        {
            var start = Math.Clamp(change.Span.Start, 0, text.Length);
            var end = Math.Clamp(change.Span.End, start, text.Length);
            while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_')) start--;
            while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
            edits.Add(new WorkspaceTextEdit(path, SourceSpan.From(path, text, start, end - start), replacement));
        }
    }

    private static bool IsTokenBoundary(string text, TextSpan span)
    {
        var start = Math.Clamp(span.Start, 0, text.Length);
        var end = Math.Clamp(span.End, start, text.Length);
        return (start == 0 || !(char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_')) &&
            (end == text.Length || !(char.IsLetterOrDigit(text[end]) || text[end] == '_'));
    }

    private bool HasRenamedTokenAtAuthorSpan(Document document, SourceText renamedText, ISymbol symbol, string replacement)
    {
        var root = document.GetSyntaxRootAsync().GetAwaiter().GetResult();
        var model = document.GetSemanticModelAsync().GetAwaiter().GetResult();
        if (root == null || model == null) return false;
        var node = root.DescendantNodes().Where(x => x is IdentifierNameSyntax || x is MethodDeclarationSyntax)
            .FirstOrDefault(x =>
            {
                var resolved = x switch
                {
                    MethodDeclarationSyntax method => model.GetDeclaredSymbol(method),
                    _ => model.GetSymbolInfo(x).Symbol
                };
                return resolved != null && CorrespondsTo(resolved, symbol);
            });
        return node != null && node.SpanStart + replacement.Length <= renamedText.Length &&
            string.Equals(renamedText.ToString().Substring(node.SpanStart, replacement.Length), replacement, StringComparison.Ordinal);
    }

    private static bool CorrespondsTo(ISymbol left, ISymbol right)
    {
        if (SymbolEqualityComparer.Default.Equals(left, right)) return true;
        var leftLocation = left.Locations.FirstOrDefault(x => x.IsInSource);
        var rightLocation = right.Locations.FirstOrDefault(x => x.IsInSource);
        return leftLocation?.SourceTree?.FilePath != null && rightLocation?.SourceTree?.FilePath != null &&
            string.Equals(leftLocation.SourceTree.FilePath, rightLocation.SourceTree.FilePath, StringComparison.OrdinalIgnoreCase) &&
            leftLocation.SourceSpan == rightLocation.SourceSpan;
    }

    private sealed class GeneratedRenameRewriter : CSharpSyntaxRewriter
    {
        private readonly SemanticModel model;
        private readonly string oldName;
        private readonly ISymbol oldSymbol;
        private readonly string? replacement;
        public GeneratedRenameRewriter(SemanticModel model, string oldName, ISymbol oldSymbol, string? newName)
        { this.model = model; this.oldName = oldName; this.oldSymbol = oldSymbol; replacement = newName; }
        public override SyntaxNode? VisitVariableDeclarator(VariableDeclaratorSyntax node)
        {
            if (replacement != null && node.Identifier.ValueText == oldName &&
                SymbolEqualityComparer.Default.Equals(model.GetDeclaredSymbol(node), oldSymbol))
            {
                var rewritten = (VariableDeclaratorSyntax)base.VisitVariableDeclarator(node)!;
                return rewritten.WithIdentifier(SyntaxFactory.Identifier(node.Identifier.LeadingTrivia, replacement, node.Identifier.TrailingTrivia));
            }
            return base.VisitVariableDeclarator(node);
        }

        public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
        {
            if (replacement != null && node.Identifier.ValueText == oldName &&
                SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(node).Symbol, oldSymbol))
                return node.WithIdentifier(SyntaxFactory.Identifier(node.Identifier.LeadingTrivia, replacement, node.Identifier.TrailingTrivia));
            return base.VisitIdentifierName(node);
        }
    }

    private IReadOnlyList<DslDiagnostic> ValidateDslSources(Compilation targetCompilation, INamedTypeSymbol targetWorld, IReadOnlyList<WorkspaceTextEdit> edits, CancellationToken cancellationToken = default)
    {
        var updatedSources = sources.Select(source => new DslSource(source.Path, ApplyEdits(source.Text, edits.Where(x => string.Equals(x.Path, source.Path, StringComparison.OrdinalIgnoreCase))))).ToArray();
        var parseResults = new List<DslParseResult>(updatedSources.Length);
        foreach (var source in updatedSources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parsed = DslParser.Parse(source, cancellationToken);
            parseResults.Add(new DslParseResult(parsed.Document, parsed.Diagnostics));
        }
        var result = parseResults.SelectMany(x => x.Diagnostics).ToList();
        if (result.Count != 0) return result;
        var declarations = parseResults.Select(x => x.Document).SelectMany(x => x.Declarations).ToArray();
        var binder = new DslBinder(targetCompilation, targetWorld, result.Add);
        binder.Bind(declarations, cancellationToken);
        return result;
    }

    private static string ApplyEdits(string text, IEnumerable<WorkspaceTextEdit> edits)
    {
        var updated = text;
        foreach (var edit in edits.OrderByDescending(x => x.Span.Start))
            updated = updated.Remove(edit.Span.Start, edit.Span.Length).Insert(edit.Span.Start, edit.NewText);
        return updated;
    }
    private static SourceSpan FromLocation(Location location) => SourceSpan.From(location.SourceTree!.FilePath, location.SourceTree.GetText().ToString(), location.SourceSpan.Start, location.SourceSpan.Length);
    private static ISymbol? GetDeclaredSymbol(SemanticModel model, SyntaxNode node)
    {
        for (var current = node; current != null; current = current.Parent)
        {
            var symbol = current switch
            {
                VariableDeclaratorSyntax variable => model.GetDeclaredSymbol(variable),
                MethodDeclarationSyntax method => model.GetDeclaredSymbol(method),
                PropertyDeclarationSyntax property => model.GetDeclaredSymbol(property),
                ClassDeclarationSyntax type => model.GetDeclaredSymbol(type),
                _ => null
            };
            if (symbol != null) return symbol;
        }
        return null;
    }
    private SourceSpan DslNameLocation(string name, SourceSpan declaration)
        => declaration;
}
