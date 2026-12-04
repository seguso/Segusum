using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Segusum.Scripting.Core;
using Segusum.Scripting.Tooling;

internal sealed partial class ToolingHost
{
    private readonly DslOpenDocumentStore openDocuments = new();
    private readonly DslDiskChanges pendingDiskChanges = new();
    private long lspDiskRevision;
    // Generated C# may reflect a previous saved DSL snapshot. Refresh it
    // before cross-language refactoring, not on ordinary DSL navigation.
    private bool generatedCompilationDirty;
    // Snapshot inputs are immutable after publication. The two lazy caches
    // are owned by separate lanes: navigation by the coordinator, binding by
    // the serialized semantic worker. The coordinator drains workers before
    // disposing a project context.
    internal sealed class LspSnapshotCaches
    {
        internal DslDeclarationIndex? Navigation;
        internal DslSemanticWorkspace? Semantic;
    }

    internal sealed record LspSnapshot(long Revision, long DiskRevision,
        INamedTypeSymbol Target, DslOpenDocumentStore.SourceSnapshot Texts,
        MsBuildWorkspaceContext Context, DslParseCache ParseCache, LspSnapshotCaches Caches);

    internal sealed record LspPreparedQuery(string Method, string Path, int Line, int Column,
        string? NewName, string? Text, LspSnapshot Snapshot,
        IReadOnlyDictionary<string, int> Versions, object? FastResult);

    private LspSnapshot? lspSnapshot;
    private readonly SemaphoreSlim lspSemanticLane = new(1, 1);
    internal long LspOpenRevision => openDocuments.Revision;
    internal bool LspHasPendingDiskChanges =>
        pendingDiskChanges.RequiresProjectReload || pendingDiskChanges.DslPaths.Count != 0;

    internal async Task LspInitializeAsync(string? project, CancellationToken ct)
    {
        await InitializeAsync(project, ct);
        pendingDiskChanges.Clear();
        generatedCompilationDirty = false;
        lspDiskRevision++;
    }

