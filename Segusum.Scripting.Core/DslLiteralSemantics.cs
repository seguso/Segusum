using System;
using System.Collections.Generic;
using System.Linq;

namespace Segusum.Scripting.Core;

/// <summary>Shared literal decoding and translation-call metadata for the SEG language.</summary>
public static class DslLiteralSemantics
{
    public static bool IsStringLiteral(DslExpression expression) =>
        expression is LiteralExpression { Kind: "string" or "raw-string" };

    public static string Decode(LiteralExpression literal)
    {
        if (literal.Kind == "raw-string") return literal.Value;
        var text = literal.Value;
        if (text.Length >= 2 && text[0] == '"' && text[text.Length - 1] == '"') text = text.Substring(1, text.Length - 2);
        var result = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\' || i + 1 >= text.Length) { result.Append(text[i]); continue; }
            var escaped = text[++i];
            result.Append(escaped switch
            {
                '"' => '"', '\\' => '\\', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => escaped
            });
        }
        return result.ToString();
    }

    /// <summary>Applies the existing catalog spelling for embedded double quotes.</summary>
    public static string DecodeForTranslation(LiteralExpression literal)
    {
        var decoded = Decode(literal);
        return literal.Kind == "string" ? decoded.Replace("\"", "''") : decoded;
    }
}

public static class DslNarrativeCallSemantics
{
    private static readonly IReadOnlyDictionary<string, int> TextArgumentByCall =
        new Dictionary<string, int>(StringComparer.Ordinal)
        { ["nar"] = 0, ["narText"] = 0, ["narImg"] = 0, ["narRoom"] = 0 };

    public static bool TryGetTextArgument(CallExpression call, out DslExpression expression)
    {
        if (TextArgumentByCall.TryGetValue(call.Name, out var index) && call.Arguments.Count > index)
        {
            expression = call.Arguments[index].Expression;
            return true;
        }
        expression = null!;
        return false;
    }
}

/// <summary>Static room text properties are translated by their semantic role, never by a source marker.</summary>
public static class DslRoomSemantics
{
    // Normalize nested room handlers to the existing registration model, without
    // changing their AST identity or creating a second registration mechanism.
    public static IReadOnlyList<DslDeclaration> ExpandRoomHandlers(IReadOnlyList<DslDeclaration> declarations)
        => declarations.SelectMany(d => d is RoomDeclaration { RoomChanged: { } h }
            ? new DslDeclaration[] { d, h } : new[] { d }).ToArray();

    // Handler bodies are traversed separately by consumers of the expanded list.
    public static IEnumerable<DslStatement> ValueAndPreparationStatements(RoomDeclaration room)
    {
        if (room.Preparation != null) foreach (var s in room.Preparation.Body) yield return s;
        if (room.DynamicName != null) foreach (var s in room.DynamicName.Body) yield return s;
        if (room.RoomCycle != null) foreach (var s in room.RoomCycle.Body) yield return s;
    }

    // Only literals directly returned as the room name (including conditional
    // alternatives) are implicit catalog entries, not unrelated argument strings.
    public static IEnumerable<LiteralExpression> DynamicNameLiterals(IEnumerable<DslStatement> statements)
    {
        foreach (var statement in statements)
        {
            if (statement is ReturnStatement r)
                foreach (var literal in NameLiterals(r.Expression)) yield return literal;
            else if (statement is IfStatement conditional)
            {
                foreach (var branch in conditional.Branches)
                    foreach (var literal in DynamicNameLiterals(branch.Body)) yield return literal;
                if (conditional.ElseBody != null)
                    foreach (var literal in DynamicNameLiterals(conditional.ElseBody)) yield return literal;
            }
            else if (statement is ForStatement loop)
                foreach (var literal in DynamicNameLiterals(loop.Body)) yield return literal;
        }
    }

    private static IEnumerable<LiteralExpression> NameLiterals(DslExpression? expression)
    {
        if (expression is LiteralExpression literal && DslLiteralSemantics.IsStringLiteral(literal)) yield return literal;
        else if (expression is ParenthesizedExpression grouped)
            foreach (var item in NameLiterals(grouped.Expression)) yield return item;
        else if (expression is ConditionalExpression conditional)
        {
            foreach (var item in NameLiterals(conditional.WhenTrue)) yield return item;
            foreach (var item in NameLiterals(conditional.WhenFalse)) yield return item;
        }
    }

    public static bool IsRequired(string name) =>
        name is "roomId" or "nameForMap" or "whatToSayWhenEnteringRoom";

    public static bool IsTranslatable(string name) =>
        name is "nameForMap" or "whatToSayWhenEnteringRoom" or "toTheRoom";

