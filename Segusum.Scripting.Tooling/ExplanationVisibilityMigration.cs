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

public sealed record ExplanationVisibilityMigrationOutput(IReadOnlyDictionary<string,string> SegFiles,
    string RemainingCSharp, int VisibleCount, int FilterCount, int ExclusionCount, IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

public static partial class CSharpToSegTranspiler
{
    // Strict selective migration of the existing two identity dispatch methods.
    // Unsupported shapes fail before any consumer file can be changed.
    public static ExplanationVisibilityMigrationOutput MigrateExplanationVisibility(
        DslSource visibilitySource, IReadOnlyList<DslSource> entitySources, string className = "World")
    {
        ExplanationVisibilityMigrationOutput Fail(string reason) => new(new Dictionary<string,string>(),
            visibilitySource.Text, 0, 0, 0, new[] { new MigrationDiagnostic(MigrationUnitStatus.Unsupported, visibilitySource.Path, 1, reason) });
        try
        {
            var parsed = entitySources.Select(s => DslParser.Parse(s)).ToArray();
            if (parsed.Length == 0 || parsed.Any(p => p.Diagnostics.Count != 0 || p.Document.WorldId == null) ||
                parsed.Select(p => p.Document.WorldId).Distinct(StringComparer.Ordinal).Count() != 1)
                return Fail("Expected valid text-entity SEG documents for one world.");
            var entities = parsed.SelectMany(p => p.Document.Declarations.OfType<TextEntityDeclaration>()).ToArray();
            if (entities.Any(e => e.VisibleWhen != null || e.ExcludedExplanations.Count != 0) ||
                entities.Select(e => e.Name).Distinct(StringComparer.Ordinal).Count() != entities.Length)
                return Fail("Expected unique text entity declarations without existing visibility rules.");
            var explanations = entities.Where(e => e.Keyword == "explanation").Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            var textInputs = entities.Where(e => e.Keyword == "text-input").Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
            var tree = CSharpSyntaxTree.ParseText(visibilitySource.Text, path: visibilitySource.Path);
            var root = tree.GetRoot();
            if (root.ContainsDirectives || tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
                return Fail("Expected parsable C# without directives.");
            MethodDeclarationSyntax Method(string name, params string[] types)
            {
                var methods = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
                    .Where(m => m.Identifier.ValueText == name &&
                        m.Parent is ClassDeclarationSyntax c && c.Identifier.ValueText == className).ToArray();
                if (methods.Length != 1) throw new InvalidOperationException("Expected one " + name + " override.");
                var method = methods[0];
                if (method.Body == null || method.AttributeLists.Count != 0 ||
                    !method.Modifiers.Any(m => m.IsKind(SyntaxKind.OverrideKeyword)) ||
                    method.ReturnType.ToString() != "bool" ||
                    !method.ParameterList.Parameters.Select(p => p.Type?.ToString()).SequenceEqual(types))
                    throw new InvalidOperationException("Unsupported " + name + " signature.");
                if (method.DescendantTrivia(descendIntoTrivia: false).Any(t =>
                    t.SpanStart >= method.SpanStart && t.Span.End <= method.Span.End &&
                    (t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) || t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))))
                    throw new InvalidOperationException("Structured documentation inside visibility override needs explicit ownership.");
                return method;
            }
            var visibleMethod = Method("explanationIsVisible", "Explanation");
            var filterMethod = Method("explanationIsVisibleForTextInput", "TextInput", "Explanation");
            var methodsToRemove = new[] { visibleMethod, filterMethod };
            var comments = methodsToRemove.SelectMany(m => m.DescendantTrivia(descendIntoTrivia: false)
                .Where(t => IsComment(t) && t.SpanStart >= m.SpanStart && t.Span.End <= m.Span.End))
                .OrderBy(t => t.SpanStart).ToArray();
            var moved = new HashSet<int>();
            void AppendComments(StringBuilder sb, SyntaxNode owner)
            {
                foreach (var t in comments.Where(t => t.SpanStart >= owner.SpanStart && t.Span.End <= owner.Span.End))
                    if (moved.Add(t.SpanStart)) sb.Append("    ").AppendLine(t.ToFullString());
            }
            ExpressionSyntax Ungroup(ExpressionSyntax e)
            {
                while (e is ParenthesizedExpressionSyntax p) e = p.Expression;
                return e;
            }
            IEnumerable<ExpressionSyntax> Terms(ExpressionSyntax e, SyntaxKind op)
            {
                e = Ungroup(e);
                if (e is BinaryExpressionSyntax binary && binary.IsKind(op))
                {
                    foreach (var term in Terms(binary.Left, op)) yield return term;
                    foreach (var term in Terms(binary.Right, op)) yield return term;
                }
                else yield return e;
            }
            ExpressionSyntax Return(StatementSyntax body)
            {
                if (RoomValueStatements(body).ToArray() is [ReturnStatementSyntax { Expression: { } e }]) return e;
                throw new InvalidOperationException("Expected one return expression at line " + StartLine(body));
            }
            bool TrueFallback(StatementSyntax body) => Ungroup(Return(body)).IsKind(SyntaxKind.TrueLiteralExpression);
            string IdentityTarget(ExpressionSyntax expression, string parameter, string? helper)
            {
                expression = Ungroup(expression);
                if (helper == null && expression is BinaryExpressionSyntax eq && eq.IsKind(SyntaxKind.EqualsExpression) &&
                    eq.Left is IdentifierNameSyntax left && left.Identifier.ValueText == parameter && eq.Right is IdentifierNameSyntax right)
                    return right.Identifier.ValueText;
                if (helper != null && expression is InvocationExpressionSyntax call &&
                    call.Expression is MemberAccessExpressionSyntax member && member.Name.Identifier.ValueText == "equals" &&
                    member.Expression is IdentifierNameSyntax receiver && receiver.Identifier.ValueText == helper &&
                    call.ArgumentList.Arguments.Count == 2 &&
                    call.ArgumentList.Arguments.All(a => a.NameColon == null && a.RefKindKeyword.RawKind == 0) &&
                    call.ArgumentList.Arguments[0].Expression is IdentifierNameSyntax targetId &&
                    targetId.Identifier.ValueText == parameter &&
                    call.ArgumentList.Arguments[1].Expression is IdentifierNameSyntax target)
                    return target.Identifier.ValueText;
                throw new InvalidOperationException("Unsupported visibility dispatch at line " + StartLine(expression));
            }
            var blocks = new Dictionary<string,string>(StringComparer.Ordinal);
            var conditions = new Dictionary<string,ExpressionSyntax>(StringComparer.Ordinal);
            var exclusions = new Dictionary<string,string[]>(StringComparer.Ordinal);
            var visibleParameter = visibleMethod.ParameterList.Parameters[0].Identifier.ValueText;
            var statements = visibleMethod.Body!.Statements;
            string? helper = null;
            if (statements.Count == 2 && statements[0] is LocalDeclarationStatementSyntax local &&
                local.Declaration.Variables.Count == 1 &&
                local.Declaration.Variables[0].Initializer?.Value is ObjectCreationExpressionSyntax creation &&
                creation.Type.ToString() == "SwitchHelper" && creation.ArgumentList?.Arguments.Count == 0 && creation.Initializer == null)
                helper = local.Declaration.Variables[0].Identifier.ValueText;
            if (statements.Count != (helper == null ? 1 : 2) ||
                statements[statements.Count - 1] is not IfStatementSyntax first)
                return Fail("Expected a single explanation identity-dispatch chain.");
            for (IfStatementSyntax? branch = first; branch != null; branch = branch.Else?.Statement as IfStatementSyntax)
            {
                var expression = Return(branch.Statement);
                if (expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(n =>
                    n.Identifier.ValueText == visibleParameter || n.Identifier.ValueText == helper))
                    return Fail("Visibility condition refers to removed dispatch context.");
                foreach (var target in Terms(branch.Condition, SyntaxKind.LogicalOrExpression)
                    .Select(term => IdentityTarget(term, visibleParameter, helper)))
                {
                    if (!explanations.Contains(target) || blocks.ContainsKey(target))
                        return Fail("Unknown or duplicate explanation target: " + target);
                    var sb = new StringBuilder().AppendLine();
                    AppendComments(sb, branch.Condition);
                    AppendComments(sb, branch.Statement);
                    sb.AppendLine(FormatCondition(expression, "    visible-when ", "        ", ""));
                    blocks.Add(target, sb.ToString());
                    conditions.Add(target, expression);
                }
                if (branch.Else?.Statement is not IfStatementSyntax &&
                    (branch.Else?.Statement is not { } fallback || !TrueFallback(fallback)))
                    return Fail("Expected explicit true explanation visibility fallback.");
            }
            var tiParameter = filterMethod.ParameterList.Parameters[0].Identifier.ValueText;
            var expParameter = filterMethod.ParameterList.Parameters[1].Identifier.ValueText;
            var filterStatements = filterMethod.Body!.Statements;
            if (filterStatements.Count == 0 || filterStatements[0] is not IfStatementSyntax filterFirst)
                return Fail("Expected text-input filter dispatch.");
            // Accept either an else fallback or a separate unconditional return
            // (including the historical redundant brace block).
            for (IfStatementSyntax? branch = filterFirst; branch != null; branch = branch.Else?.Statement as IfStatementSyntax)
            {
                var target = IdentityTarget(branch.Condition, tiParameter, null);
                if (!textInputs.Contains(target) || blocks.ContainsKey(target))
                    return Fail("Unknown or duplicate text-input target: " + target);
                var expression = Return(branch.Statement);
                var names = new List<string>();
                foreach (var term in Terms(expression, SyntaxKind.LogicalAndExpression))
                {
                    if (term is not BinaryExpressionSyntax ne || !ne.IsKind(SyntaxKind.NotEqualsExpression) ||
                        ne.Left is not IdentifierNameSyntax left || left.Identifier.ValueText != expParameter ||
                        ne.Right is not IdentifierNameSyntax right || !explanations.Contains(right.Identifier.ValueText) ||
                        names.Contains(right.Identifier.ValueText, StringComparer.Ordinal))
                        return Fail("Unsupported or duplicate text-input explanation exclusion at line " + StartLine(term));
                    names.Add(right.Identifier.ValueText);
                }
                if (names.Count == 0) return Fail("Empty exclusion list.");
                var sb = new StringBuilder().AppendLine();
                AppendComments(sb, branch.Condition);
                AppendComments(sb, branch.Statement);
                foreach (var name in names) sb.Append("    exclude-exp ").AppendLine(name);
                blocks.Add(target, sb.ToString());
                exclusions.Add(target, names.ToArray());
                if (branch.Else?.Statement is not IfStatementSyntax)
                {
                    if (branch.Else?.Statement is { } otherwise)
                    {
                        if (filterStatements.Count != 1 || !TrueFallback(otherwise))
                            return Fail("Unsupported text-input filter fallback.");
                    }
                    else if (filterStatements.Count != 2 || !TrueFallback(filterStatements[1]))
                        return Fail("Expected true text-input filter fallback.");
                }
            }
            if (conditions.Count == 0 || exclusions.Count == 0) return Fail("Incomplete visibility migration.");
            var files = new Dictionary<string,string>(StringComparer.Ordinal);
            for (var i = 0; i < entitySources.Count; i++)
            {
                var source = entitySources[i];
                var before = parsed[i].Document.Declarations;
                var text = new StringBuilder(source.Text);
                var newline = source.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                foreach (var entity in before.OfType<TextEntityDeclaration>().Where(x => blocks.ContainsKey(x.Name)).OrderByDescending(x => x.EndSpan.Start))
                {
                    var lineStart = source.Text.LastIndexOf('\n', Math.Max(0, entity.EndSpan.Start - 1)) + 1;
                    if (source.Text.Substring(lineStart, entity.EndSpan.Start - lineStart).Trim().Length != 0)
                        return Fail("Expected entity end on its own line.");
                    text.Insert(lineStart, blocks[entity.Name].Replace("\r\n", "\n").Replace("\n", newline));
                }
                var output = text.ToString();
                var roundTrip = DslParser.Parse(new DslSource(source.Path, output));
                if (roundTrip.Diagnostics.Count != 0 || roundTrip.Document.Declarations.Count != before.Count)
                    return Fail("Migrated SEG failed to parse: " + source.Path + " " + string.Join("; ", roundTrip.Diagnostics.Take(5).Select(x => x.Message)));
                for (var j = 0; j < before.Count; j++)
                {
                    var after = roundTrip.Document.Declarations[j];
                    if (before[j] is TextEntityDeclaration original && blocks.ContainsKey(original.Name))
                    {
                        if (after is not TextEntityDeclaration actual ||
                            SegDocumentMerger.Canonical(actual with { VisibleWhen = null, ExcludedExplanations = Array.Empty<IdentifierExpression>() })
                                != SegDocumentMerger.Canonical(original))
                            return Fail("Existing text entity metadata changed: " + original.Name);
                        if (conditions.TryGetValue(original.Name, out var condition))
                        {
                            if (actual.VisibleWhen == null || actual.ExcludedExplanations.Count != 0 ||
                                !MigrationVerifier.CompareAspectCondition(condition, actual.VisibleWhen))
                                return Fail("Visibility condition changed: " + original.Name);
                        }
                        else if (actual.VisibleWhen != null ||
                            !actual.ExcludedExplanations.Select(x => x.Name).SequenceEqual(exclusions[original.Name], StringComparer.Ordinal))
                            return Fail("Explanation exclusion list changed: " + original.Name);
                    }
                    else if (SegDocumentMerger.Canonical(before[j]) != SegDocumentMerger.Canonical(after))
                        return Fail("Unrelated SEG declaration changed.");
                }
                files.Add(Path.GetFileName(source.Path), output);
            }
            var residual = new StringBuilder(visibilitySource.Text);
            foreach (var method in methodsToRemove.OrderByDescending(m => m.SpanStart))
            {
                // Leave detached and disabled historical dispatch branches in C#.
                var detached = new StringBuilder();
                foreach (var trivia in comments.Where(t => t.SpanStart >= method.SpanStart &&
                    t.Span.End <= method.Span.End && !moved.Contains(t.SpanStart)))
                    detached.AppendLine(trivia.ToFullString());
                residual.Remove(method.SpanStart, method.Span.Length).Insert(method.SpanStart, detached.ToString());
            }
            var residualTree = CSharpSyntaxTree.ParseText(residual.ToString(), path: visibilitySource.Path);
            if (residualTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
                return Fail("Residual C# failed to parse.");
            var withoutMethods = root.RemoveNodes(methodsToRemove, SyntaxRemoveOptions.KeepNoTrivia);
            if (withoutMethods == null || !SyntaxFactory.AreEquivalent(withoutMethods, residualTree.GetRoot()))
                return Fail("Residual C# member equivalence failed.");
            string CommentText(SyntaxTrivia t) => t.ToFullString().Replace("\r\n", "\n");
            var beforeComments = root.DescendantTrivia(descendIntoTrivia: false).Where(IsComment)
                .Select(CommentText).OrderBy(x => x, StringComparer.Ordinal);
            var emittedComments = SyntaxFactory.ParseTokens(string.Join("\n", blocks.Values))
                .SelectMany(t => t.LeadingTrivia.Concat(t.TrailingTrivia)).Where(IsComment).Select(CommentText);
            var afterComments = residualTree.GetRoot().DescendantTrivia(descendIntoTrivia: false).Where(IsComment)
                .Select(CommentText).Concat(emittedComments).OrderBy(x => x, StringComparer.Ordinal);
            if (!beforeComments.SequenceEqual(afterComments, StringComparer.Ordinal))
                return Fail("Comment ownership audit failed.");
            return new(files, residual.ToString(), conditions.Count, exclusions.Count,
                exclusions.Values.Sum(x => x.Length), Array.Empty<MigrationDiagnostic>());
        }
        catch (InvalidOperationException ex) { return Fail(ex.Message); }
    }
}
