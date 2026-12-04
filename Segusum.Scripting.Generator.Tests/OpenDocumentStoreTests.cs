using System;
using System.IO;
using System.Linq;
using Segusum.Scripting.Core;
using Segusum.Scripting.Tooling;

namespace Segusum.Scripting.Generator.Tests;

public sealed class OpenDocumentStoreTests
{
    [Fact]
    public void CaptureUsesAllUnsavedBuffersAndIncludesNewFiles()
    {
        var a = Path.Combine(Path.GetTempPath(), "A.seg");
        var b = Path.Combine(Path.GetTempPath(), "B.seg");
        var c = Path.Combine(Path.GetTempPath(), "C.seg");
        var disk = new[] { new DslSource(a, "old A"), new DslSource(b, "old B") };
        var store = new DslOpenDocumentStore();
        store.Open(a, 1, "new A");
        store.Open(b, 5, "new B");
        store.Open(c, 1, "new C");
        var captured = store.Capture(disk);
        Assert.Equal(3, captured.Sources.Count);
        Assert.Equal("new A", captured.Sources.Single(x => x.Path == a).Text);
        Assert.Equal("new B", captured.Sources.Single(x => x.Path == b).Text);
        Assert.Equal("new C", captured.Sources.Single(x => x.Path == c).Text);
        Assert.Equal(3, captured.OverlayPaths.Count);
        Assert.Equal("old A", disk[0].Text);

        store.Change(a, 2, "edited A");
        store.Close(b);
        store.Close(c);
        var next = store.Capture(disk);
        Assert.Equal(2, next.Sources.Count);
        Assert.Equal("edited A", next.Sources.Single(x => x.Path == a).Text);
        Assert.Equal("old B", next.Sources.Single(x => x.Path == b).Text);
        Assert.Single(next.OverlayPaths);
        Assert.Equal("new A", captured.Sources.Single(x => x.Path == a).Text);
    }

    [Fact]
    public void CapturedVersionsDoNotChangeWithLiveStore()
    {
        var path = Path.Combine(Path.GetTempPath(), "Captured.seg");
        var store = new DslOpenDocumentStore();
        store.Open(path, 1, "original");
        var versions = store.CaptureVersions();
        store.Change(path, 2, "edited");
        Assert.Equal(1, versions[path]);
        Assert.Equal(2, store.CaptureVersions()[path]);
        store.Close(path);
        Assert.Equal(1, versions[path]);
        Assert.Empty(store.CaptureVersions());
    }

    [Fact]
    public void VersionsAreMonotonicAndEqualTextDoesNotInvalidateSemanticSnapshot()
    {
        var path = Path.Combine(Path.GetTempPath(), "Versioned.seg");
        var store = new DslOpenDocumentStore();
        store.Open(path, 10, "same");
        long revision = store.Revision;
        Assert.False(store.Change(path, 9, "stale"));
        Assert.False(store.Change(path, 10, "duplicate"));
        Assert.True(store.Change(path, 11, "same"));
        Assert.Equal(revision, store.Revision);
        Assert.Equal(11, store.Get(path)!.Version);
        Assert.Empty(store.Capture(new[] { new DslSource(path, "same") }).OverlayPaths);
        Assert.True(store.Change(path, 12, "edited"));
        Assert.Equal(revision + 1, store.Revision);
        Assert.Equal("edited", store.Get(path)!.Text);
        store.Close(path);
        Assert.False(store.Change(path, 13, "closed"));
        store.Open(path, 1, "reopened");
        Assert.Equal(1, store.Get(path)!.Version);
    }
}
