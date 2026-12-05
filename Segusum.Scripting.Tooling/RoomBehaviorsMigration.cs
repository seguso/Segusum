using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Segusum.Scripting.Core;

namespace Segusum.Scripting.Tooling;

public sealed record RoomBehaviorsMigrationOutput(IReadOnlyList<string> SegFiles, string RemainingNamesCSharp,
    string RemainingCyclesCSharp, int Rooms, int Names, int Cycles, int Handlers, int Helpers,
    IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

public static partial class CSharpToSegTranspiler
{
    private sealed record RoomValueMigration(string Residual, Dictionary<string, string> Blocks,
        Dictionary<string, StatementSyntax> Bodies, Dictionary<string, InvocationExpressionSyntax> Calls);

    /// <summary>Non-destructive preview of a room dispatch migration and SEG handler relocation.</summary>
    public static RoomBehaviorsMigrationOutput MigrateRoomBehaviors(DslSource roomsSource, DslSource handlersSource,
        DslSource namesSource, DslSource cyclesSource, string className = "World")
    {
        var diagnostics = new List<MigrationDiagnostic>();
        RoomBehaviorsMigrationOutput Fail(string reason)
        {
            diagnostics.Add(new(MigrationUnitStatus.Unsupported, roomsSource.Path, 1, reason));
            return new(Array.Empty<string>(), "", "", 0, 0, 0, 0, 0, diagnostics);
        }
        try
        {
            var parsedRooms = DslParser.Parse(roomsSource);
            var parsedHandlers = DslParser.Parse(handlersSource);
            if (parsedRooms.Diagnostics.Count != 0 || parsedHandlers.Diagnostics.Count != 0 ||
                parsedRooms.Document.WorldId == null || parsedRooms.Document.WorldId != parsedHandlers.Document.WorldId)
                return Fail("Expected two valid SEG documents for the same world.");
            var rooms = parsedRooms.Document.Declarations.OfType<RoomDeclaration>().ToArray();
            if (rooms.Length == 0 || rooms.Any(r => r.DynamicName != null || r.RoomCycle != null || r.RoomChanged != null) ||
                rooms.Select(r => r.Name).Distinct(StringComparer.Ordinal).Count() != rooms.Length)
                return Fail("Expected unique room declarations without the new behavior blocks.");
            var roomNames = rooms.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
            var allHandlers = parsedHandlers.Document.Declarations.OfType<HandlerDeclaration>().ToArray();
            var handlers = allHandlers.Where(h => h.Kind == "room-changed").ToArray();
            var otherHandlers = allHandlers.Where(h => h.Kind != "room-changed").ToArray();
            var helpers = parsedHandlers.Document.Declarations.OfType<FunctionDeclaration>().ToArray();
            if (handlers.Any(h => h.Kind != "room-changed" || !roomNames.Contains(h.First)) ||
                handlers.Select(h => h.First).Distinct(StringComparer.Ordinal).Count() != handlers.Length ||
                parsedHandlers.Document.Declarations.Count != allHandlers.Length + helpers.Length)
                return Fail("Expected unique room-changed handlers targeting declared rooms, plus helper functions.");
            if (!parsedHandlers.Document.Declarations.Take(allHandlers.Length).SequenceEqual(allHandlers) ||
                !parsedRooms.Document.Declarations.Take(rooms.Length).SequenceEqual(rooms))
                return Fail("Expected room/handler declarations before the trailing world declarations/helpers.");

            var names = ExtractRoomValueMigration(namesSource, "dynamicRoomName", "string", "dynamic-name", roomNames, className, diagnostics);
            var cycles = ExtractRoomValueMigration(cyclesSource, "getRoomCycle", "Cycle", "room-cycle", roomNames, className, diagnostics);
            if (diagnostics.Count != 0) return Fail("C# dispatch conversion was incomplete.");

            // Preserve all source text between SEG declarations. Indent only the
            // handler body, not the contents of multiline quoted tokens.
            int LineStart(string source, int index) => source.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
            int AfterLine(string source, int index)
            {
                var next = source.IndexOf('\n', index);
                return next < 0 ? source.Length : next + 1;
            }
            int HeaderEnd(DslSource source)
            {
                var newline = source.Text.IndexOf('\n');
                if (newline < 0) throw new InvalidOperationException("Missing world header line.");
                return newline + 1;
            }
            var tokens = DslLexer.Lex(handlersSource, new List<DslDiagnostic>());
            var multilineStrings = tokens.Where(t => t.Kind == DslTokenKind.String && t.Text.Contains('\n'))
                .Select(t => t.Span).ToArray();
            var handlerBlocks = new Dictionary<string, string>(StringComparer.Ordinal);
            var handlerCursor = HeaderEnd(handlersSource);
            var globalHandlerSegments = new List<string>();
            foreach (var handler in allHandlers)
            {
                var start = LineStart(handlersSource.Text, handler.Span.Start);
                var headerEnd = AfterLine(handlersSource.Text, handler.Span.Start);
                var end = AfterLine(handlersSource.Text, handler.EndSpan.Start);
                if (start < handlerCursor || handler.EndSpan.Start < headerEnd)
                    return Fail("Room-changed header/end must be on separate lines.");
                if (handler.Kind != "room-changed")
                {
                    globalHandlerSegments.Add(handlersSource.Text.Substring(handlerCursor, end - handlerCursor));
                    handlerCursor = end;
                    continue;
                }
                var header = handlersSource.Text.Substring(start, headerEnd - start);
                var expected = "room-changed " + handler.First + ":";
                if (!header.TrimStart().StartsWith(expected, StringComparison.Ordinal))
                    return Fail("Unsupported room-changed header.");
                var builder = new StringBuilder().AppendLine();
                void AppendIndented(int from, int to)
                {
                    for (var pos = from; pos < to;)
                    {
                        var next = Math.Min(AfterLine(handlersSource.Text, pos), to);
                        var line = handlersSource.Text.Substring(pos, next - pos);
                        if (!multilineStrings.Any(span => pos > span.Start && pos < span.Start + span.Length) &&
                            line.TrimEnd('\r', '\n').Length != 0) builder.Append("    ");
                        builder.Append(line);
                        pos = next;
                    }
                }
                AppendIndented(handlerCursor, start);
                // Replace just the header target; retain inline header comments.
                builder.Append("    room-changed:").Append(header.TrimStart().Substring(expected.Length));
                AppendIndented(headerEnd, end);
                handlerBlocks.Add(handler.First, builder.ToString());
                handlerCursor = end;
            }
            var helperSegments = new List<string>();
            var helperCursor = handlerCursor;
            for (var i = 0; i < helpers.Length; i++)
            {
                var end = i + 1 < helpers.Length ? LineStart(handlersSource.Text, helpers[i + 1].Span.Start) : handlersSource.Text.Length;
                helperSegments.Add(handlersSource.Text.Substring(helperCursor, end - helperCursor));
                helperCursor = end;
            }
            if (helpers.Length == 0 && handlerCursor < handlersSource.Text.Length)
                helperSegments.Add(handlersSource.Text.Substring(handlerCursor));

            var roomSegments = new List<string>();
            var roomCursor = HeaderEnd(roomsSource);
            foreach (var room in rooms)
            {
                var endLine = LineStart(roomsSource.Text, room.EndSpan.Start);
                var after = AfterLine(roomsSource.Text, room.EndSpan.Start);
                if (endLine < roomCursor) return Fail("Invalid room block boundary.");
                var builder = new StringBuilder(roomsSource.Text.Substring(roomCursor, endLine - roomCursor));
                if (names.Blocks.TryGetValue(room.Name, out var nameBlock)) builder.Append(nameBlock);
                if (cycles.Blocks.TryGetValue(room.Name, out var cycleBlock)) builder.Append(cycleBlock);
                if (handlerBlocks.TryGetValue(room.Name, out var handlerBlock)) builder.Append(handlerBlock);
                builder.Append(roomsSource.Text.Substring(endLine, after - endLine));
                roomSegments.Add(builder.ToString());
                roomCursor = after;
            }
            var worldTail = roomsSource.Text.Substring(roomCursor);
            // Split rooms and helper definitions into contiguous groups. Keep
            // both original relative orders; no declaration is split.
            List<string>[] Partition(List<string> segments)
            {
                var groups = new[] { new List<string>(), new List<string>(), new List<string>() };
                var total = segments.Sum(s => (long)s.Count(c => c == '\n') + 1);
                long consumed = 0; int part = 0;
                foreach (var segment in segments)
                {
                    groups[part].Add(segment);
                    consumed += segment.Count(c => c == '\n') + 1;
                    if (part < 2 && consumed * 3 >= total * (part + 1)) part++;
                }
                return groups;
            }
            var roomGroups = Partition(roomSegments);
            var helperGroups = Partition(helperSegments);
            var outputs = Enumerable.Range(0, 3).Select(i =>
                "world " + parsedRooms.Document.WorldId + "\n\n" + string.Join("\n", roomGroups[i]) +
                (i == 2 ? "\n" + worldTail + "\n" + string.Join("\n", globalHandlerSegments) : "") + "\n\n" + string.Join("\n", helperGroups[i]) + "\n").ToArray();

            var roundTrips = outputs.Select((s, i) => DslParser.Parse(new DslSource("Rooms" + (i + 1) + ".seg", s))).ToArray();
            if (roundTrips.Any(p => p.Diagnostics.Count != 0))
                return Fail("Migrated SEG failed to parse: " + string.Join("; ", roundTrips.SelectMany(p => p.Diagnostics).Take(5).Select(d => d.Message)));
            var declarations = roundTrips.SelectMany(p => p.Document.Declarations).ToArray();
            var actualRooms = declarations.OfType<RoomDeclaration>().ToArray();
            if (!actualRooms.Select(r => r.Name).SequenceEqual(rooms.Select(r => r.Name), StringComparer.Ordinal))
                return Fail("Room identity/order changed.");
            string Canon(object? value) => SegDocumentMerger.Canonical(value);
            for (var i = 0; i < rooms.Length; i++)
            {
                var actual = actualRooms[i];
                if (Canon(actual with { DynamicName = null, RoomCycle = null, RoomChanged = null }) != Canon(rooms[i]))
                    return Fail("Existing room data/preparation changed: " + actual.Name);
                var originalHandler = handlers.FirstOrDefault(h => h.First == actual.Name);
                if (Canon(actual.RoomChanged is { } h ? h with { IsRoomMember = false } : null) != Canon(originalHandler))
                    return Fail("Room-changed handler AST changed: " + actual.Name);
                if ((actual.DynamicName != null) != names.Blocks.ContainsKey(actual.Name) ||
                    (actual.RoomCycle != null) != cycles.Blocks.ContainsKey(actual.Name))
                    return Fail("Room value block count changed.");
                if (actual.DynamicName != null)
                {
                    var check = MigrationVerifier.CompareAspectBody(RoomValueStatements(names.Bodies[actual.Name]), actual.DynamicName.Body);
                    if (check.Status != EquivalenceStatus.Pass) return Fail("Dynamic name mismatch: " + actual.Name + ": " + check.Detail);
                }
                if (actual.RoomCycle != null)
                {
                    if (actual.RoomCycle.Body.Count != 1 || actual.RoomCycle.Body[0] is not ReturnStatement ret ||
                        ret.Expression is not CallExpression call || !SameRoomCycleCall(cycles.Calls[actual.Name], call))
                        return Fail("Room cycle call/argument mismatch: " + actual.Name);
                }
            }
            if (!declarations.OfType<FunctionDeclaration>().Select(Canon).SequenceEqual(helpers.Select(Canon), StringComparer.Ordinal))
                return Fail("Helper declarations changed.");
            if (!declarations.OfType<HandlerDeclaration>().Select(Canon).SequenceEqual(otherHandlers.Select(Canon), StringComparer.Ordinal))
                return Fail("Non-room handlers changed.");
            if (!declarations.Where(d => d is not RoomDeclaration && d is not FunctionDeclaration && d is not HandlerDeclaration).Select(Canon)
                .SequenceEqual(parsedRooms.Document.Declarations.Where(d => d is not RoomDeclaration).Select(Canon), StringComparer.Ordinal))
                return Fail("Existing world declarations changed.");
            return new(outputs, names.Residual, cycles.Residual, rooms.Length, names.Blocks.Count, cycles.Blocks.Count,
                handlers.Length, helpers.Length, diagnostics);
        }
        catch (InvalidOperationException ex) { return Fail(ex.Message); }
    }

    private static IEnumerable<StatementSyntax> RoomValueStatements(StatementSyntax s)
        => s is BlockSyntax b ? b.Statements : new[] { s };

    private static bool SameRoomCycleCall(InvocationExpressionSyntax source, CallExpression target)
    {
        if (source.Expression is not IdentifierNameSyntax id || id.Identifier.ValueText != target.Name ||
            target.Receiver != null || source.ArgumentList.Arguments.Count != target.Arguments.Count)
            return false;
        for (var i = 0; i < target.Arguments.Count; i++)
        {
            var original = source.ArgumentList.Arguments[i];
            var migrated = target.Arguments[i];
            if (original.NameColon?.Name.Identifier.ValueText != migrated.Name ||
                !MigrationVerifier.CompareAspectCondition(original.Expression, migrated.Expression))
                return false;
        }
        return true;
    }

    private static RoomValueMigration ExtractRoomValueMigration(DslSource source, string methodName, string type, string blockName,
        HashSet<string> rooms, string className, List<MigrationDiagnostic> diagnostics)
    {
        var tree = CSharpSyntaxTree.ParseText(source.Text, path: source.Path);
        var root = tree.GetRoot();
        if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new InvalidOperationException("C# source has syntax errors: " + source.Path);
        var methods = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(m => m.Identifier.ValueText == methodName && m.Parent is ClassDeclarationSyntax c && c.Identifier.ValueText == className).ToArray();
        if (methods.Length != 1) throw new InvalidOperationException("Expected one " + methodName + " method.");
        var method = methods[0];
        if (method.Body == null || method.ContainsDirectives || method.AttributeLists.Count != 0 ||
            !method.Modifiers.Any(m => m.IsKind(SyntaxKind.OverrideKeyword)) || method.ReturnType.ToString() != type ||
            method.ParameterList.Parameters.Count != 1 || method.ParameterList.Parameters[0].Type?.ToString() != "Room")
            throw new InvalidOperationException("Unsupported " + methodName + " signature.");
        var parameter = method.ParameterList.Parameters[0].Identifier.ValueText;
        var body = method.Body.Statements;
        string? switchHelper = null;
        if (body.Count == 2 && body[0] is LocalDeclarationStatementSyntax local &&
            local.Declaration.Variables.Count == 1 && local.Declaration.Variables[0].Initializer?.Value is ObjectCreationExpressionSyntax creation &&
            creation.Type.ToString() == "SwitchHelper" && creation.ArgumentList?.Arguments.Count == 0 && creation.Initializer == null)
            switchHelper = local.Declaration.Variables[0].Identifier.ValueText;
        if (body.Count != (switchHelper == null ? 1 : 2) || body[body.Count - 1] is not IfStatementSyntax first)
            throw new InvalidOperationException("Expected a single room dispatch chain in " + methodName);
        var comments = method.DescendantTrivia().Where(t => IsComment(t) && t.SpanStart >= method.SpanStart && t.Span.End <= method.Span.End)
            .OrderBy(t => t.SpanStart).ToArray();
        var consumed = new HashSet<int>();
        void Comments(StringBuilder sb, int start, int end, int level)
        {
            foreach (var t in comments.Where(t => t.SpanStart >= start && t.SpanStart < end))
                if (consumed.Add(t.SpanStart)) EmitTriviaComments(new[] { t }, sb, level);
        }
        void EmitBody(StatementSyntax statement, StringBuilder sb, int level)
        {
            if (statement is BlockSyntax b)
            {
                var cursor = b.SpanStart;
                foreach (var child in b.Statements)
                {
                    Comments(sb, cursor, child.SpanStart, level);
                    EmitBody(child, sb, level);
                    cursor = child.Span.End;
                }
                Comments(sb, cursor, b.Span.End, level);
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
                Comments(sb, ret.SpanStart, ret.Span.End, level);
                EmitStatements(new[] { ret }, sb, diagnostics, level, false, false);
            }
            else throw new InvalidOperationException("Unsupported dynamic-name statement at line " + StartLine(statement));
        }
        string MatchRoom(ExpressionSyntax condition)
        {
            if (switchHelper == null && condition is BinaryExpressionSyntax eq && eq.IsKind(SyntaxKind.EqualsExpression) &&
                eq.Left is IdentifierNameSyntax target && target.Identifier.ValueText == parameter && eq.Right is IdentifierNameSyntax id)
                return id.Identifier.ValueText;
            if (switchHelper != null && condition is InvocationExpressionSyntax call &&
                call.Expression is MemberAccessExpressionSyntax member && member.Name.Identifier.ValueText == "equals" &&
                member.Expression is IdentifierNameSyntax helper && helper.Identifier.ValueText == switchHelper &&
                call.ArgumentList.Arguments.Count == 2 && call.ArgumentList.Arguments[0].Expression is IdentifierNameSyntax target2 &&
                target2.Identifier.ValueText == parameter && call.ArgumentList.Arguments[1].Expression is IdentifierNameSyntax id2)
                return id2.Identifier.ValueText;
            throw new InvalidOperationException("Unsupported room dispatch at line " + StartLine(condition));
        }

        var blocks = new Dictionary<string, string>(StringComparer.Ordinal);
        var bodies = new Dictionary<string, StatementSyntax>(StringComparer.Ordinal);
        var calls = new Dictionary<string, InvocationExpressionSyntax>(StringComparer.Ordinal);
        var previous = method.SpanStart;
        for (IfStatementSyntax? branch = first; branch != null; branch = branch.Else?.Statement as IfStatementSyntax)
        {
            var room = MatchRoom(branch.Condition);
            if (!rooms.Contains(room) || blocks.ContainsKey(room))
                throw new InvalidOperationException("Unknown or duplicate room in " + methodName + ": " + room);
            if (branch.Statement.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(n =>
                n.Identifier.ValueText == parameter || (switchHelper != null && n.Identifier.ValueText == switchHelper)))
                throw new InvalidOperationException("Room body refers to dispatch context: " + room);
            var builder = new StringBuilder().AppendLine().Append("    ").Append(blockName).AppendLine(":");
            Comments(builder, previous, branch.Statement.SpanStart, 2);
            bodies.Add(room, branch.Statement);
            if (type == "Cycle")
            {
                var statements = RoomValueStatements(branch.Statement).ToArray();
                InvocationExpressionSyntax? invocation = null;
                if (statements.Length == 1 && statements[0] is ReturnStatementSyntax direct)
                    invocation = direct.Expression as InvocationExpressionSyntax;
                else if (statements.Length == 2 && statements[0] is LocalDeclarationStatementSyntax declaration &&
                    declaration.Declaration.Variables.Count == 1 &&
                    declaration.Declaration.Type.ToString() is "var" or "Cycle" &&
                    statements[1] is ReturnStatementSyntax { Expression: IdentifierNameSyntax returned } &&
                    returned.Identifier.ValueText == declaration.Declaration.Variables[0].Identifier.ValueText)
                    invocation = declaration.Declaration.Variables[0].Initializer?.Value as InvocationExpressionSyntax;
                if (invocation == null || invocation.Expression is not IdentifierNameSyntax ||
                    invocation.ArgumentList.Arguments.Any(a => a.RefKindKeyword.RawKind != 0))
                    throw new InvalidOperationException("Unsupported cycle body at line " + StartLine(branch));
                Comments(builder, branch.Statement.SpanStart, branch.Statement.Span.End, 2);
                builder.Append("        ret ").AppendLine(Nested(invocation));
                calls.Add(room, invocation);
            }
            else EmitBody(branch.Statement, builder, 2);
            previous = branch.Statement.Span.End;
            if (branch.Else?.Statement is not IfStatementSyntax)
            {
                var fallback = branch.Else?.Statement;
                if (fallback == null || RoomValueStatements(fallback).ToArray() is not [ReturnStatementSyntax { Expression: LiteralExpressionSyntax literal }] ||
                    !literal.IsKind(SyntaxKind.NullLiteralExpression))
                    throw new InvalidOperationException("Expected explicit return null fallback.");
                Comments(builder, previous, method.Span.End, 2);
            }
            builder.AppendLine("    end");
            blocks.Add(room, builder.ToString());
        }
        if (consumed.Count != comments.Length)
            throw new InvalidOperationException("Unassociated C# comments in " + methodName);
        var residual = source.Text.Remove(method.SpanStart, method.Span.Length);
        if (CSharpSyntaxTree.ParseText(residual).GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new InvalidOperationException("Removing " + methodName + " created invalid C#.");
        return new(residual, blocks, bodies, calls);
    }
}
