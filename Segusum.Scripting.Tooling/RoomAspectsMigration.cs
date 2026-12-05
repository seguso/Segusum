using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Segusum.Scripting.Core;

namespace Segusum.Scripting.Tooling;

public sealed record RoomAspectsMigrationOutput(string SegText, IReadOnlyList<string> Rooms, int Comments, IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

public static partial class CSharpToSegTranspiler
{
    private sealed record AspectBranch(string Room, ExpressionSyntax? Guard, IfStatementSyntax Source, string Text);

    /// <summary>Preview only. Split a room-identity if/else chain into existing SEG room declarations.</summary>
    public static RoomAspectsMigrationOutput MigrateRoomAspects(string path, string source, DslSource roomSource, string className = "World")
    {
        var diagnostics = new List<MigrationDiagnostic>();
        var tree = CSharpSyntaxTree.ParseText(source, path: path);
        var root = tree.GetRoot();
        RoomAspectsMigrationOutput Fail(string reason, int line = 1)
        {
            diagnostics.Add(new(MigrationUnitStatus.Unsupported, path, line, reason));
            return new("", Array.Empty<string>(), 0, diagnostics);
        }

        var parsed = DslParser.Parse(roomSource);
        if (parsed.Diagnostics.Count != 0 || parsed.Document.WorldId == null)
            return Fail("The target SEG document must parse without diagnostics.");
        var rooms = parsed.Document.Declarations.OfType<RoomDeclaration>().ToArray();
        if (rooms.Length == 0 || rooms.Any(r => r.Preparation != null || r.Properties.Any(p => !DslRoomSemantics.TryGetString(p.Value, out _))) ||
            rooms.Select(r => r.Name).Distinct(StringComparer.Ordinal).Count() != rooms.Length ||
            parsed.Document.Declarations.Any(d => d is DefaultPrepareRoomDeclaration or PrepareDialogDeclaration))
            return Fail("Expected unique room declarations without existing aspects.");
        var roomNames = rooms.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        var classes = root.DescendantNodes().OfType<ClassDeclarationSyntax>().ToArray();
        if (classes.Length != 1 || classes[0].Identifier.ValueText != className ||
            !classes[0].Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)) ||
            root.ContainsDirectives || tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            return Fail("Expected a parsable room-aspects partial class without directives.");
        var members = classes[0].Members;
        if (members.Count != 2 || members.Any(m => m is not MethodDeclarationSyntax))
            return Fail("The input must contain only the two aspect overrides.");
        var methods = members.OfType<MethodDeclarationSyntax>().ToArray();
        var location = methods.FirstOrDefault(m => m.Identifier.ValueText is "prepareRoom" or "beforeRoomChangeManualAndAutoSetRoomAspects");
        var dialog = methods.FirstOrDefault(m => m.Identifier.ValueText is "prepareDialog" or "beforeExecuteDialogSetAspects");
        bool IsOverride(MethodDeclarationSyntax? m) => m?.Body != null &&
            m.Modifiers.Any(x => x.IsKind(SyntaxKind.OverrideKeyword)) &&
            m.ReturnType.ToString() == "void" && m.AttributeLists.Count == 0;
        if (!IsOverride(location) || !IsOverride(dialog) ||
            location!.ParameterList.Parameters.Count != 1 ||
            location.ParameterList.Parameters[0].Type?.ToString() != "Room" ||
            dialog!.ParameterList.Parameters.Count != 0 ||
            location.Body!.Statements.Count != 1 || location.Body.Statements[0] is not IfStatementSyntax first)
            return Fail("Expected the two original void overrides and a single room dispatch chain.");

        var parameter = location.ParameterList.Parameters[0].Identifier.ValueText;
        var comments = root.DescendantTrivia().Where(IsComment).OrderBy(t => t.SpanStart).ToArray();
        var consumed = new HashSet<int>();
        // Associate comments with the nearest original header, statement or
        // block boundary, including inline condition and disabled-code comments.
        void CommentsBetween(StringBuilder sb, int start, int end, int level)
        {
            foreach (var t in comments.Where(t => t.SpanStart >= start && t.SpanStart < end))
                if (consumed.Add(t.SpanStart)) EmitTriviaComments(new[] { t }, sb, level);
        }

        IEnumerable<StatementSyntax> Statements(StatementSyntax s) =>
            s is BlockSyntax block ? block.Statements : new[] { s };

        void EmitBody(StatementSyntax body, StringBuilder sb, int level)
        {
            if (body is BlockSyntax block)
            {
                var cursor = block.SpanStart;
                foreach (var statement in block.Statements)
                {
                    CommentsBetween(sb, cursor, statement.SpanStart, level);
                    EmitOne(statement, sb, level);
                    cursor = statement.Span.End;
                }
                CommentsBetween(sb, cursor, block.Span.End, level);
            }
            else EmitOne(body, sb, level);
        }

        void EmitIf(IfStatementSyntax conditional, StringBuilder sb, int level, bool firstBranch)
        {
            CommentsBetween(sb, conditional.SpanStart, conditional.Statement.SpanStart, level);
            sb.AppendLine(FormatCondition(conditional.Condition, Indent(level) + (firstBranch ? "if " : "elif "), Indent(level + 1), ":"));
            EmitBody(conditional.Statement, sb, level + 1);
            if (conditional.Else is { } otherwise)
            {
                CommentsBetween(sb, conditional.Statement.Span.End, otherwise.Statement.SpanStart, level);
                if (otherwise.Statement is IfStatementSyntax next) EmitIf(next, sb, level, false);
                else
                {
                    sb.Append(Indent(level)).AppendLine("else:");
                    EmitBody(otherwise.Statement, sb, level + 1);
                }
            }
        }

        void EmitOne(StatementSyntax statement, StringBuilder sb, int level)
        {
            if (statement is IfStatementSyntax conditional)
            {
                EmitIf(conditional, sb, level, true);
                sb.Append(Indent(level)).AppendLine("end");
                return;
            }
            if (statement is BlockSyntax block)
            {
                // A bare C# scope may only be flattened when it contains no
                // declarations whose scope/lifetime would change.
                if (block.Statements.Any(s => s is LocalDeclarationStatementSyntax or LocalFunctionStatementSyntax))
                {
                    diagnostics.Add(new(MigrationUnitStatus.Unsupported, path, StartLine(block), "Bare block contains scoped declarations."));
                    return;
                }
                EmitBody(block, sb, level);
                return;
            }
            if (statement is not (ExpressionStatementSyntax or LocalDeclarationStatementSyntax or ReturnStatementSyntax or EmptyStatementSyntax))
            {
                diagnostics.Add(new(MigrationUnitStatus.Unsupported, path, StartLine(statement), "Unsupported aspect statement: " + statement.Kind()));
                return;
            }
            CommentsBetween(sb, statement.SpanStart, statement.Span.End, level);
            EmitStatements(new[] { statement }, sb, diagnostics, level, false, false);
        }

        ExpressionSyntax Unwrap(ExpressionSyntax e)
        {
            while (e is ParenthesizedExpressionSyntax p) e = p.Expression;
            return e;
        }

        bool MatchRoom(ExpressionSyntax e, out string name, out ExpressionSyntax? guard)
        {
            name = ""; guard = null;
            e = Unwrap(e);
            if (e is BinaryExpressionSyntax and && and.IsKind(SyntaxKind.LogicalAndExpression))
            {
                guard = and.Right;
                e = Unwrap(and.Left);
            }
            if (e is not BinaryExpressionSyntax eq || !eq.IsKind(SyntaxKind.EqualsExpression) ||
                Unwrap(eq.Left) is not IdentifierNameSyntax id || id.Identifier.ValueText != parameter ||
                Unwrap(eq.Right) is not IdentifierNameSyntax room || !roomNames.Contains(room.Identifier.ValueText))
                return false;
            name = room.Identifier.ValueText;
            return true;
        }

        bool RefersToTarget(SyntaxNode node) => node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .Any(n => n.Identifier.ValueText == parameter && !(n.Parent is MemberAccessExpressionSyntax member && member.Name == n));
        var branches = new List<AspectBranch>();
        StatementSyntax? fallback = null;
        var cursorBeforeBranch = location.SpanStart;
        for (IfStatementSyntax? current = first; current != null;)
        {
            if (!MatchRoom(current.Condition, out var name, out var guard) || branches.Any(b => b.Room == name))
                return Fail("Room dispatch must test a unique SEG room identity first, optionally followed by a guard.", StartLine(current));
            if (RefersToTarget(current.Statement) || (guard != null && RefersToTarget(guard)))
                return Fail("Aspect body or guard refers to the C# target parameter; explicit migration required.", StartLine(current));
            var sb = new StringBuilder().AppendLine().Append("    prepare-room");
            if (guard != null) sb.Append(" when ").Append(Nested(guard));
            sb.AppendLine(":");
            CommentsBetween(sb, cursorBeforeBranch, current.Statement.SpanStart, 2);
            EmitBody(current.Statement, sb, 2);
            cursorBeforeBranch = current.Statement.Span.End;
            var next = current.Else?.Statement as IfStatementSyntax;
            if (next == null) fallback = current.Else?.Statement;
            if (next == null && fallback == null)
                CommentsBetween(sb, cursorBeforeBranch, location.Span.End, 2);
            sb.AppendLine("    end");
            branches.Add(new(name, guard, current, sb.ToString()));
            current = next;
        }
        var tail = new StringBuilder();
        if (fallback != null)
        {
            if (RefersToTarget(fallback)) return Fail("Default aspect body refers to the C# target parameter.", StartLine(fallback));
            tail.AppendLine().AppendLine("default-prepare-room:");
            CommentsBetween(tail, cursorBeforeBranch, fallback.SpanStart, 1);
            EmitBody(fallback, tail, 1);
            CommentsBetween(tail, fallback.Span.End, location.Span.End, 1);
            tail.AppendLine("end");
        }
        tail.AppendLine().AppendLine("prepare-dialog:");
        CommentsBetween(tail, location.Span.End, dialog.Body!.SpanStart, 1);
        EmitBody(dialog.Body, tail, 1);
        CommentsBetween(tail, dialog.Body.Span.End, dialog.Span.End, 1);
        tail.AppendLine("end");
        if (diagnostics.Count != 0) return new("", Array.Empty<string>(), 0, diagnostics);
        if (consumed.Count != comments.Length)
            return Fail("Some comments were not associated with a migrated block; refusing to discard them.");

        var newline = roomSource.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string Newlines(string value) => value.Replace("\r\n", "\n").Replace("\n", newline);
        var output = new StringBuilder(roomSource.Text);
        foreach (var branch in branches.OrderByDescending(b => rooms.Single(r => r.Name == b.Room).EndSpan.Start))
        {
            var end = rooms.Single(r => r.Name == branch.Room).EndSpan.Start;
            var lineStart = roomSource.Text.LastIndexOf('\n', Math.Max(0, end - 1)) + 1;
            if (roomSource.Text.Substring(lineStart, end - lineStart).Any(c => !char.IsWhiteSpace(c)))
                return Fail("Room end must be on its own line.");
            output.Insert(lineStart, Newlines(branch.Text));
        }
        if (output.Length != 0 && output[^1] != '\n') output.Append(newline);
        output.Append(Newlines(tail.ToString()));
        var generated = output.ToString();
        var roundTrip = DslParser.Parse(new DslSource(roomSource.Path, generated));
        if (roundTrip.Diagnostics.Count != 0)
            return Fail("Generated aspects failed to parse: " + string.Join("; ", roundTrip.Diagnostics.Select(d => d.Message)));
        var actual = roundTrip.Document.Declarations.OfType<RoomDeclaration>().ToArray();
        if (!actual.Select(r => r.Name).SequenceEqual(rooms.Select(r => r.Name), StringComparer.Ordinal) ||
            actual.Count(r => r.Preparation != null) != branches.Count)
            return Fail("Room identity/order or aspect count mismatch.");
        for (var i = 0; i < rooms.Length; i++)
        {
            if (!actual[i].Properties.Select(p => (p.Name, ((LiteralExpression)p.Value).Value))
                .SequenceEqual(rooms[i].Properties.Select(p => (p.Name, ((LiteralExpression)p.Value).Value))))
                return Fail("Static room properties changed.");
        }
        foreach (var branch in branches)
        {
            var migrated = actual.Single(r => r.Name == branch.Room).Preparation!;
            if ((branch.Guard == null) != (migrated.Condition == null) ||
                (branch.Guard != null && !MigrationVerifier.CompareAspectCondition(branch.Guard, migrated.Condition!)))
                return Fail("Aspect guard round-trip mismatch for " + branch.Room);
            var comparison = MigrationVerifier.CompareAspectBody(Statements(branch.Source.Statement), migrated.Body);
            if (comparison.Status != EquivalenceStatus.Pass)
                return Fail("Aspect body round-trip mismatch for " + branch.Room + ": " + comparison.Detail);
        }
        var actualFallback = roundTrip.Document.Declarations.OfType<DefaultPrepareRoomDeclaration>().SingleOrDefault();
        if ((fallback == null) != (actualFallback == null)) return Fail("Default branch round-trip mismatch.");
        if (fallback != null)
        {
            var check = MigrationVerifier.CompareAspectBody(Statements(fallback), actualFallback!.Body);
            if (check.Status != EquivalenceStatus.Pass) return Fail("Default aspect body mismatch: " + check.Detail);
        }
        var actualDialog = roundTrip.Document.Declarations.OfType<PrepareDialogDeclaration>().Single();
        var dialogCheck = MigrationVerifier.CompareAspectBody(dialog.Body.Statements, actualDialog.Body);
        if (dialogCheck.Status != EquivalenceStatus.Pass) return Fail("Dialog aspect body mismatch: " + dialogCheck.Detail);
        return new(generated, branches.Select(b => b.Room).ToArray(), consumed.Count, diagnostics);
    }
}