    public static bool IsSupported(string name) => name == "roomId" || IsTranslatable(name);

    public static bool TryGetString(DslExpression expression, out LiteralExpression literal)
    {
        if (expression is LiteralExpression raw && DslLiteralSemantics.IsStringLiteral(raw))
        {
            literal = raw; return true;
        }
        literal = null!; return false;
    }
}

/// <summary>Objective text is implicitly translated; serialization identity is not.</summary>
public static class DslObjectiveSemantics
{
    public static bool IsRequired(string name) => name is "serId" or "nameReadable";
    public static bool IsTranslatable(string name) => name is "nameReadable" or "CustomExplanationsIntro" or "CustomExplanationsFailureTemplate" or "ContainedSubject";
    public static bool IsSupported(string name) => name == "serId" || IsTranslatable(name);
}

/// <summary>Authored static object metadata. IDs and asset paths are not translation entries.</summary>
public static class DslObjectSemantics
{
    public static bool IsRequired(string name) => name is "name" or "loId";
    public static bool IsTranslatable(string name) => name is "name" or "shortNameWithDet" or "nameForDialog" or
        "inTheHandOf" or "CustomExplanationsIntro" or "CustomExplanationsFailureTemplate" or "VerbWhenUseHere" or
        "VerbWhenUseForOnHover" or "VerbWhenUseForInDialogIntro" or "VerbWhenUseWithAsFirstObjectOnHoverNotSelected" or
        "VerbWhenUseWithAsFirstObjectSelectedWithPlaceHolder" or "VerbWhenUseWithAsFirstObjectSelectedWithPlaceHolderOnHoverSecond";
    public static bool IsSupported(string name) => IsTranslatable(name) || name is
        "loId" or "CustomInvIcon" or "isMale" or "genderNumber" or "customNarSizeForDialog" or "orderForTextMode" or
        "onlyInGraphics" or "IsPickableHint" or "HoverActionWhenInInv" or "UseKindWhenInRoom" or "IsExit" or
        "canBeUsedAsTargetInTextMode" or "HotspotPriority" or "IsConcept" or "IsConversationTopic" or
        "TargetPossessiveAgreement" or "IsVerbThatRequiresExplanation";
    public static bool IsStringProperty(string name) => IsTranslatable(name) || name is "loId" or "CustomInvIcon";
    public static bool IsInteger(DslExpression expression) => expression is LiteralExpression { Kind: "number" } n &&
        int.TryParse(n.Value, System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out _);
}

/// <summary>Constructor-backed static text declarations. IDs are never translated.</summary>
public static class DslTextEntitySemantics
{
    private static readonly IReadOnlyList<string> ExplanationProperties = Array.AsReadOnly(new[] { "serId", "text" });
    private static readonly IReadOnlyList<string> TextInputProperties = Array.AsReadOnly(new[] {
        "serId", "shortTitle", "longIntro", "introBeforeSecondTextbox", "preamboloExplanation"
    });

    public static string RuntimeType(string keyword) => keyword switch
    {
        "explanation" => "Explanation",
        "explanation-with-cont" => "ExplanationWithCont",
        "text-input" => "TextInput",
        _ => throw new ArgumentOutOfRangeException(nameof(keyword))
    };
    public static IReadOnlyList<string> Properties(string keyword) => keyword == "text-input" ? TextInputProperties : ExplanationProperties;
    public static IEnumerable<string> RequiredProperties(string keyword) => Properties(keyword).Take(keyword == "text-input" ? 3 : 2);
    public static bool IsSupported(string keyword, string name) => Properties(keyword).Contains(name, StringComparer.Ordinal);
    public static bool IsTranslatable(string keyword, string name) => name != "serId" && IsSupported(keyword, name);
}

/// <summary>Shared phase and translation rules for explanation links.</summary>
public static class DslExplanationLinkSemantics
{
    public static bool IsDeferredText(string name) =>
        name is "CustomExplanationsIntro" or "CustomExplanationsFailureTemplate";
    public static bool HasLinks(DslDeclaration declaration) => declaration switch
    {
        ExpGroupDeclaration or ExpFamilyDeclaration or ExpObjectiveExclusionDeclaration or DefaultTextInputExpGroupDeclaration => true,
        ObjectDeclaration o => o.CustomExplanations != null || o.ExcludedExplanations.Count != 0 || o.ExplanationContexts.Count != 0,
        ObjectiveDeclaration o => o.CustomExplanations != null || o.ExcludedExplanations.Count != 0,
        TextEntityDeclaration t => t.Continuations != null || t.CorrectExplanation != null,
        _ => false
    };
}
