using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Segusum.Scripting.Core;

namespace Segusum.Scripting.Tooling;

public sealed record ObjectMigrationOutput(IReadOnlyDictionary<string, string> SegFiles, string RemainingCSharp,
    int ObjectCount, int CharacterCount, IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

public sealed record VisualMigrationOutput(IReadOnlyDictionary<string, string> SegFiles, string RemainingCSharp,
    int AspectCount, int AlternatePositionCount, IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

public sealed record NamedCutsceneIdMigrationOutput(IReadOnlyDictionary<string, string> SegFiles, string RemainingCSharp,
    int Count, IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

public sealed record TextEntityMigrationOutput(IReadOnlyDictionary<string, string> SegFiles, string RemainingCSharp,
    int ExplanationCount, int TextInputCount, IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

/// <summary>Selective, non-destructive migration of static world entity metadata.</summary>
public static class ObjectDeclarationMigration
{
    private enum Family { Objects, Visuals, TextEntities, NamedCutscenes }
    private sealed record Property(string Name, string Kind, string Value, string Rendered);
    private sealed record Event(int Position, string Text, int Delta);
    private sealed record Entity(string Name, string Type, IReadOnlyList<Property> Properties, string Text, TextSpan Removal);
    private sealed record SelectiveResult(IReadOnlyDictionary<string, string> SegFiles, string RemainingCSharp,
        int FirstCount, int SecondCount, IReadOnlyList<MigrationDiagnostic> Diagnostics);

    public static ObjectMigrationOutput Migrate(string path, string source, string worldId, string className = "World")
    {
        var result = MigrateCore(path, source, worldId, className, Family.Objects);
        return new(result.SegFiles, result.RemainingCSharp, result.FirstCount, result.SecondCount, result.Diagnostics);
    }

    public static VisualMigrationOutput MigrateVisuals(string path, string source, string worldId, string className = "World")
    {
        var result = MigrateCore(path, source, worldId, className, Family.Visuals);
        return new(result.SegFiles, result.RemainingCSharp, result.FirstCount, result.SecondCount, result.Diagnostics);
    }

    public static TextEntityMigrationOutput MigrateTextEntities(string path, string source, string worldId, string className = "World")
    {
        var result = MigrateCore(path, source, worldId, className, Family.TextEntities);
        return new(result.SegFiles, result.RemainingCSharp, result.FirstCount, result.SecondCount, result.Diagnostics);
    }

    public static NamedCutsceneIdMigrationOutput MigrateNamedCutsceneIds(string path, string source, string worldId, string className = "World")
    {
        var result = MigrateCore(path, source, worldId, className, Family.NamedCutscenes);
        return new(result.SegFiles, result.RemainingCSharp, result.FirstCount, result.Diagnostics);
    }

    private static SelectiveResult MigrateCore(string path, string source, string worldId, string className, Family family)
    {
        var visuals = family == Family.Visuals;
        var textEntities = family == Family.TextEntities;
        var namedCutscenes = family == Family.NamedCutscenes;
        bool SelectedType(string type) => family switch
        {
            Family.Visuals => type is "Aspect" or "AlternatePosition",
            Family.TextEntities => type is "Explanation" or "ExplanationWithCont" or "TextInput",
            Family.NamedCutscenes => type == "NamedCutSceneId",
            _ => type is "LogicObj" or "Character"
        };
        bool Supported(string name) => namedCutscenes ? name is "serId" or "titleUntranslated" :
            visuals ? name == "serId" : DslObjectSemantics.IsSupported(name);
        bool StringProperty(string name) => namedCutscenes ? Supported(name) :
            visuals ? name == "serId" : DslObjectSemantics.IsStringProperty(name);
        bool Translatable(string name) => namedCutscenes ? name == "titleUntranslated" :
            !visuals && DslObjectSemantics.IsTranslatable(name);
        string Keyword(string type) => type switch
        {
            "Aspect" => "aspect", "AlternatePosition" => "alternate-position",
            "NamedCutSceneId" => "named-cutscene-id",
            "Explanation" => "explanation", "ExplanationWithCont" => "explanation-with-cont", "TextInput" => "text-input",
            "Character" => "character", _ => "object"
        };
        var tree = CSharpSyntaxTree.ParseText(source, path: path);
        var root = tree.GetRoot();
        SelectiveResult Fail(string reason, int offset = 0) => new(
            new Dictionary<string, string>(), source, 0, 0,
            new[] { new MigrationDiagnostic(MigrationUnitStatus.Unsupported, path,
                tree.GetLineSpan(new TextSpan(offset, 0)).StartLinePosition.Line + 1, reason) });
        var classes = root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(x => x.Identifier.ValueText == className).ToArray();
        if (classes.Length != 1 || root.ContainsDirectives ||
            tree.GetDiagnostics().Any(x => x.Severity == DiagnosticSeverity.Error))
            return Fail("Expected a parsable world class without preprocessor directives.");
        var world = classes[0];
        if (!world.Modifiers.Any(x => x.IsKind(SyntaxKind.PartialKeyword)))
            return Fail("Expected a partial world class.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<(string Domain, string Id)>();
        var entities = new List<Entity>();
        var movedComments = new List<string>();
        foreach (var field in world.Members.OfType<FieldDeclarationSyntax>())
        {
            var type = field.Declaration.Type.ToString();
            if (!SelectedType(type)) continue;
            if (field.AttributeLists.Count != 0 || field.Modifiers.Any(x => !x.IsKind(SyntaxKind.PrivateKeyword)) ||
                field.Declaration.Variables.Count != 1)
                return Fail("Unsupported selected entity field declaration.", field.SpanStart);
            var variable = field.Declaration.Variables[0];
            var name = variable.Identifier.ValueText;
            if (variable.Identifier.Text != name || !SyntaxFacts.IsValidIdentifier(name) || !names.Add(name))
                return Fail("Invalid or duplicate entity field name.", variable.SpanStart);
            var events = new List<Event> { new(field.SpanStart, Keyword(type) + " " + name + ":", 1) };
            var properties = new List<Property>();
            var propertyNames = new HashSet<string>(StringComparer.Ordinal);
            if (textEntities)
            {
                if (variable.Initializer?.Value is not BaseObjectCreationExpressionSyntax constructor ||
                    (constructor is ObjectCreationExpressionSyntax explicitCreation && explicitCreation.Type.ToString() != type) ||
                    constructor.Initializer != null || constructor.ArgumentList is not { } arguments)
                    return Fail("Expected a constructor-only text entity initializer.", variable.SpanStart);
                var keyword = Keyword(type);
                var parameterNames = DslTextEntitySemantics.Properties(keyword);
                var seenNamed = false;
                for (var i = 0; i < arguments.Arguments.Count; i++)
                {
                    var argument = arguments.Arguments[i];
                    if (argument.RefKindKeyword.RawKind != 0)
                        return Fail("Unsupported ref/out constructor argument.", argument.SpanStart);
                    string propertyName;
                    if (argument.NameColon != null)
                    {
                        // The explanation constructors are migrated positionally;
                        // TextInput's named arguments match the approved SEG names.
                        if (type != "TextInput") return Fail("Named explanation constructor arguments are unsupported.", argument.SpanStart);
                        seenNamed = true;
                        propertyName = argument.NameColon.Name.Identifier.ValueText;
                    }
                    else
                    {
                        if (seenNamed || i >= parameterNames.Count)
                            return Fail("Unsupported constructor argument ordering or arity.", argument.SpanStart);
                        propertyName = parameterNames[i];
                    }
                    if (!DslTextEntitySemantics.IsSupported(keyword, propertyName) || !propertyNames.Add(propertyName))
                        return Fail("Unknown or duplicate constructor argument.", argument.SpanStart);
                    var rhs = argument.Expression;
                    var translated = false;
                    if (rhs is InvocationExpressionSyntax invocation && invocation.ArgumentList.Arguments.Count == 0 &&
                        invocation.Expression is MemberAccessExpressionSyntax method && method.Name.Identifier.ValueText == "translatable")
                    {
                        rhs = method.Expression;
                        translated = true;
                    }
                    // Do not silently change a deliberately untranslated literal.
                    if (translated != DslTextEntitySemantics.IsTranslatable(keyword, propertyName))
                        return Fail("Unexpected translation marker on " + propertyName + ".", argument.SpanStart);
                    if (rhs is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.StringLiteralExpression))
                        return Fail("Expected a constant string constructor argument.", argument.SpanStart);
                    var value = literal.Token.ValueText;
                    if (propertyName == "serId" && (string.IsNullOrWhiteSpace(value) || !ids.Add((type, value))))
                        return Fail("Invalid or duplicate serId.", argument.SpanStart);
                    var property = new Property(propertyName, "string", value, Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, true));
                    properties.Add(property);
                    events.Add(new(argument.SpanStart, property.Name + " = " + property.Rendered, 0));
                }
                if (DslTextEntitySemantics.RequiredProperties(keyword).Any(required => !propertyNames.Contains(required)))
                    return Fail("Missing required constructor argument.", field.SpanStart);
                events.Add(new(arguments.CloseParenToken.SpanStart, "end", -1));
            }
            else
            {
                if (variable.Initializer?.Value is not ObjectCreationExpressionSyntax creation ||
                    creation.Type.ToString() != type || creation.ArgumentList?.Arguments.Count > 0 ||
                    creation.Initializer is not { } initializer || !initializer.IsKind(SyntaxKind.ObjectInitializerExpression))
                    return Fail("Expected a parameterless object initializer.", variable.SpanStart);
                foreach (var expression in initializer.Expressions)
                {
                    if (expression is not AssignmentExpressionSyntax assignment || !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) ||
                        assignment.Left is not IdentifierNameSyntax left || !Supported(left.Identifier.ValueText) ||
                        !propertyNames.Add(left.Identifier.ValueText))
                        return Fail("Unknown, duplicate or unsupported object property.", expression.SpanStart);
                    var propertyName = left.Identifier.ValueText;
                    var rhs = assignment.Right;
                    var translated = false;
                    if (rhs is InvocationExpressionSyntax invocation && invocation.ArgumentList.Arguments.Count == 0 &&
                        invocation.Expression is MemberAccessExpressionSyntax method && method.Name.Identifier.ValueText == "translatable")
                    {
                        rhs = method.Expression;
                        translated = true;
                    }
                    if ((translated && !Translatable(propertyName)) || (namedCutscenes && translated != Translatable(propertyName)))
                        return Fail("Unexpected translation marker on non-text property.", expression.SpanStart);
                    Property? property = null;
                    if (rhs is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression) &&
                        StringProperty(propertyName))
                    {
                        var value = literal.Token.ValueText;
                        var idProperty = visuals || namedCutscenes ? "serId" : "loId";
                        if (propertyName == idProperty && (string.IsNullOrWhiteSpace(value) || !ids.Add((visuals || namedCutscenes ? type : "LogicObj", value))))
                            return Fail("Invalid or duplicate " + idProperty + ".", expression.SpanStart);
                        if (namedCutscenes && string.IsNullOrWhiteSpace(value))
                            return Fail("Named cutscene metadata must not be empty.", expression.SpanStart);
                        property = new(namedCutscenes && propertyName == "titleUntranslated" ? "title" : propertyName,
                            "string", value, Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, true));
                    }
                    else if (!StringProperty(propertyName) && rhs is LiteralExpressionSyntax boolean &&
                             (boolean.IsKind(SyntaxKind.TrueLiteralExpression) || boolean.IsKind(SyntaxKind.FalseLiteralExpression)))
                        property = new(propertyName, "bool", boolean.Token.ValueText, boolean.Token.Text);
                    else if (!StringProperty(propertyName) &&
                             TryInteger(rhs, out var number))
                    {
                        var value = number.ToString(CultureInfo.InvariantCulture);
                        property = new(propertyName, "number", value, value);
                    }
                    else if (!StringProperty(propertyName) && rhs is MemberAccessExpressionSyntax access &&
                             access.Expression is IdentifierNameSyntax enumName && access.Name is IdentifierNameSyntax enumMember)
                    {
                        var value = enumName.Identifier.ValueText + "." + enumMember.Identifier.ValueText;
                        property = new(propertyName, "enum", value, value);
                    }
                    if (property == null) return Fail("Unsupported constant initializer for " + propertyName + ".", expression.SpanStart);
                    properties.Add(property);
                    events.Add(new(expression.SpanStart, property.Name + " = " + property.Rendered, 0));
                }
                if (namedCutscenes && (!propertyNames.Contains("serId") || !propertyNames.Contains("titleUntranslated")))
                    return Fail("NamedCutSceneId requires serId and translated title.", field.SpanStart);
                if (!namedCutscenes && (visuals ? !propertyNames.Contains("serId") : !propertyNames.Contains("name") || !propertyNames.Contains("loId")))
                    return Fail(visuals ? "Aspect/alternate-position requires serId." : "Object/character requires name and loId.", field.SpanStart);
                events.Add(new(initializer.CloseBraceToken.SpanStart, "end", -1));
            }
            // Move the field's own trivia, including directly adjacent leading comments.
            // Detached historical sections remain in the residual C# file.
            var start = field.SpanStart;
            var leading = field.GetLeadingTrivia();
            var last = leading.Count - 1;
            var newlineCount = 0;
            for (var i = last; i >= 0; i--)
            {
                var trivia = leading[i];
                if (trivia.IsKind(SyntaxKind.EndOfLineTrivia)) { if (++newlineCount > 1) break; }
                else if (trivia.IsKind(SyntaxKind.WhitespaceTrivia)) { }
                else if (IsComment(trivia)) { start = trivia.FullSpan.Start; newlineCount = 0; }
                else break;
            }
            // Do not move indentation from a different field or from detached trivia.
            var removal = TextSpan.FromBounds(start, field.FullSpan.End);
            foreach (var trivia in field.DescendantTrivia(descendIntoTrivia: false).Where(t => removal.Contains(t.Span)))
            {
                if (IsComment(trivia))
                {
                    movedComments.Add(trivia.ToFullString());
                    events.Add(new(trivia.SpanStart, trivia.ToFullString(), 0));
                }

            }
            var sb = new StringBuilder();
            var indent = 0;
            foreach (var item in events.OrderBy(x => x.Position))
            {
                if (item.Delta < 0) indent += item.Delta;
                sb.Append(' ', indent * 4).Append(item.Text);
                if (!item.Text.EndsWith("\n", StringComparison.Ordinal)) sb.AppendLine();
                if (item.Delta > 0) indent += item.Delta;
            }
            entities.Add(new(name, type, properties, sb.ToString(), removal));
        }
        if (entities.Count == 0) return Fail("No selected entity declarations found.");
        var remaining = new StringBuilder(source);
        foreach (var entity in entities.OrderByDescending(x => x.Removal.Start))
            remaining.Remove(entity.Removal.Start, entity.Removal.Length);
        var residualTree = CSharpSyntaxTree.ParseText(remaining.ToString(), path: path);
        if (residualTree.GetDiagnostics().Any(x => x.Severity == DiagnosticSeverity.Error))
            return Fail("Residual C# failed to parse.");
        var residualWorld = residualTree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Single(x => x.Identifier.ValueText == className);
        var retainedMembers = world.Members.Where(m => m is not FieldDeclarationSyntax f ||
            !SelectedType(f.Declaration.Type.ToString())).ToArray();
        if (retainedMembers.Length != residualWorld.Members.Count ||
            retainedMembers.Where((m, i) => !SyntaxFactory.AreEquivalent(m, residualWorld.Members[i])).Any())
            return Fail("Residual C# member equivalence failed.");
        // Every original ordinary comment must occur exactly once in the
        // residual source or in a moved declaration, including disabled code.
        // Compare comment text rather than line positions (formatting changes).
        var beforeComments = root.DescendantTrivia(descendIntoTrivia: false).Where(IsComment)
            .Select(t => t.ToFullString()).OrderBy(x => x, StringComparer.Ordinal);
        var afterComments = residualTree.GetRoot().DescendantTrivia(descendIntoTrivia: false).Where(IsComment)
            .Select(t => t.ToFullString()).Concat(movedComments).OrderBy(x => x, StringComparer.Ordinal);
        if (!beforeComments.SequenceEqual(afterComments, StringComparer.Ordinal))
            return Fail("Comment ownership audit failed.");
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        bool AddFile(string name, Entity[] selected)
        {
            if (selected.Length == 0) return true;
            var seg = "world " + worldId + "\n\n" + string.Join("\n", selected.Select(x => x.Text));
            var parsed = DslParser.Parse(new DslSource(name, seg));
            if (parsed.Diagnostics.Count != 0 || parsed.Document.Declarations.Count != selected.Length) return false;
            for (var i = 0; i < selected.Length; i++)
            {
                var expected = selected[i];
                string actualName, actualType;
                (string Name, DslExpression Value)[] properties;
                switch (parsed.Document.Declarations[i])
                {
                    case TextEntityDeclaration actual when textEntities:
                        actualName = actual.Name;
                        actualType = actual.RuntimeType;
                        properties = actual.Properties.Select(p => (p.Name, p.Value)).ToArray();
                        break;
                    case NamedCutsceneIdDeclaration actual when namedCutscenes:
                        actualName = actual.Name;
                        actualType = "NamedCutSceneId";
                        properties = actual.Properties.Select(p => (p.Name, p.Value)).ToArray();
                        break;
                    case ObjectDeclaration actual when !visuals && !textEntities && !namedCutscenes:
                        actualName = actual.Name;
                        actualType = actual.RuntimeType;
                        properties = actual.Properties.Select(p => (p.Name, p.Value)).ToArray();
                        break;
                    case VisualDeclaration actual when visuals:
                        actualName = actual.Name;
                        actualType = actual.RuntimeType;
                        properties = actual.Properties.Select(p => (p.Name, p.Value)).ToArray();
                        break;
                    default: return false;
                }
                if (actualName != expected.Name || actualType != expected.Type ||
                    properties.Length != expected.Properties.Count) return false;
                for (var j = 0; j < properties.Length; j++)
                {
                    var property = properties[j];
                    var before = expected.Properties[j];
                    if (property.Name != before.Name || !SameValue(property.Value, before)) return false;
                }
            }
            files.Add(name, seg);
            return true;
        }
        if (textEntities)
        {
            var explanations = entities.Where(x => x.Type is "Explanation" or "ExplanationWithCont").ToArray();
            var textInputs = entities.Where(x => x.Type == "TextInput").ToArray();
            if (!AddFile("Explanations.seg", explanations) || !AddFile("TextInputs.seg", textInputs))
                return Fail("Text entity SEG round-trip failed.");
            return new(files, remaining.ToString(), explanations.Length, textInputs.Length, Array.Empty<MigrationDiagnostic>());
        }
        if (namedCutscenes)
        {
            if (!AddFile("NamedCutScenes.seg", entities.ToArray())) return Fail("Named cutscene ID SEG round-trip failed.");
            return new(files, remaining.ToString(), entities.Count, 0, Array.Empty<MigrationDiagnostic>());
        }
        if (visuals)
        {
            if (!AddFile("Aspects.seg", entities.ToArray())) return Fail("Visual SEG round-trip failed.");
            return new(files, remaining.ToString(), entities.Count(x => x.Type == "Aspect"),
                entities.Count(x => x.Type == "AlternatePosition"), Array.Empty<MigrationDiagnostic>());
        }
        var objects = entities.Where(x => x.Type == "LogicObj").ToArray();
        var characters = entities.Where(x => x.Type == "Character").ToArray();
        var size = Math.Max(1, (objects.Length + 2) / 3);
        for (var i = 0; i < objects.Length; i += size)
            if (!AddFile("Objects" + (i / size + 1) + ".seg", objects.Skip(i).Take(size).ToArray()))
                return Fail("Object SEG round-trip failed.");
        if (!AddFile("Characters.seg", characters)) return Fail("Character SEG round-trip failed.");
        return new(files, remaining.ToString(), objects.Length, characters.Length, Array.Empty<MigrationDiagnostic>());
    }

    private static bool IsComment(SyntaxTrivia trivia) => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) ||
        trivia.IsKind(SyntaxKind.MultiLineCommentTrivia) ||
        trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) ||
        trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia);
    private static bool TryInteger(ExpressionSyntax expression, out int value)
    {
        if (expression is LiteralExpressionSyntax literal && literal.Token.Value is int n) { value = n; return true; }
        if (expression is PrefixUnaryExpressionSyntax unary && unary.IsKind(SyntaxKind.UnaryMinusExpression) &&
            unary.Operand is LiteralExpressionSyntax number && number.Token.Value is int positive && positive >= 0)
        { value = -positive; return true; }
        value = 0; return false;
    }
    private static bool SameValue(DslExpression expression, Property expected) => expected.Kind switch
    {
        "string" => DslRoomSemantics.TryGetString(expression, out var literal) && DslLiteralSemantics.Decode(literal) == expected.Value,
        "bool" or "number" => expression is LiteralExpression l && l.Kind == expected.Kind && l.Value == expected.Value,
        "enum" => expression is MemberAccessExpression { Receiver: IdentifierExpression receiver } access &&
            receiver.Name + "." + access.MemberName == expected.Value,
        _ => false
    };
}
