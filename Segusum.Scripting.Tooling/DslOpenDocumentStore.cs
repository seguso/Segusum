using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Segusum.Scripting.Core;

namespace Segusum.Scripting.Tooling;

/// <summary>Versioned, full-text editor buffers. The caller serializes mutations
/// and semantic queries. Disk sources are never modified by an editor change.</summary>
public sealed class DslOpenDocumentStore
{
    public sealed record Document(string Path, int Version, string Text);
    public sealed record SourceSnapshot(IReadOnlyList<DslSource> Sources, IReadOnlySet<string> OverlayPaths);
    private readonly Dictionary<string, Document> documents = new(StringComparer.OrdinalIgnoreCase);
    public long Revision { get; private set; }

    public Document? Get(string path) => documents.GetValueOrDefault(Path.GetFullPath(path));

    public IReadOnlyDictionary<string, int> CaptureVersions() =>
        documents.ToDictionary(pair => pair.Key, pair => pair.Value.Version, StringComparer.OrdinalIgnoreCase);

    public void Open(string path, int version, string text)
    {
        path = Path.GetFullPath(path);
        if (documents.TryGetValue(path, out var existing) && existing.Version >= version) return;
        documents[path] = new Document(path, version, text);
        Revision++;
    }

    public bool Change(string path, int version, string text)
    {
        path = Path.GetFullPath(path);
        if (!documents.TryGetValue(path, out var existing) || version <= existing.Version) return false;
        documents[path] = existing with { Version = version, Text = text };
        if (!string.Equals(existing.Text, text, StringComparison.Ordinal)) Revision++;
        return true;
    }

    public void Close(string path)
    {
        if (documents.Remove(Path.GetFullPath(path))) Revision++;
    }

    public static bool SameEffectiveSources(SourceSnapshot left, SourceSnapshot right)
    {
        if (left.Sources.Count != right.Sources.Count) return false;
        for (int i = 0; i < left.Sources.Count; i++)
        {
            var a = left.Sources[i];
            var b = right.Sources[i];
            if (!string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(a.Text, b.Text, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    public SourceSnapshot Capture(IEnumerable<DslSource> diskSources)
    {
        var effective = diskSources.ToDictionary(x => Path.GetFullPath(x.Path), StringComparer.OrdinalIgnoreCase);
        var dirty = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var document in documents.Values)
        {
            if (effective.TryGetValue(document.Path, out var disk) &&
                string.Equals(disk.Text, document.Text, StringComparison.Ordinal)) continue;
            effective[document.Path] = new DslSource(disk?.Path ?? document.Path, document.Text);
            dirty.Add(document.Path);
        }
        return new SourceSnapshot(effective.Values.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray(), dirty);
    }
}
