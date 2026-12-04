using System.Diagnostics;
using Microsoft.CodeAnalysis;
using Segusum.Scripting.Core;
using Segusum.Scripting.Tooling;

internal sealed partial class ToolingHost
{
    private readonly DslOpenDocumentStore openDocuments = new();
    private bool lspDiskInvalidated;
    private sealed class LspSnapshot
    {
        public required long Revision { get; init; }
        public required INamedTypeSymbol Target { get; init; }
        public required DslOpenDocumentStore.SourceSnapshot Texts { get; init; }
        public DslDeclarationIndex? Navigation { get; set; }
        public DslSemanticWorkspace? Semantic { get; set; }
    }
    private LspSnapshot? lspSnapshot;

    internal async Task LspInitializeAsync(string? project, CancellationToken ct)
    {
        await InitializeAsync(project, ct);
        lspDiskInvalidated = false;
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
    internal int? LspDocumentVersion(string path) => openDocuments.Get(path)?.Version;
    internal void LspInvalidateDisk() => lspDiskInvalidated = true;

    internal object LspEditRange(string path, int start, int length)
    {
        var normalized = NormalizePath(path);
        var open = openDocuments.Get(normalized);
        var sourceText = open != null ? Microsoft.CodeAnalysis.Text.SourceText.From(open.Text) :
            sourcesByPath.TryGetValue(normalized, out var source) ? Microsoft.CodeAnalysis.Text.SourceText.From(source.Text) :
            context?.Compilation.SyntaxTrees.FirstOrDefault(tree => string.Equals(tree.FilePath, path, StringComparison.OrdinalIgnoreCase))?.GetText();
        if (sourceText == null || start < 0 || length < 0 || start > sourceText.Length - length)
            throw new InvalidOperationException("Rename edit does not match the current source snapshot: " + path);
        var span = sourceText.Lines.GetLinePositionSpan(new Microsoft.CodeAnalysis.Text.TextSpan(start, length));
        return LspServer.Range(span.Start.Line, span.Start.Character, span.End.Line, span.End.Character);
    }

    internal async Task<object?> LspQueryAsync(string method, string path, int line, int column, string? newName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (lspDiskInvalidated)
        {
            await InitializeAsync(projectPath, ct);
            lspDiskInvalidated = false;
        }
        path = NormalizePath(path);
        var open = openDocuments.Get(path);
        if (path.EndsWith(".seg", StringComparison.OrdinalIgnoreCase) &&
            (!OwnsDslDocument(path) || (open == null && !sourcesByPath.ContainsKey(path))))
            return null;
        var parameters = new HostParams(Path: path, Line: line, Column: column, NewName: newName,
            Text: open?.Text, UseDocumentStore: true);
        return await ExecuteAsync(new HostRequest(0, method, parameters), ct, Stopwatch.GetTimestamp());
    }

    private LspSnapshot GetLspSnapshot(HostParams p, CancellationToken ct)
    {
        if (context == null) throw new InvalidOperationException("Host is not initialized.");
        ct.ThrowIfCancellationRequested();
        var target = FindWorld(context.Compilation, p) ?? world ??
            throw new InvalidOperationException("No target World was found.");
        if (lspSnapshot != null && lspSnapshot.Revision == openDocuments.Revision &&
            SymbolEqualityComparer.Default.Equals(lspSnapshot.Target, target)) return lspSnapshot;

        var captured = openDocuments.Capture(sources);
        var worldId = worldsById.FirstOrDefault(pair => SymbolEqualityComparer.Default.Equals(pair.Value, target)).Key;
        // Match the compiler's per-world declaration scope, including unsaved
        // changes to world directives and newly opened files.
        var selected = captured.Sources.Where(source =>
            string.Equals(ExtractWorldId(source.Text), worldId, StringComparison.Ordinal)).ToArray();
        lspSnapshot = new LspSnapshot
        {
            Revision = openDocuments.Revision,
            Target = target,
            Texts = new DslOpenDocumentStore.SourceSnapshot(selected, captured.OverlayPaths)
        };
        return lspSnapshot;
    }

    private DslSemanticWorkspace GetLspWorkspace(HostParams p, CancellationToken ct)
    {
        var snapshot = GetLspSnapshot(p, ct);
        return snapshot.Semantic ??= new DslSemanticWorkspace(context!, snapshot.Target, snapshot.Texts.Sources,
            parseCache, null, ct, snapshot.Texts.OverlayPaths);
    }

    private SemanticDefinition? GetLspIndexedDefinition(HostParams p, CancellationToken ct)
    {
        if (p.Path == null || !p.Path.EndsWith(".seg", StringComparison.OrdinalIgnoreCase)) return null;
        var snapshot = GetLspSnapshot(p, ct);
        if (snapshot.Navigation == null)
        {
            var timer = Stopwatch.StartNew();
            var parsed = snapshot.Texts.Sources.Select(source =>
                (source, parseCache.Get(source, snapshot.Texts.OverlayPaths.Contains(NormalizePath(source.Path)), out _, ct))).ToArray();
            snapshot.Navigation = new DslDeclarationIndex(context!.Compilation, snapshot.Target, parsed, context.SemanticIndexes);
            Console.Error.WriteLine($"definitionIndex lsp buildMs={timer.Elapsed.TotalMilliseconds:0.0} sources={parsed.Length} overlays={snapshot.Texts.OverlayPaths.Count}");
        }
        return snapshot.Navigation.TryGetDefinition(p.Path, p.Line ?? 1, p.Column ?? 1, ct);
    }
}
