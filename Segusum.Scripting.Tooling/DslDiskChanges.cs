using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Segusum.Scripting.Core;

namespace Segusum.Scripting.Tooling;

/// <summary>Coalesces author-file notifications until the next semantic query.
/// The caller serializes access; read failures do not commit a partial inventory.</summary>
public sealed class DslDiskChanges
{
    private readonly HashSet<string> dslPaths = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyCollection<string> DslPaths => dslPaths;
    public bool RequiresProjectReload { get; private set; }

    public static bool IsWatchedFile(string path)
    {
        var ext = Path.GetExtension(path);
        return new[] { ".seg", ".cs", ".csproj", ".props", ".targets", ".sln", ".slnx" }
            .Contains(ext, StringComparer.OrdinalIgnoreCase) ||
            new[] { "global.json", "NuGet.Config", "packages.lock.json" }
            .Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
    }

    public void Add(string path)
    {
        if (!IsWatchedFile(path)) return;
        if (path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(part =>
            new[] { "bin", "obj", "node_modules", ".git" }.Contains(part, StringComparer.OrdinalIgnoreCase))) return;
        if (path.EndsWith(".seg", StringComparison.OrdinalIgnoreCase))
            dslPaths.Add(Path.GetFullPath(path));
        else
            RequiresProjectReload = true;
    }

    public sealed record RefreshResult(Dictionary<string, DslSource> Sources, IReadOnlyList<string> ChangedPaths);

    public RefreshResult ReadDsl(IReadOnlyDictionary<string, DslSource> current, CancellationToken ct = default)
    {
        var next = current.ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        var changed = new List<string>();
        foreach (var path in dslPaths.OrderBy(x => x, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            string? text;
            try { text = File.ReadAllText(path); }
            catch (FileNotFoundException) { text = null; }
            catch (DirectoryNotFoundException) { text = null; }
            if (text == null)
            {
                if (next.Remove(path)) changed.Add(path);
                continue;
            }
            if (next.TryGetValue(path, out var existing) &&
                string.Equals(existing.Text, text, StringComparison.Ordinal)) continue;
            next[path] = new DslSource(existing?.Path ?? path, text);
            changed.Add(path);
        }
        ct.ThrowIfCancellationRequested();
        return new RefreshResult(next, changed);
    }

    public void Clear()
    {
        dslPaths.Clear();
        RequiresProjectReload = false;
    }
}
