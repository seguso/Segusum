using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Segusum.Scripting.Core;

namespace Segusum.Scripting.Tooling;

public sealed record RoomMigrationOutput(string SegText, IReadOnlyList<string> Rooms, IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

/// <summary>Non-destructive Roslyn migration of a room-only partial world file.</summary>
public static class RoomDeclarationMigration
{
    private sealed record SourceEvent(int Start, string Text, int Delta, bool Comment = false);
    private sealed record PropertyValue(string Name, string Value, bool Translatable);
    private sealed record RoomValue(string Name, IReadOnlyList<PropertyValue> Properties);

    public static RoomMigrationOutput Migrate(string path, string source, string worldId, string className = "World")
    {
        var tree = CSharpSyntaxTree.ParseText(source, path: path);
        var root = tree.GetRoot();
        var classes = root.DescendantNodes().OfType<ClassDeclarationSyntax>().ToArray();
        RoomMigrationOutput Fail(string reason, int line = 1) =>
            new("", Array.Empty<string>(), new[] { new MigrationDiagnostic(MigrationUnitStatus.Unsupported, path, line, reason) });
        if (classes.Length != 1 || classes[0].Identifier.ValueText != className ||
            root.ContainsDirectives || tree.GetDiagnostics().Any(x => x.Severity == DiagnosticSeverity.Error))
            return Fail("Expected a parsable room-only partial world class without directives.");
        var world = classes[0];
        if (world.Members.Count == 0 || !world.Modifiers.Any(x => x.IsKind(SyntaxKind.PartialKeyword)))
            return Fail("Expected a non-empty partial world class.");
        var expected = new List<RoomValue>();
        var events = new List<SourceEvent>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        int Line(int offset) => tree.GetLineSpan(new Microsoft.CodeAnalysis.Text.TextSpan(offset, 0)).StartLinePosition.Line + 1;
        foreach (var member in world.Members)
        {
            if (member is not FieldDeclarationSyntax field ||
                field.AttributeLists.Count != 0 ||
                field.Modifiers.Any(x => !x.IsKind(SyntaxKind.PrivateKeyword)) ||
                field.Declaration.Type.ToString() != "Room" ||
                field.Declaration.Variables.Count != 1)
                return Fail("Unsupported member in room-only migration.", Line(member.SpanStart));
            var variable = field.Declaration.Variables[0];
            var name = variable.Identifier.ValueText;
            if (variable.Identifier.Text != name || !SyntaxFacts.IsValidIdentifier(name) || !names.Add(name))
                return Fail("Invalid or duplicate room field name.", Line(variable.SpanStart));
            if (variable.Initializer?.Value is not ObjectCreationExpressionSyntax creation ||
                creation.Type.ToString() != "Room" || creation.ArgumentList?.Arguments.Count > 0 ||
                creation.Initializer is not { } initializer ||
                !initializer.IsKind(SyntaxKind.ObjectInitializerExpression))
                return Fail("Expected a Room object initializer.", Line(variable.SpanStart));
            events.Add(new(field.SpanStart, "room " + name + ":", 1));
            var properties = new List<PropertyValue>();
            var propertyNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var expression in initializer.Expressions)
            {
                if (expression is not AssignmentExpressionSyntax assignment || !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
                    assignment.Left is not IdentifierNameSyntax left || !DslRoomSemantics.IsSupported(left.Identifier.ValueText) ||
                    !propertyNames.Add(left.Identifier.ValueText))
                    return Fail("Unknown, duplicate or unsupported room property.", Line(expression.SpanStart));
                var rhs = assignment.Right;
                var translatable = false;
                if (rhs is InvocationExpressionSyntax invocation && invocation.ArgumentList.Arguments.Count == 0 &&
                    invocation.Expression is MemberAccessExpressionSyntax access && access.Name.Identifier.ValueText == "translatable")
                {
                    rhs = access.Expression;
                    translatable = true;
                }
                if (rhs is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.StringLiteralExpression))
                    return Fail("Room property requires a constant string.", Line(expression.SpanStart));
                var propertyName = left.Identifier.ValueText;
                var value = literal.Token.ValueText;
                if (propertyName == "roomId" && (translatable || string.IsNullOrWhiteSpace(value) || !ids.Add(value)))
                    return Fail("Invalid or duplicate roomId.", Line(expression.SpanStart));
                properties.Add(new(propertyName, value, translatable));
                var rendered = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, true);
                events.Add(new(expression.SpanStart, propertyName + " = " + rendered + (translatable ? ".translatable ()" : ""), 0));
            }
            if (new[] { "roomId", "nameForMap", "whatToSayWhenEnteringRoom" }.Any(x => !propertyNames.Contains(x)))
                return Fail("Missing required room property.", Line(field.SpanStart));
            expected.Add(new(name, properties));
            events.Add(new(initializer.CloseBraceToken.SpanStart, "end", -1));
        }
        // Keep all original comments, including disabled declarations, in source order.
        // Fail closed on structured comments that the room grammar cannot preserve.
        foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: false))
        {
            if (trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia))
                events.Add(new(trivia.SpanStart, trivia.ToFullString(), 0, true));
            else if (trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) ||
                     trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))
                return Fail("Documentation comments require explicit migration support.", Line(trivia.SpanStart));
        }
        var sb = new StringBuilder().Append("world ").AppendLine(worldId).AppendLine();
        var indent = 0;
        var orderedEvents = events.OrderBy(x => x.Start).ToArray();
        foreach (var item in orderedEvents)
        {
            if (item.Delta < 0) indent += item.Delta;
            if (item.Delta > 0 && sb.Length > 0) sb.AppendLine();
            sb.Append(new string(' ', indent * 4)).AppendLine(item.Text);
            if (item.Delta > 0) indent += item.Delta;
        }
        var generated = sb.ToString();
        var parsed = DslParser.Parse(new DslSource(path + ".seg", generated));
        if (parsed.Diagnostics.Count != 0)
            return Fail("Generated room declarations failed to parse: " + string.Join("; ", parsed.Diagnostics.Select(x => x.Message)));
        var actual = parsed.Document.Declarations.OfType<RoomDeclaration>().ToArray();
        if (actual.Length != expected.Count || parsed.Document.Declarations.Count != expected.Count)
            return Fail("Room round-trip declaration count mismatch.");
        for (var i = 0; i < actual.Length; i++)
        {
            if (actual[i].Name != expected[i].Name || actual[i].Properties.Count != expected[i].Properties.Count)
                return Fail("Room round-trip declaration mismatch.");
            for (var j = 0; j < actual[i].Properties.Count; j++)
            {
                var property = actual[i].Properties[j];
                var before = expected[i].Properties[j];
                if (property.Name != before.Name ||
                    !DslRoomSemantics.TryGetString(property.Value, out var literal, out var translated) ||
                    DslLiteralSemantics.Decode(literal) != before.Value || translated != before.Translatable)
                    return Fail("Room round-trip property or translation marker mismatch.");
            }
        }
        return new(generated, expected.Select(x => x.Name).ToArray(), Array.Empty<MigrationDiagnostic>());
    }
}
