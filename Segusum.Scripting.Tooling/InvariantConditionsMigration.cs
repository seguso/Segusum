using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Segusum.Scripting.Core;

namespace Segusum.Scripting.Tooling;

public sealed record InvariantMigrationOutput(string SegText, int Helpers, int Comments, int Statements,
    IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

public static partial class CSharpToSegTranspiler
{
    /// <summary>Preview a partial world file consisting solely of the invariant override and parameterless bool helpers.</summary>
    public static InvariantMigrationOutput MigrateInvariantConditions(string path, string source, string worldId, string className = "World")
    {
        var diagnostics = new List<MigrationDiagnostic>();
        InvariantMigrationOutput Fail(string reason, int line = 1)
        {
            diagnostics.Add(new(MigrationUnitStatus.Unsupported, path, line, reason));
            return new("", 0, 0, 0, diagnostics);
        }
        try
        {
            var tree = CSharpSyntaxTree.ParseText(source, path: path);
            var root = tree.GetRoot();
            var classes = root.DescendantNodes().OfType<ClassDeclarationSyntax>().ToArray();
            if (string.IsNullOrWhiteSpace(worldId) || root.ContainsDirectives ||
                tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) ||
                classes.Length != 1 || classes[0].Identifier.ValueText != className ||
                !classes[0].Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)) ||
                root.DescendantNodes().OfType<MemberDeclarationSyntax>().Any(m =>
                    m is not (BaseNamespaceDeclarationSyntax or ClassDeclarationSyntax or MethodDeclarationSyntax)) ||
                classes[0].Members.Any(m => m is not MethodDeclarationSyntax))
                return Fail("Expected a single partial world class containing only methods.");
            var methods = classes[0].Members.OfType<MethodDeclarationSyntax>().ToArray();
            var invariants = methods.Where(m => m.Identifier.ValueText == "invariantConditions").ToArray();
            if (invariants.Length != 1 || invariants[0].ReturnType.ToString() != "void" ||
                !invariants[0].Modifiers.Any(m => m.IsKind(SyntaxKind.OverrideKeyword)))
                return Fail("Expected one invariantConditions override.");
            foreach (var m in methods)
            {
                if (m.Body == null || m.ParameterList.Parameters.Count != 0 || m.AttributeLists.Count != 0 ||
                    m.TypeParameterList != null ||
                    (m != invariants[0] && (m.ReturnType.ToString() != "bool" ||
                        m.Modifiers.Any(t => t.ValueText is "override" or "virtual" or "static" or "abstract" or "async"))))
                    return Fail("Unsupported invariant/helper signature.", StartLine(m));
            }

            var comments = root.DescendantTrivia().Where(IsComment).OrderBy(t => t.SpanStart).ToArray();
            var consumed = new HashSet<int>();
            var emittedComments = new List<int>();
            var sb = new StringBuilder().Append("world ").AppendLine(worldId);
            void EmitCommentsBetween(int from, int to, int level)
            {
                foreach (var t in comments.Where(t => t.SpanStart >= from && t.SpanStart < to))
                    if (consumed.Add(t.SpanStart))
                    {
                        EmitTriviaComments(new[] { t }, sb, level);
                        emittedComments.Add(t.SpanStart);
                    }
            }
            void EmitBody(StatementSyntax body, int level)
            {
                if (body is BlockSyntax block)
                {
                    var cursor = block.SpanStart;
                    foreach (var child in block.Statements)
                    {
                        EmitCommentsBetween(cursor, child.SpanStart, level);
                        EmitBody(child, level);
                        cursor = child.Span.End;
                    }
                    EmitCommentsBetween(cursor, block.Span.End, level);
                    return;
                }
                if (body is IfStatementSyntax conditional)
                {
                    for (IfStatementSyntax? branch = conditional; branch != null; branch = branch.Else?.Statement as IfStatementSyntax)
                    {
                        EmitCommentsBetween(branch.SpanStart, branch.Statement.SpanStart, level);
                        sb.AppendLine(FormatCondition(branch.Condition.WithoutTrivia(), Indent(level) + (branch == conditional ? "if " : "elif "), Indent(level + 1), ":"));
                        EmitBody(branch.Statement, level + 1);
                        if (branch.Else is { } otherwise)
                        {
                            EmitCommentsBetween(branch.Statement.Span.End, otherwise.Statement.SpanStart, level);
                            if (otherwise.Statement is not IfStatementSyntax)
                            {
                                sb.Append(Indent(level)).AppendLine("else:");
                                EmitBody(otherwise.Statement, level + 1);
                            }
                        }
                    }
                    sb.Append(Indent(level)).AppendLine("end");
                    return;
                }
                if (body is not (ExpressionStatementSyntax or ReturnStatementSyntax or EmptyStatementSyntax))
                    throw new InvalidOperationException("Unsupported invariant statement at line " + StartLine(body) + ": " + body.Kind());
                EmitCommentsBetween(body.SpanStart, body.Span.End, level);
                // Keep source locations for diagnostics; the transpiler reads the
                // syntax nodes rather than evaluating any of the gameplay.
                EmitStatements(new[] { body }, sb, diagnostics, level, false, false);
            }
            var previous = 0;
            foreach (var method in methods)
            {
                sb.AppendLine();
                EmitCommentsBetween(previous, method.SpanStart, 0);
                sb.AppendLine(method == invariants[0] ? "invariant-conditions:" :
                    "def " + method.Identifier.ValueText + " ret bool:");
                EmitCommentsBetween(method.SpanStart, method.Body!.SpanStart, 1);
                EmitBody(method.Body, 1);
                sb.AppendLine("end");
                previous = method.Span.End;
            }
            EmitCommentsBetween(previous, source.Length, 0);
            if (consumed.Count != comments.Length) return Fail("Some original comments were not associated with a migrated block.");
            if (diagnostics.Count != 0) return new("", 0, 0, 0, diagnostics);
            var generated = sb.ToString();
            var parsed = DslParser.Parse(new DslSource(path + ".seg", generated));
            if (parsed.Diagnostics.Count != 0)
                return Fail("Generated SEG failed to parse: " + string.Join("; ", parsed.Diagnostics.Take(8).Select(d => d.Message)));
            // Compare the actual emitted trivia positions, not textual searches
            // for comment delimiters inside other comments or quoted strings.
            if (!emittedComments.SequenceEqual(comments.Select(t => t.SpanStart)))
                return Fail("Comment inventory/order changed.");
            var actualInvariant = parsed.Document.Declarations.OfType<InvariantConditionsDeclaration>().Single();
            var helpers = parsed.Document.Declarations.OfType<FunctionDeclaration>().ToArray();
            if (helpers.Length != methods.Length - 1) return Fail("Helper count changed.");
            foreach (var method in methods)
            {
                var body = method == invariants[0] ? actualInvariant.Body :
                    helpers.Single(f => f.Name == method.Identifier.ValueText).Body;
                var check = MigrationVerifier.CompareAspectBody(method.Body!.Statements, body);
                if (check.Status != EquivalenceStatus.Pass)
                    return Fail("Invariant/helper structural round-trip mismatch: " + method.Identifier.ValueText + ": " + check.Detail, StartLine(method));
            }
            return new(generated, helpers.Length, comments.Length,
                invariants[0].Body!.DescendantNodes().OfType<StatementSyntax>().Count(s => s is not BlockSyntax), diagnostics);
        }
        catch (InvalidOperationException ex) { return Fail(ex.Message); }
    }
}
