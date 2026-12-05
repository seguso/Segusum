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

public sealed record ObjectiveMigrationOutput(string SegText, IReadOnlyList<string> Objectives, IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

/// <summary>Non-destructive migration of static objective initializers.</summary>
public static class ObjectiveDeclarationMigration
{
    public static ObjectiveMigrationOutput Migrate(string path, string source, string worldId, string className = "World")
    {
        var result = StaticEntityDeclarationMigration.Migrate(path, source, worldId, className, "Objective");
        return new(result.SegText, result.Names, result.Diagnostics);
    }
}

/// <summary>Non-destructive Roslyn migration of a room-only partial world file.</summary>
public static class RoomDeclarationMigration
{
    public static RoomMigrationOutput Migrate(string path, string source, string worldId, string className = "World")
    {
        var result = StaticEntityDeclarationMigration.Migrate(path, source, worldId, className, "Room");
        return new(result.SegText, result.Names, result.Diagnostics);
    }
}

internal sealed record StaticEntityMigrationOutput(string SegText, IReadOnlyList<string> Names, IReadOnlyList<MigrationDiagnostic> Diagnostics);

/// <summary>Shared structural conversion of static entity declarations with string-only properties.</summary>
internal static class StaticEntityDeclarationMigration
{
    private sealed record SourceEvent(int Start, string Text, int Delta, bool Comment = false);
    private sealed record PropertyValue(string Name, string Value);
    private sealed record RoomValue(string Name, IReadOnlyList<PropertyValue> Properties);

    internal static StaticEntityMigrationOutput Migrate(string path, string source, string worldId, string className, string entityType)
    {
        var isRoom = entityType == "Room";
        var keyword = isRoom ? "room" : "objective";
        var idProperty = isRoom ? "roomId" : "serId";
        var requiredProperties = isRoom ? new[] { "roomId", "nameForMap", "whatToSayWhenEnteringRoom" } : new[] { "serId", "nameReadable" };
        bool Supported(string name) => isRoom ? DslRoomSemantics.IsSupported(name) : DslObjectiveSemantics.IsSupported(name);
        var tree = CSharpSyntaxTree.ParseText(source, path: path);
        var root = tree.GetRoot();
        var classes = root.DescendantNodes().OfType<ClassDeclarationSyntax>().ToArray();
        StaticEntityMigrationOutput Fail(string reason, int line = 1) =>
            new("", Array.Empty<string>(), new[] { new MigrationDiagnostic(MigrationUnitStatus.Unsupported, path, line, reason) });
        if (classes.Length != 1 || classes[0].Identifier.ValueText != className ||
            root.ContainsDirectives || tree.GetDiagnostics().Any(x => x.Severity == DiagnosticSeverity.Error))
            return Fail("Expected a parsable " + keyword + "-only partial world class without directives.");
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
                field.Declaration.Type.ToString() != entityType ||
                field.Declaration.Variables.Count != 1)
                return Fail("Unsupported member in " + keyword + "-only migration.", Line(member.SpanStart));
            var variable = field.Declaration.Variables[0];
            var name = variable.Identifier.ValueText;
            if (variable.Identifier.Text != name || !SyntaxFacts.IsValidIdentifier(name) || !names.Add(name))
                return Fail("Invalid or duplicate " + keyword + " field name.", Line(variable.SpanStart));
            if (variable.Initializer?.Value is not ObjectCreationExpressionSyntax creation ||
                creation.Type.ToString() != entityType || creation.ArgumentList?.Arguments.Count > 0 ||
                creation.Initializer is not { } initializer ||
                !initializer.IsKind(SyntaxKind.ObjectInitializerExpression))
                return Fail("Expected a " + entityType + " object initializer.", Line(variable.SpanStart));
            events.Add(new(field.SpanStart, keyword + " " + name + ":", 1));
            var properties = new List<PropertyValue>();
            var propertyNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var expression in initializer.Expressions)
            {
                if (expression is not AssignmentExpressionSyntax assignment || !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
                    assignment.Left is not IdentifierNameSyntax left || !Supported(left.Identifier.ValueText) ||
                    !propertyNames.Add(left.Identifier.ValueText))
                    return Fail("Unknown, duplicate or unsupported " + keyword + " property.", Line(expression.SpanStart));
                var rhs = assignment.Right;
                var translatable = false;
                if (rhs is InvocationExpressionSyntax invocation && invocation.ArgumentList.Arguments.Count == 0 &&
                    invocation.Expression is MemberAccessExpressionSyntax access && access.Name.Identifier.ValueText == "translatable")
                {
                    rhs = access.Expression;
                    translatable = true;
                }
                if (rhs is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.StringLiteralExpression))
                    return Fail(entityType + " property requires a constant string.", Line(expression.SpanStart));
                var propertyName = left.Identifier.ValueText;
                var value = literal.Token.ValueText;
                if (propertyName == idProperty && (translatable || string.IsNullOrWhiteSpace(value) || !ids.Add(value)))
                    return Fail("Invalid or duplicate " + idProperty + ".", Line(expression.SpanStart));
                properties.Add(new(propertyName, value));
                var rendered = Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, true);
                events.Add(new(expression.SpanStart, propertyName + " = " + rendered, 0));
            }
            if (requiredProperties.Any(x => !propertyNames.Contains(x)))
                return Fail("Missing required " + keyword + " property.", Line(field.SpanStart));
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
            return Fail("Generated " + keyword + " declarations failed to parse: " + string.Join("; ", parsed.Diagnostics.Select(x => x.Message)));
        var actual = parsed.Document.Declarations.Select(d => d switch
        {
            RoomDeclaration room when isRoom => new RoomValue(room.Name, room.Properties.Select(p => new PropertyValue(p.Name, ReadValue(p.Value))).ToArray()),
            ObjectiveDeclaration goal when !isRoom => new RoomValue(goal.Name, goal.Properties.Select(p => new PropertyValue(p.Name, ReadValue(p.Value))).ToArray()),
            _ => null
        }).ToArray();
        string ReadValue(DslExpression expression) => DslRoomSemantics.TryGetString(expression, out var literal)
            ? DslLiteralSemantics.Decode(literal) : throw new InvalidOperationException("Expected literal after migration.");
        if (actual.Length != expected.Count || parsed.Document.Declarations.Count != expected.Count)
            return Fail("Entity round-trip declaration count mismatch.");
        for (var i = 0; i < actual.Length; i++)
        {
            if (actual[i] is not { } entity || entity.Name != expected[i].Name || entity.Properties.Count != expected[i].Properties.Count)
                return Fail("Entity round-trip declaration mismatch.");
            for (var j = 0; j < entity.Properties.Count; j++)
            {
                var property = entity.Properties[j];
                var before = expected[i].Properties[j];
                if (property.Name != before.Name || property.Value != before.Value)
                    return Fail("Entity round-trip property mismatch.");
            }
        }
        return new(generated, expected.Select(x => x.Name).ToArray(), Array.Empty<MigrationDiagnostic>());
    }
}
