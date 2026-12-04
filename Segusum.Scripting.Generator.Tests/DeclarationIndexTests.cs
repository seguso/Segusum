using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Segusum.Scripting.Core;
using Segusum.Scripting.Tooling;

namespace Segusum.Scripting.Generator.Tests;

public sealed class DeclarationIndexTests
{
    private static CSharpCompilation CompilationWith(string members)
    {
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
            .Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path))
            .Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(Seg.WorldBase).Assembly.Location));
        var tree = CSharpSyntaxTree.ParseText(
            "using Seg; namespace Demo { public partial class Pinco : WorldBase { public Pinco() : base(\"en\") { } " + members + " } }", path: "World.cs");
        return CSharpCompilation.Create("DeclarationIndexTest", new[] { tree }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static DslDeclarationIndex Index(CSharpCompilation compilation, params DslSource[] sources)
    {
        var cache = new DslParseCache();
        var parsed = sources.Select(source => (source, cache.Get(source, false, out _))).ToArray();
        foreach (var (_, result) in parsed) Assert.Empty(result.Diagnostics);
        return new DslDeclarationIndex(compilation, compilation.GetTypeByMetadataName("Demo.Pinco")!, parsed);
    }

    [Fact]
    public void IndexResolvesUniqueCallsAcrossFilesWithoutSemanticWorkspace()
    {
        var compilation = CompilationWith("public void native(int value) { } public void target(int value) { }");
        var definitions = new DslSource("Definitions.seg", "world game\n\ndef target value: int:\nend\n");
        var caller = new DslSource("Caller.seg", "world game\ndef caller:\n    target 1\n    target ()\n    native 1\n    native ()\nend\n");
        var index = Index(compilation, definitions, caller);
        // DSL functions take precedence over a C# method of the same name.
        var valid = index.TryGetDefinition(caller.Path, 3, 5);
        var invalid = index.TryGetDefinition(caller.Path, 4, 5);
        Assert.NotNull(valid);
        Assert.NotNull(invalid);
        Assert.Equal(definitions.Path, valid!.Location.Path);
        Assert.Equal(3, valid.Location.Span.Line);
        Assert.Equal(5, valid.Location.Span.Column);
        Assert.Equal(valid.Location, invalid!.Location);
        Assert.Equal(valid.Location, index.TryGetDefinition(definitions.Path, 3, 5)?.Location);
        var native = index.TryGetDefinition(caller.Path, 5, 5);
        Assert.NotNull(native);
        Assert.Equal("World.cs", native!.Location.Path);
        Assert.Equal(native.Location, index.TryGetDefinition(caller.Path, 6, 5)?.Location);

        // A new snapshot uses the current declaration and caller positions.
        var movedDefinitions = new DslSource(definitions.Path, "\n\n" + definitions.Text);
        var movedCaller = new DslSource(caller.Path, "\n" + caller.Text);
        var moved = Index(compilation, movedDefinitions, movedCaller);
        Assert.Equal(5, moved.TryGetDefinition(caller.Path, 4, 5)?.Location.Span.Line);
    }

    [Fact]
    public void IndexDeclinesOverloadsAndNonCallTokens()
    {
        var compilation = CompilationWith(
            "public void target(int value) { } public void overloaded(int value) { } public void overloaded(string value) { }");
        var caller = new DslSource("Caller.seg",
            "world game\ndef caller:\n    overloaded 1\n    overloaded ()\n    // target ()\n    nar: target ()\n    this.target 1\nend\n");
        var index = Index(compilation, caller);
        Assert.Null(index.TryGetDefinition(caller.Path, 3, 5));
        Assert.Null(index.TryGetDefinition(caller.Path, 4, 5));
        Assert.Null(index.TryGetDefinition(caller.Path, 5, 8));
        Assert.Null(index.TryGetDefinition(caller.Path, 6, 10));
        Assert.Null(index.TryGetDefinition(caller.Path, 7, 10));

        // The regular binder still resolves valid overloads; it must not
        // choose an arbitrary declaration when neither overload accepts a call.
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.Pinco")!, new[] { caller });
        var definition = workspace.GetDefinition(caller.Path, 3, 5);
        Assert.NotNull(definition);
        var method = Assert.IsAssignableFrom<IMethodSymbol>(definition!.CSharpSymbol);
        Assert.Equal(SpecialType.System_Int32, method.Parameters[0].Type.SpecialType);
        Assert.Null(workspace.GetDefinition(caller.Path, 4, 5));
    }

    [Fact]
    public void IndexDeclinesDuplicateNormalizedDslFunctions()
    {
        var compilation = CompilationWith("");
        var source = new DslSource("Duplicate.seg", "world game\ndef test-name:\nend\ndef testName:\nend\ndef caller:\n    testName ()\nend\n");
        var index = Index(compilation, source);
        Assert.Null(index.TryGetDefinition(source.Path, 7, 5));
    }
}
