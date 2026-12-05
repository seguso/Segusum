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

public sealed record ObjectNamesMigrationOutput(IReadOnlyDictionary<string,string> SegFiles, string RemainingCSharp,
    int Branches, int Names, IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

public static partial class CSharpToSegTranspiler
{
    // Only the identity-dispatch shape is accepted. No private game data is
    // embedded in this tool; the consumer supplies all input locally.
    public static ObjectNamesMigrationOutput MigrateObjectNames(DslSource namesSource,
        IReadOnlyList<DslSource> objectSources, string className = "World")
    {
        var diagnostics = new List<MigrationDiagnostic>();
        ObjectNamesMigrationOutput Fail(string reason)
        {
            diagnostics.Add(new(MigrationUnitStatus.Unsupported, namesSource.Path, 1, reason));
            return new(new Dictionary<string,string>(), namesSource.Text, 0, 0, diagnostics);
        }
        try
        {
            if (objectSources.Count == 0) return Fail("No object sources.");
            var parsed = objectSources.Select(s => DslParser.Parse(s)).ToArray();
            if (parsed.Any(p => p.Diagnostics.Count != 0 || p.Document.WorldId == null) ||
                parsed.Select(p => p.Document.WorldId).Distinct(StringComparer.Ordinal).Count() != 1)
                return Fail("Expected valid object SEG documents for one world.");
            var entities = parsed.SelectMany(p => p.Document.Declarations.OfType<ObjectDeclaration>()).ToArray();
            if (entities.Any(x => x.DynamicName != null) ||
                entities.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != entities.Length)
                return Fail("Expected unique object/character declarations without dynamic-name blocks.");
            var targets = entities.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            var tree = CSharpSyntaxTree.ParseText(namesSource.Text, path: namesSource.Path);
            var root = tree.GetRoot();
            if (root.ContainsDirectives || tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
                return Fail("Expected parsable C# without directives.");
            var methods = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Where(m =>
                m.Identifier.ValueText == "dynamicObjectName" &&
                m.Parent is ClassDeclarationSyntax c && c.Identifier.ValueText == className).ToArray();
            if (methods.Length != 1) return Fail("Expected one dynamicObjectName override.");
            var method = methods[0];
            if (method.Body == null || method.AttributeLists.Count != 0 ||
                !method.Modifiers.Any(m => m.IsKind(SyntaxKind.OverrideKeyword)) ||
                method.ReturnType.ToString() != "string" ||
                method.ParameterList.Parameters.Count != 3 ||
                method.ParameterList.Parameters[0].Type?.ToString() != "LogicObj" ||
                method.ParameterList.Parameters[1].Type?.ToString() != "bool" ||
                method.ParameterList.Parameters[1].Identifier.ValueText != "withArticle" ||
                method.ParameterList.Parameters[2].Type?.ToString() != "bool" ||
                method.ParameterList.Parameters[2].Identifier.ValueText != "isForDialog")
                return Fail("Unsupported dynamicObjectName signature.");
            var parameter = method.ParameterList.Parameters[0].Identifier.ValueText;
            var statements = method.Body.Statements;
            string? helper = null;
            if (statements.Count == 2 && statements[0] is LocalDeclarationStatementSyntax local &&
                local.Declaration.Variables.Count == 1 &&
                local.Declaration.Variables[0].Initializer?.Value is ObjectCreationExpressionSyntax creation &&
                creation.Type.ToString() == "SwitchHelper" && creation.ArgumentList?.Arguments.Count == 0 &&
                creation.Initializer == null)
                helper = local.Declaration.Variables[0].Identifier.ValueText;
            if (statements.Count != (helper == null ? 1 : 2) ||
                statements[statements.Count - 1] is not IfStatementSyntax first)
                return Fail("Expected one identity-dispatch chain.");
            var allComments = method.DescendantTrivia(descendIntoTrivia: false).Where(IsComment)
                .Where(t => t.SpanStart >= method.SpanStart && t.Span.End <= method.Span.End)
                .OrderBy(t => t.SpanStart).ToArray();
            if (method.DescendantTrivia(descendIntoTrivia: false).Any(t =>
                t.SpanStart >= method.SpanStart && t.Span.End <= method.Span.End &&
                (t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))))
                return Fail("Structured documentation inside the override needs explicit ownership.");
            var moved = new HashSet<int>();
            var blocks = new Dictionary<string,string>(StringComparer.Ordinal);
            var bodies = new Dictionary<string,StatementSyntax>(StringComparer.Ordinal);
            IEnumerable<string> MatchTargets(ExpressionSyntax expression)
            {
                if (expression is ParenthesizedExpressionSyntax grouped)
                { foreach (var target in MatchTargets(grouped.Expression)) yield return target; yield break; }
                if (expression is BinaryExpressionSyntax disjunction && disjunction.IsKind(SyntaxKind.LogicalOrExpression))
                {
                    foreach (var target in MatchTargets(disjunction.Left)) yield return target;
                    foreach (var target in MatchTargets(disjunction.Right)) yield return target;
                    yield break;
                }
                if (helper == null && expression is BinaryExpressionSyntax eq && eq.IsKind(SyntaxKind.EqualsExpression) &&
                    eq.Left is IdentifierNameSyntax left && left.Identifier.ValueText == parameter && eq.Right is IdentifierNameSyntax right)
                { yield return right.Identifier.ValueText; yield break; }
                if (helper != null && expression is InvocationExpressionSyntax call &&
                    call.Expression is MemberAccessExpressionSyntax member && member.Name.Identifier.ValueText == "equals" &&
                    member.Expression is IdentifierNameSyntax receiver && receiver.Identifier.ValueText == helper &&
                    call.ArgumentList.Arguments.Count == 2 &&
                    call.ArgumentList.Arguments.All(a => a.NameColon == null && a.RefKindKeyword.RawKind == 0) &&
                    call.ArgumentList.Arguments[0].Expression is IdentifierNameSyntax targetId &&
                    targetId.Identifier.ValueText == parameter &&
                    call.ArgumentList.Arguments[1].Expression is IdentifierNameSyntax field)
                { yield return field.Identifier.ValueText; yield break; }
                throw new InvalidOperationException("Unsupported dispatch condition at line " + StartLine(expression));
            }
            void Comments(StringBuilder sb, int start, int end, int level)
            {
                foreach (var t in allComments.Where(t => t.SpanStart >= start && t.SpanStart < end))
                    if (moved.Add(t.SpanStart)) sb.Append(Indent(level)).AppendLine(t.ToFullString());
            }
            void EmitBody(StatementSyntax statement, StringBuilder sb, int level)
            {
                if (statement is BlockSyntax block)
                {
                    var cursor = block.SpanStart;
                    foreach (var child in block.Statements)
                    {
                        Comments(sb, cursor, child.SpanStart, level);
                        EmitBody(child, sb, level);
                        cursor = child.Span.End;
                    }
                    Comments(sb, cursor, block.Span.End, level);
                }
                else if (statement is IfStatementSyntax conditional)
                {
                    for (IfStatementSyntax? branch = conditional; branch != null; branch = branch.Else?.Statement as IfStatementSyntax)
                    {
                        Comments(sb, branch.SpanStart, branch.Statement.SpanStart, level);
                        sb.AppendLine(FormatCondition(branch.Condition, Indent(level) + (branch == conditional ? "if " : "elif "), Indent(level + 1), ":"));
                        EmitBody(branch.Statement, sb, level + 1);
                        if (branch.Else is { } otherwise)
                        {
                            Comments(sb, branch.Statement.Span.End, otherwise.Statement.SpanStart, level);
                            if (otherwise.Statement is not IfStatementSyntax)
                            {
                                sb.Append(Indent(level)).AppendLine("else:");
                                EmitBody(otherwise.Statement, sb, level + 1);
                            }
                        }
                    }
                    sb.Append(Indent(level)).AppendLine("end");
                }
                else if (statement is ReturnStatementSyntax ret)
                {
                    // The migration intentionally accepts only translated literal
                    // names or null; no arbitrary return expressions are guessed.
                    if (!(ret.Expression is LiteralExpressionSyntax nullLiteral && nullLiteral.IsKind(SyntaxKind.NullLiteralExpression)) &&
                        !(ret.Expression is InvocationExpressionSyntax invocation &&
                        invocation.ArgumentList.Arguments.Count == 0 &&
                        invocation.Expression is MemberAccessExpressionSyntax member &&
                        member.Name.Identifier.ValueText == "translatable" &&
                        member.Expression is LiteralExpressionSyntax literal &&
                        literal.IsKind(SyntaxKind.StringLiteralExpression)))
                        throw new InvalidOperationException("Expected translated name literal or null at line " + StartLine(ret));
                    Comments(sb, ret.SpanStart, ret.Span.End, level);
                    EmitStatements(new[] { ret }, sb, diagnostics, level, false, false);
                }
                else throw new InvalidOperationException("Unsupported dynamic-name statement at line " + StartLine(statement));
            }
            var branches = 0;
            for (IfStatementSyntax? branch = first; branch != null; branch = branch.Else?.Statement as IfStatementSyntax)
            {
                branches++;
                var names = MatchTargets(branch.Condition).ToArray();
                if (branch.Statement.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(n =>
                    n.Identifier.ValueText == parameter || (helper != null && n.Identifier.ValueText == helper)))
                    return Fail("Dynamic-name body refers to dispatch context.");
                foreach (var name in names)
                {
                    if (!targets.Contains(name) || blocks.ContainsKey(name))
                        return Fail("Unknown or duplicate object dispatch target: " + name);
                    var builder = new StringBuilder().AppendLine().AppendLine("    dynamic-name:");
                    // Shared branches are emitted for each target; their comments
                    // are emitted only once, with the first target.
                    EmitBody(branch.Statement, builder, 2);
                    builder.AppendLine("    end");
                    blocks.Add(name, builder.ToString());
                    bodies.Add(name, branch.Statement);
                }
                if (branch.Else?.Statement is not IfStatementSyntax)
                {
                    if (branch.Else?.Statement is not { } fallback ||
                        RoomValueStatements(fallback).ToArray() is not [ReturnStatementSyntax { Expression: LiteralExpressionSyntax literal }] ||
                        !literal.IsKind(SyntaxKind.NullLiteralExpression))
                        return Fail("Expected explicit return null fallback.");
                }
            }
            if (diagnostics.Count != 0 || blocks.Count == 0) return Fail("Incomplete dynamic-name conversion.");
            var files = new Dictionary<string,string>(StringComparer.Ordinal);
            for (var i = 0; i < objectSources.Count; i++)
            {
                var source = objectSources[i];
                var original = parsed[i].Document.Declarations;
                var text = new StringBuilder(source.Text);
                foreach (var entity in original.OfType<ObjectDeclaration>().Where(x => blocks.ContainsKey(x.Name)).OrderByDescending(x => x.EndSpan.Start))
                {
                    var lineStart = source.Text.LastIndexOf('\n', Math.Max(0, entity.EndSpan.Start - 1)) + 1;
                    if (source.Text.Substring(lineStart, entity.EndSpan.Start - lineStart).Trim().Length != 0)
                        return Fail("Expected object end on its own line.");
                    var block = blocks[entity.Name];
                    var newline = source.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                    text.Insert(lineStart, block.Replace("\r\n", "\n").Replace("\n", newline));
                }
                var output = text.ToString();
                var roundTrip = DslParser.Parse(new DslSource(source.Path, output));
                if (roundTrip.Diagnostics.Count != 0 || roundTrip.Document.Declarations.Count != original.Count)
                    return Fail("Migrated SEG failed to parse: " + source.Path + " " + string.Join("; ", roundTrip.Diagnostics.Take(5).Select(x => x.Message)));
                for (var j = 0; j < original.Count; j++)
                {
                    var after = roundTrip.Document.Declarations[j];
                    if (original[j] is ObjectDeclaration before && blocks.ContainsKey(before.Name))
                    {
                        if (after is not ObjectDeclaration actual || actual.DynamicName == null ||
                            SegDocumentMerger.Canonical(actual with { DynamicName = null }) != SegDocumentMerger.Canonical(before))
                            return Fail("Existing object metadata changed: " + before.Name);
                        var check = MigrationVerifier.CompareAspectBody(RoomValueStatements(bodies[before.Name]), actual.DynamicName.Body);
                        if (check.Status != EquivalenceStatus.Pass)
                            return Fail("Dynamic name mismatch: " + before.Name + ": " + check.Detail);
                    }
                    else if (SegDocumentMerger.Canonical(original[j]) != SegDocumentMerger.Canonical(after))
                        return Fail("Unrelated SEG declaration changed.");
                }
                files.Add(Path.GetFileName(source.Path), output);
            }
            // Detached/disabled dispatch branches are historical source rather than
            // comments belonging to the next active object. Keep them in the residual
            // C# file, without retaining any active dispatch implementation.
            var detached = new StringBuilder();
            foreach (var trivia in allComments.Where(t => !moved.Contains(t.SpanStart)))
                detached.AppendLine(trivia.ToFullString());
            var residual = namesSource.Text.Remove(method.SpanStart, method.Span.Length).Insert(method.SpanStart, detached.ToString());
            var residualTree = CSharpSyntaxTree.ParseText(residual, path: namesSource.Path);
            if (residualTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
                return Fail("Residual C# failed to parse.");
            var withoutMethod = root.RemoveNode(method, SyntaxRemoveOptions.KeepNoTrivia);
            if (withoutMethod == null || !SyntaxFactory.AreEquivalent(withoutMethod, residualTree.GetRoot()))
                return Fail("Residual C# member equivalence failed.");
            // Compare actual emitted comments plus the residual source, not a
            // count of the planned moves. Ignore only physical line endings.
            string CommentText(SyntaxTrivia t) => t.ToFullString().Replace("\r\n", "\n");
            var beforeComments = root.DescendantTrivia(descendIntoTrivia: false).Where(IsComment)
                .Select(CommentText).OrderBy(x => x, StringComparer.Ordinal);
            var emittedComments = SyntaxFactory.ParseTokens(string.Join("\n", blocks.Values))
                .SelectMany(t => t.LeadingTrivia.Concat(t.TrailingTrivia)).Where(IsComment).Select(CommentText);
            var afterComments = residualTree.GetRoot().DescendantTrivia(descendIntoTrivia: false).Where(IsComment)
                .Select(CommentText).Concat(emittedComments).OrderBy(x => x, StringComparer.Ordinal);
            if (!beforeComments.SequenceEqual(afterComments, StringComparer.Ordinal))
                return Fail("Comment ownership audit failed.");
            return new(files, residual, branches, blocks.Count, diagnostics);
        }
        catch (InvalidOperationException ex) { return Fail(ex.Message); }
    }
}
