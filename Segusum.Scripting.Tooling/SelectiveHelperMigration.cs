using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Segusum.Scripting.Core;

namespace Segusum.Scripting.Tooling;

public sealed record SelectiveHelperMigrationOutput(string SegText, IReadOnlyDictionary<string,string> RemainingCSharp,
    IReadOnlyList<string> Migrated, IReadOnlyList<string> Retained, IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0 && Migrated.Count != 0;
}

public static partial class CSharpToSegTranspiler
{
    // This is a conservative selection layer over the existing statement
    // emitter and verifier. It introduces no language or runtime semantics.
    public static SelectiveHelperMigrationOutput MigratePrivateHelpers(DslSource functionsSource,
        IReadOnlyList<DslSource> sources, string className = "World")
    {
        SelectiveHelperMigrationOutput Fail(string reason) => new(functionsSource.Text,
            new Dictionary<string,string>(), Array.Empty<string>(), Array.Empty<string>(),
            new[] { new MigrationDiagnostic(MigrationUnitStatus.Unsupported, functionsSource.Path, 1, reason) });
        var parsed = DslParser.Parse(functionsSource);
        if (parsed.Diagnostics.Count != 0 || parsed.Document.WorldId == null ||
            parsed.Document.Declarations.Any(d => d is not FunctionDeclaration))
            return Fail("Expected a valid SEG functions file.");
        if (sources.Count == 0 || sources.Select(s => Path.GetFileName(s.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != sources.Count)
            return Fail("Expected distinct C# input files.");
        var trees = sources.Select(s => CSharpSyntaxTree.ParseText(s.Text, path: s.Path)).ToArray();
        if (trees.Any(t => t.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)))
            return Fail("C# input has syntax errors.");
        var methods = trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Parent is ClassDeclarationSyntax c && c.Identifier.ValueText == className)).ToArray();
        string Key(string name) => DslNames.Camel(name).ToUpperInvariant();
        var counts = methods.GroupBy(m => Key(m.Identifier.ValueText)).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var occupied = parsed.Document.Declarations.OfType<FunctionDeclaration>().Select(f => Key(f.Name)).ToHashSet(StringComparer.Ordinal);
        var migrated = new List<string>();
        var retained = new List<string>();
        var remaining = new Dictionary<string,string>(StringComparer.Ordinal);
        var appended = new List<FunctionDeclaration>();
        var newline = functionsSource.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var seg = new StringBuilder(functionsSource.Text);
        bool Comment(SyntaxTrivia t) => IsComment(t) || t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) ||
            t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia);
        string CommentText(SyntaxTrivia t) => t.ToFullString().Replace("\r\n", "\n");
        IEnumerable<SyntaxTrivia> InteriorComments(MethodDeclarationSyntax m) => m.DescendantTrivia(descendIntoTrivia: false)
            .Where(t => Comment(t) && t.SpanStart >= m.SpanStart && t.Span.End <= m.Span.End);
        IEnumerable<string> Comments(SyntaxNode n) => n.DescendantTrivia(descendIntoTrivia: false).Where(Comment).Select(CommentText);
        var movedComments = new List<string>();
        var allResidualComments = new List<string>();
        foreach (var (source, tree) in sources.Zip(trees, (s,t) => (s,t)))
        {
            var root = tree.GetRoot();
            if (root.ContainsDirectives) return Fail("Preprocessor directives require an explicit migration policy: " + source.Path);
            var remove = new List<MethodDeclarationSyntax>();
            foreach (var method in methods.Where(m => m.SyntaxTree == tree))
            {
                var name = method.Identifier.ValueText;
                string? reason = null;
                if (method.Body == null || method.AttributeLists.Count != 0 || method.TypeParameterList != null ||
                    method.Modifiers.Any(m => !m.IsKind(SyntaxKind.PrivateKeyword)) ||
                    method.ParameterList.Parameters.Any(p => p.Modifiers.Count != 0 || p.Default != null || p.AttributeLists.Count != 0))
                    reason = "non-private, static, special or non-block signature";
                else if (counts[Key(name)] != 1 || occupied.Contains(Key(name)))
                    reason = "duplicate or normalized name collision";
                else if (method.Body.DescendantNodes().Any(n => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or UsingStatementSyntax ||
                    n is ArgumentSyntax a && a.RefKindKeyword.RawKind != 0))
                    reason = "lambda, cycle, using, local function or by-reference argument";
                else if (method.DescendantTrivia(descendIntoTrivia: false).Any(t =>
                    t.SpanStart >= method.SpanStart && t.Span.End <= method.Span.End &&
                    (t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))))
                    reason = "structured documentation";
                if (reason != null) { retained.Add(name + ": " + reason); continue; }

                var diagnostics = new List<MigrationDiagnostic>();
                var candidate = new StringBuilder().Append("world ").AppendLine(parsed.Document.WorldId);
                try
                {
                    AppendFunctionHeader(candidate, method, diagnostics);
                    candidate.AppendLine(":");
                    // Preserve interior comments exactly once without taking
                    // ownership of adjacent declarations' exterior trivia.
                    var comments = InteriorComments(method).ToArray();
                    foreach (var trivia in comments)
                    {
                        candidate.Append("    ").Append(trivia.ToFullString());
                        if (!trivia.ToFullString().EndsWith("\n", StringComparison.Ordinal)) candidate.AppendLine();
                    }
                    EmitStatements(method.Body!.Statements, candidate, diagnostics, 1, false, false);
                    candidate.AppendLine("end");
                    var generated = candidate.ToString();
                    VerifyIsolated(source.Path, method, generated, diagnostics, false);
                    var check = DslParser.Parse(new DslSource(source.Path + ".helper.seg", generated));
                    if (diagnostics.Count != 0 || check.Diagnostics.Count != 0 ||
                        check.Document.Declarations.Count != 1 || check.Document.Declarations[0] is not FunctionDeclaration function ||
                        function.Name != name)
                    {
                        retained.Add(name + ": " + (diagnostics.FirstOrDefault()?.Reason ?? check.Diagnostics.FirstOrDefault()?.Message ?? "not exactly one verified def"));
                        continue;
                    }
                    var bodyText = generated.Substring(generated.IndexOf('\n') + 1);
                    var emitted = SyntaxFactory.ParseTokens(bodyText)
                        .SelectMany(t => t.LeadingTrivia.Concat(t.TrailingTrivia)).Where(Comment).Select(CommentText);
                    if (!comments.Select(CommentText).OrderBy(x => x, StringComparer.Ordinal)
                        .SequenceEqual(emitted.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal))
                    { retained.Add(name + ": comment preservation not certified"); continue; }

                    seg.Append(newline).Append(bodyText.Replace("\r\n", "\n").Replace("\n", newline));
                    appended.Add(function);
                    movedComments.AddRange(comments.Select(CommentText));
                    occupied.Add(Key(name));
                    remove.Add(method);
                    migrated.Add(name);
                }
                catch (InvalidOperationException ex) { retained.Add(name + ": " + ex.Message); }
            }
            var residual = new StringBuilder(source.Text);
            foreach (var method in remove.OrderByDescending(m => m.SpanStart))
                residual.Remove(method.SpanStart, method.Span.Length);
            var residualText = residual.ToString();
            var residualTree = CSharpSyntaxTree.ParseText(residualText, path: source.Path);
            var expected = root.RemoveNodes(remove, SyntaxRemoveOptions.KeepNoTrivia);
            if (residualTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) ||
                expected == null || !SyntaxFactory.AreEquivalent(expected, residualTree.GetRoot()))
                return Fail("Residual C# member equivalence failed: " + source.Path);
            allResidualComments.AddRange(Comments(residualTree.GetRoot()));
            remaining.Add(Path.GetFileName(source.Path), residualText);
        }
        var originalComments = trees.SelectMany(t => Comments(t.GetRoot())).OrderBy(x => x, StringComparer.Ordinal);
        if (!originalComments.SequenceEqual(allResidualComments.Concat(movedComments).OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal))
            return Fail("C# and SEG comment ownership audit failed.");
        var output = seg.ToString();
        var roundTrip = DslParser.Parse(new DslSource(functionsSource.Path, output));
        if (roundTrip.Diagnostics.Count != 0 ||
            !parsed.Document.Declarations.Concat(appended).Select(SegDocumentMerger.Canonical)
                .SequenceEqual(roundTrip.Document.Declarations.Select(SegDocumentMerger.Canonical), StringComparer.Ordinal))
            return Fail("Combined functions file failed AST round-trip.");
        if (migrated.Count == 0) return Fail("No private helpers could be certified.");
        return new(output, remaining, migrated, retained, Array.Empty<MigrationDiagnostic>());
    }
}
