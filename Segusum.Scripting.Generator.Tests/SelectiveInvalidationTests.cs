using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Segusum.Scripting.Core;
using Segusum.Scripting.Tooling;

namespace Segusum.Scripting.Generator.Tests;

public sealed class SelectiveInvalidationTests
{
    [Fact]
    public void DiskChangesCoalesceAndUpdateOnlyChangedFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "segusum-disk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var a = Path.Combine(root, "A.seg");
            var b = Path.Combine(root, "B.seg");
            var c = Path.Combine(root, "C.seg");
            File.WriteAllText(a, "old A");
            File.WriteAllText(b, "old B");
            var before = new Dictionary<string, DslSource>(StringComparer.OrdinalIgnoreCase)
            {
                [a] = new(a, "old A"), [b] = new(b, "old B")
            };
            var changes = new DslDiskChanges();
            changes.Add(a);
            changes.Add(a);
            changes.Add(Path.Combine(root, "obj", "ignored.cs"));
            Assert.Single(changes.DslPaths);
            Assert.False(changes.RequiresProjectReload);
            Assert.Empty(changes.ReadDsl(before).ChangedPaths);

            File.WriteAllText(a, "new A");
            File.WriteAllText(c, "new C");
            changes.Add(c);
            var result = changes.ReadDsl(before);
            Assert.Equal(2, result.ChangedPaths.Count);
            Assert.Same(before[b], result.Sources[b]);
            Assert.Equal("new A", result.Sources[a].Text);
            Assert.Equal("new C", result.Sources[c].Text);
            Assert.Equal("old A", before[a].Text);
            changes.Clear();
            File.Delete(c);
            changes.Add(c);
            var afterDelete = changes.ReadDsl(result.Sources);
            Assert.Single(afterDelete.ChangedPaths);
            Assert.False(afterDelete.Sources.ContainsKey(c));
            Assert.True(result.Sources.ContainsKey(c));

            changes.Add(Path.Combine(root, "Directory.Build.props"));
            Assert.True(changes.RequiresProjectReload);
            changes.Clear();
            Assert.False(changes.RequiresProjectReload);
            Assert.Empty(changes.DslPaths);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SavedOverlayReusesAstAndEffectiveSnapshot()
    {
        var file = Path.Combine(Path.GetTempPath(), "saved.seg");
        var old = new DslSource(file, "world game\nstate a: int = 1\n");
        var updated = new DslSource(file, "world game\nstate a: int = 2\n");
        var cache = new DslParseCache();
        var store = new DslOpenDocumentStore();
        cache.Get(old, false, out _);
        store.Open(file, 1, updated.Text);
        var dirty = store.Capture(new[] { old });
        var parsed = cache.Get(updated, true, out var reused);
        Assert.False(reused);
        var saved = store.Capture(new[] { updated });
        Assert.Empty(saved.OverlayPaths);
        Assert.True(DslOpenDocumentStore.SameEffectiveSources(dirty, saved));
        Assert.Same(parsed.Document, cache.Get(updated, false, out reused).Document);
        Assert.True(reused);
        store.Close(file);
        Assert.True(DslOpenDocumentStore.SameEffectiveSources(saved, store.Capture(new[] { updated })));
        Assert.False(DslOpenDocumentStore.SameEffectiveSources(saved, store.Capture(new[] { old })));
        Assert.Equal(2, cache.Stats.ParsedFiles);
        cache.Remove(file);
        cache.Get(updated, false, out reused);
        Assert.False(reused);
    }
}
