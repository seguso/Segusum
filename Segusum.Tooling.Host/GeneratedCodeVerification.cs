using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Segusum.Scripting.Core;
using Segusum.Scripting.Generator;
using Segusum.Scripting.Semantics;

namespace Segusum.Scripting.Tooling;

// Only the offline command uses this verifier. Run the actual source
// generator twice on the same author C# compilation, replacing only SEG
// additional texts. No generated source is written into the game.
internal static class GeneratedCodeVerification
{
    internal sealed record FileResult(string HintName, bool Equal, string? FirstDifference,
        int LegacyCharacters, int CurrentCharacters);
    internal sealed record Result(bool Passed, FileResult[] Files, string[] LegacyGeneratorErrors,
        string[] CurrentGeneratorErrors, string[] LegacyCompilationErrors, string[] CurrentCompilationErrors,
        string? ArtifactsDirectory);

    private sealed class Source(DslSource source) : AdditionalText
    {
        public override string Path => source.Path;
        public override SourceText GetText(CancellationToken cancellationToken = default)
            => SourceText.From(source.Text, Encoding.UTF8);
    }

    private sealed record Emission(Dictionary<string, string> Files, string[] GeneratorErrors, string[] CompilationErrors);

    private static Emission Emit(CSharpCompilation compilation, IReadOnlyList<DslSource> sources, bool legacy)
    {
        var generator = legacy ? SegusumGenerator.CreateLegacyVerificationGenerator() : new SegusumGenerator();
        var options = compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions ?? CSharpParseOptions.Default;
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new[] { generator.AsSourceGenerator() },
            additionalTexts: sources.Select(s => (AdditionalText)new Source(s)).ToImmutableArray(),
            parseOptions: options);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var diagnostics);
        var run = driver.GetRunResult();
        var files = run.Results.SelectMany(r => r.GeneratedSources)
            .ToDictionary(s => s.HintName, s => s.SourceText.ToString(), StringComparer.Ordinal);
        return new(files, diagnostics.Concat(run.Diagnostics)
            .Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).Distinct().ToArray(),
            updated.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToArray());
    }

    // Strip only expression grouping nodes AFTER parsing C#. This retains
    // the actual binary/operator tree (a*(b+c) != a*b+c). Ignore trivia,
    // including the relocated #line directives, not string/token values.
    private sealed class GroupingRewriter : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitParenthesizedExpression(ParenthesizedExpressionSyntax node)
            => Visit(node.Expression);
    }

    private static SyntaxNode Normalize(string source, CSharpParseOptions options) =>
        new GroupingRewriter().Visit(CSharpSyntaxTree.ParseText(source, options).GetRoot())!;

    private static string? Difference(SyntaxNodeOrToken a, SyntaxNodeOrToken b, string path)
    {
        if (a.RawKind != b.RawKind || a.IsNode != b.IsNode)
            return $"{path}: {a.Kind()} != {b.Kind()}";
        if (a.IsToken)
            return a.AsToken().Text == b.AsToken().Text ? null :
                $"{path}: '{a.AsToken().Text}' != '{b.AsToken().Text}'";
        var ac = a.ChildNodesAndTokens(); var bc = b.ChildNodesAndTokens();
        for (int i = 0; i < Math.Min(ac.Count, bc.Count); i++)
        {
            var diff = Difference(ac[i], bc[i], path + "/" + ac[i].Kind() + "[" + i + "]");
            if (diff != null) return diff;
        }
        return ac.Count == bc.Count ? null : $"{path}: child count {ac.Count} != {bc.Count}";
    }

    public static Result Compare(Compilation workspaceCompilation, IReadOnlyList<DslSource> before,
        IReadOnlyList<DslSource> after, string reportPath)
    {
        var compilation = (CSharpCompilation)workspaceCompilation.RemoveSyntaxTrees(
            workspaceCompilation.SyntaxTrees.Where(SegusumGeneratedSource.IsGenerated).ToArray());
        var options = compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions ?? CSharpParseOptions.Default;
        var old = Emit(compilation, before, true);
        var current = Emit(compilation, after, false);
        var results = new List<FileResult>();
        foreach (var name in old.Files.Keys.Union(current.Files.Keys).OrderBy(n => n, StringComparer.Ordinal))
        {
            old.Files.TryGetValue(name, out var a);
            current.Files.TryGetValue(name, out var b);
            string? diff;
            if (a == null || b == null) diff = "Missing generated file on one side.";
            else diff = Difference(Normalize(a, options), Normalize(b, options), "CompilationUnit");
            results.Add(new(name, diff == null, diff, a?.Length ?? 0, b?.Length ?? 0));
        }
        bool passed = results.Count > 0 && results.All(x => x.Equal) &&
            old.GeneratorErrors.Length == 0 && current.GeneratorErrors.Length == 0 &&
            old.CompilationErrors.Length == 0 && current.CompilationErrors.Length == 0;
        string? artifacts = null;
        if (!passed)
        {
            artifacts = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(reportPath))!,
                Path.GetFileNameWithoutExtension(reportPath) + "-generated-csharp");
            foreach (var (label, emission) in new[] { ("legacy", old), ("current", current) })
            {
                string dir = Path.Combine(artifacts, label);
                Directory.CreateDirectory(dir);
                foreach (var file in emission.Files)
                    File.WriteAllText(Path.Combine(dir, Path.GetFileName(file.Key)), file.Value);
            }
        }
        return new(passed, results.ToArray(), old.GeneratorErrors, current.GeneratorErrors,
            old.CompilationErrors, current.CompilationErrors, artifacts);
    }
}