    internal bool OwnsDslDocument(string path)
    {
        if (projectPath == null || !path.EndsWith(".seg", StringComparison.OrdinalIgnoreCase)) return false;
        var relative = Path.GetRelativePath(Path.GetDirectoryName(Path.GetFullPath(projectPath))!, Path.GetFullPath(path));
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
        return !relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) || part.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("node_modules", StringComparison.OrdinalIgnoreCase));
    }

    internal void LspOpen(string path, int version, string text)
    {
        if (OwnsDslDocument(path)) openDocuments.Open(path, version, text);
    }
    internal void LspChange(string path, int version, string text)
    {
        if (OwnsDslDocument(path) && !openDocuments.Change(path, version, text))
            Console.Error.WriteLine($"LSP ignored outdated or unopened document version={version} path={path}");
    }
    internal void LspClose(string path) => openDocuments.Close(path);
    internal void LspFileChanged(string path)
    {
        if (path.EndsWith(".seg", StringComparison.OrdinalIgnoreCase))
        {
            if (OwnsDslDocument(path)) pendingDiskChanges.Add(path);
        }
        else pendingDiskChanges.Add(path);
    }

    private async Task RefreshLspDiskAsync(Func<Task> drain, CancellationToken ct)
    {
        if (pendingDiskChanges.RequiresProjectReload)
        {
            await drain();
            ct.ThrowIfCancellationRequested();
            Console.Error.WriteLine("lspInvalidation route=project-reload reason=csharp-or-project");
            await LspInitializeAsync(projectPath, ct);
            return;
        }
        if (pendingDiskChanges.DslPaths.Count == 0) return;

        var timer = Stopwatch.StartNew();
        // Stage reads before replacing the inventory: a sharing violation
        // is not a deletion, and the next request can retry.
        var refresh = pendingDiskChanges.ReadDsl(sourcesByPath, ct);
        if (refresh.ChangedPaths.Count != 0)
        {
            sourcesByPath = refresh.Sources;
            sources = sourcesByPath.Values.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray();
            foreach (var path in refresh.ChangedPaths)
            {
                if (sourcesByPath.TryGetValue(path, out var source))
                    worldIdBySegPath[path] = ExtractWorldId(source.Text);
                else
                {
                    worldIdBySegPath.Remove(path);
                    if (openDocuments.Get(path) == null) parseCache.Remove(path);
                }
            }
            lspDiskRevision++;
            generatedCompilationDirty = true;
        }
        pendingDiskChanges.Clear();
        Console.Error.WriteLine($"lspInvalidation route=dsl-only changed={refresh.ChangedPaths.Count} elapsed={timer.Elapsed.TotalMilliseconds:0.0}ms");
    }

    private async Task RefreshGeneratedCompilationForQueryAsync(string method, string path, int line, int column, Func<Task> drain, CancellationToken ct)
    {
        if (!generatedCompilationDirty) return;
        var isCSharp = path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        var isRefactor = method is "references" or "rename";
        if (!isCSharp && !isRefactor) return;
        // The authoritative target check may bind, and a reload can dispose
        // the context. Neither may race the semantic worker.
        await drain();
        ct.ThrowIfCancellationRequested();
        if (!isCSharp)
        {
            // Only authoritative C# targets require generated C# to be
            // current. DSL-only refactoring uses the current DSL snapshot.
            var p = new HostParams(Path: path, Line: line, Column: column,
                Text: openDocuments.Get(path)?.Text);
            var definition = GetLspWorkspace(GetLspSnapshot(p, ct), ct).GetBoundDefinition(path, line, column);
            if (definition?.DslSymbol != null && definition.CSharpSymbol == null) return;
        }
        Console.Error.WriteLine("lspInvalidation route=project-reload reason=generated-csharp-for-cross-language");
        // If a cancelled/failed reload disposes the old context, ensure the
        // next request retries rather than attempting to use that context.
        if (projectPath != null) pendingDiskChanges.Add(projectPath);
        await LspInitializeAsync(projectPath, ct);
    }

    internal static int? LspDocumentVersion(LspPreparedQuery query, string path) =>
        query.Versions.TryGetValue(NormalizePath(path), out var version) ? version : null;

    internal static object LspEditRange(LspPreparedQuery query, string path, int start, int length)
    {
        var normalized = NormalizePath(path);
        var source = query.Snapshot.Texts.Sources.FirstOrDefault(x =>
            string.Equals(NormalizePath(x.Path), normalized, StringComparison.OrdinalIgnoreCase));
        var sourceText = source != null ? Microsoft.CodeAnalysis.Text.SourceText.From(source.Text) :
            query.Snapshot.Context.Compilation.SyntaxTrees.FirstOrDefault(tree =>
                string.Equals(NormalizePath(tree.FilePath), normalized, StringComparison.OrdinalIgnoreCase))?.GetText();
        if (sourceText == null || start < 0 || length < 0 || start > sourceText.Length - length)
            throw new InvalidOperationException("Rename edit does not match the captured source snapshot: " + path);
        var span = sourceText.Lines.GetLinePositionSpan(new Microsoft.CodeAnalysis.Text.TextSpan(start, length));
        return LspServer.Range(span.Start.Line, span.Start.Character, span.End.Line, span.End.Character);
    }

    // Only the coordinator calls Prepare: all earlier LSP notifications
    // have been applied, and later notifications cannot change these inputs.
    internal async Task<LspPreparedQuery?> PrepareLspQueryAsync(string method, string path, int line, int column,
        string? newName, Func<Task> drain, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await RefreshLspDiskAsync(drain, ct);
        path = NormalizePath(path);
        var open = openDocuments.Get(path);
        if (path.EndsWith(".seg", StringComparison.OrdinalIgnoreCase) &&
            (!OwnsDslDocument(path) || (open == null && !sourcesByPath.ContainsKey(path))))
            return null;
        await RefreshGeneratedCompilationForQueryAsync(method, path, line, column, drain, ct);
        var parameters = new HostParams(Path: path, Line: line, Column: column, NewName: newName,
            Text: open?.Text);
        var snapshot = GetLspSnapshot(parameters, ct);
        object? fastResult = null;
        if (method == "definition")
        {
            var timer = Stopwatch.StartNew();
            var indexed = GetLspIndexedDefinition(snapshot, parameters, ct);
            if (indexed != null)
            {
                fastResult = ToDto(indexed);
                Console.Error.WriteLine($"definition project={projectPath} route=declaration-index semanticBuild=0ms total={timer.Elapsed.TotalMilliseconds:0.0}ms found=True");
            }
        }
        return new LspPreparedQuery(method, path, line, column, newName, open?.Text,
            snapshot, openDocuments.CaptureVersions(), fastResult);
    }

    // Binder/model lazy caches are deliberately serialized. This lane never
    // accesses the mutable host document store, current world or project state.
    internal async Task<object?> ExecuteLspQueryAsync(LspPreparedQuery query, CancellationToken ct)
    {
        var queued = Stopwatch.GetTimestamp();
        await lspSemanticLane.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            var timer = Stopwatch.StartNew();
            Console.Error.WriteLine($"lspSemantic lane=start method={query.Method} queueWaitMs={Stopwatch.GetElapsedTime(queued).TotalMilliseconds:0.0} revision={query.Snapshot.Revision}");
            var workspace = GetLspWorkspace(query.Snapshot, ct);
            ct.ThrowIfCancellationRequested();
            switch (query.Method)
            {
                case "definition":
                {
                    var result = workspace.GetDefinition(query.Path, query.Line, query.Column);
                    Console.Error.WriteLine($"definition route=semantic-fallback total={timer.Elapsed.TotalMilliseconds:0.0}ms found={result != null}");
                    return result == null ? null : ToDto(result);
                }
                case "completion":
                    return workspace.GetCompletions(query.Path, query.Line, query.Column, query.Text)
                        .Select(label => new { label }).ToArray();
                case "references":
                    return (await workspace.FindReferencesAsync(query.Path, query.Line, query.Column, ct)).Select(ToDto).ToArray();
                case "rename":
                {
                    var result = workspace.RenameSymbol(query.Path, query.Line, query.Column, query.NewName ?? "", ct);
                    return new
                    {
                        succeeded = result.Succeeded,
                        edits = result.Edits.Select(x => new { path = x.Path, start = x.Span.Start, length = x.Span.Length, newText = x.NewText }).ToArray(),
                        diagnostics = result.Diagnostics.Select(x => new { id = x.Id, message = x.Message }).ToArray()
                    };
                }
                default: throw new InvalidOperationException("Unknown semantic query: " + query.Method);
            }
        }
        finally
        {
            Console.Error.WriteLine($"lspSemantic lane=end method={query.Method} revision={query.Snapshot.Revision}");
            lspSemanticLane.Release();
        }
    }

    private LspSnapshot GetLspSnapshot(HostParams p, CancellationToken ct)
    {
        if (context == null) throw new InvalidOperationException("Host is not initialized.");
        ct.ThrowIfCancellationRequested();
        var target = FindWorld(context.Compilation, p) ?? world ??
            throw new InvalidOperationException("No target World was found.");
        if (lspSnapshot != null && lspSnapshot.Revision == openDocuments.Revision &&
            lspSnapshot.DiskRevision == lspDiskRevision &&
            SymbolEqualityComparer.Default.Equals(lspSnapshot.Target, target)) return lspSnapshot;

        var captured = openDocuments.Capture(sources);
        var worldId = worldsById.FirstOrDefault(pair => SymbolEqualityComparer.Default.Equals(pair.Value, target)).Key;
        // Match the compiler's per-world declaration scope, including unsaved
        // changes to world directives and newly opened files.
        var selected = captured.Sources.Where(source =>
            string.Equals(ExtractWorldId(source.Text), worldId, StringComparison.Ordinal)).ToArray();
        var texts = new DslOpenDocumentStore.SourceSnapshot(selected, captured.OverlayPaths);
        // A save changes disk/overlay status but not the effective text.
        // Keep both the navigation index and binder when nothing changed.
        if (lspSnapshot != null && SymbolEqualityComparer.Default.Equals(lspSnapshot.Target, target) &&
            DslOpenDocumentStore.SameEffectiveSources(lspSnapshot.Texts, texts))
        {
            lspSnapshot = lspSnapshot with { Revision = openDocuments.Revision,
                DiskRevision = lspDiskRevision, Texts = texts };
            Console.Error.WriteLine("lspSnapshot route=reuse-effective-text");
            return lspSnapshot;
        }
        lspSnapshot = new LspSnapshot(openDocuments.Revision, lspDiskRevision, target, texts,
            context, parseCache, new LspSnapshotCaches());
        return lspSnapshot;
    }

    private static DslSemanticWorkspace GetLspWorkspace(LspSnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.Caches.Semantic != null) return snapshot.Caches.Semantic;
        var candidate = new DslSemanticWorkspace(snapshot.Context, snapshot.Target, snapshot.Texts.Sources,
            snapshot.ParseCache, null, ct, snapshot.Texts.OverlayPaths);
        ct.ThrowIfCancellationRequested();
        snapshot.Caches.Semantic = candidate;
        return candidate;
    }

    private static SemanticDefinition? GetLspIndexedDefinition(LspSnapshot snapshot, HostParams p, CancellationToken ct)
    {
        if (p.Path == null || !p.Path.EndsWith(".seg", StringComparison.OrdinalIgnoreCase)) return null;
        if (snapshot.Caches.Navigation == null)
        {
            var timer = Stopwatch.StartNew();
            var parsed = snapshot.Texts.Sources.Select(source =>
                (source, snapshot.ParseCache.Get(source, snapshot.Texts.OverlayPaths.Contains(NormalizePath(source.Path)), out _, ct))).ToArray();
            var candidate = new DslDeclarationIndex(snapshot.Context.Compilation, snapshot.Target, parsed, snapshot.Context.SemanticIndexes);
            ct.ThrowIfCancellationRequested();
            snapshot.Caches.Navigation = candidate;
            Console.Error.WriteLine($"definitionIndex lsp buildMs={timer.Elapsed.TotalMilliseconds:0.0} sources={parsed.Length} overlays={snapshot.Texts.OverlayPaths.Count}");
        }
        return snapshot.Caches.Navigation.TryGetDefinition(p.Path, p.Line ?? 1, p.Column ?? 1, ct);
    }
}
