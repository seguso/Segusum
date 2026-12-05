using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
namespace Segusum.Scripting.Core;
public readonly record struct SourceSpan(string Path, int Start, int Length, int Line, int Column)
{
    public static SourceSpan From(string path, string text, int start, int length)
    {
        var profile = DslParser.ActiveProfile;
        var started = profile == null ? 0 : Stopwatch.GetTimestamp();
        try
        {
            var line = 1; var column = 1;
            for (var i = 0; i < start && i < text.Length; i++) { if (text[i] == '\n') { line++; column = 1; } else column++; }
            return new(path, start, length, line, column);
        }
        finally
        {
            if (profile != null) profile.Add("SourceSpan.From", Stopwatch.GetTimestamp() - started);
        }
    }
}
public sealed record DslSource(string Path, string Text);
public sealed record DslDiagnostic(string Id, string Message, SourceSpan Span);
public abstract record DslNode(SourceSpan Span);
public abstract record DslDeclaration(SourceSpan Span) : DslNode(Span);
public sealed record StateDeclaration(string Name,string Type,DslExpression? Initializer,SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan NameSpan { get; init; } = Span;
}
public sealed record ObjectPropertyDeclaration(string Name,DslExpression Value,SourceSpan Span) : DslNode(Span);
public sealed record ObjectDeclaration(string Name,bool IsCharacter,IReadOnlyList<ObjectPropertyDeclaration> Properties,SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan NameSpan { get; init; } = Span;
    public SourceSpan EndSpan { get; init; } = Span;
    public RoomValueBlock? DynamicName { get; init; }
    public IdentifierExpression? CustomExplanations { get; init; }
    public IReadOnlyList<IdentifierExpression> ExcludedExplanations { get; init; } = Array.Empty<IdentifierExpression>();
    public IReadOnlyList<ExpContextBlock> ExplanationContexts { get; init; } = Array.Empty<ExpContextBlock>();
    public string Keyword => IsCharacter ? "character" : "object";
    public string RuntimeType => IsCharacter ? "Character" : "LogicObj";
}
public sealed record VisualPropertyDeclaration(string Name,DslExpression Value,SourceSpan Span) : DslNode(Span);
public sealed record VisualDeclaration(string Name,bool IsAlternatePosition,IReadOnlyList<VisualPropertyDeclaration> Properties,SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan NameSpan { get; init; } = Span;
    public string Keyword => IsAlternatePosition ? "alternate-position" : "aspect";
    public string RuntimeType => IsAlternatePosition ? "AlternatePosition" : "Aspect";
}
public sealed record NamedCutsceneIdDeclaration(string Name,IReadOnlyList<VisualPropertyDeclaration> Properties,SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan NameSpan { get; init; } = Span;
}
public sealed record TextEntityPropertyDeclaration(string Name,DslExpression Value,SourceSpan Span) : DslNode(Span);
public sealed record TextEntityDeclaration(string Name,string Keyword,IReadOnlyList<TextEntityPropertyDeclaration> Properties,SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan NameSpan { get; init; } = Span;
    public SourceSpan EndSpan { get; init; } = Span;
    public DslExpression? VisibleWhen { get; init; }
    public IReadOnlyList<IdentifierExpression> ExcludedExplanations { get; init; } = Array.Empty<IdentifierExpression>();
    public IdentifierExpression? Continuations { get; init; }
    public IdentifierExpression? CorrectExplanation { get; init; }
    public string RuntimeType => DslTextEntitySemantics.RuntimeType(Keyword);
}
public sealed record ObjectivePropertyDeclaration(string Name,DslExpression Value,SourceSpan Span) : DslNode(Span);
public sealed record ObjectiveDeclaration(string Name,IReadOnlyList<ObjectivePropertyDeclaration> Properties,SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan NameSpan { get; init; } = Span;
    public SourceSpan EndSpan { get; init; } = Span;
    public IdentifierExpression? CustomExplanations { get; init; }
    public IReadOnlyList<IdentifierExpression> ExcludedExplanations { get; init; } = Array.Empty<IdentifierExpression>();
}
public sealed record ExpGroupDeclaration(string Name, IReadOnlyList<IdentifierExpression> Members, bool Global, DslExpression? Intro, SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan NameSpan { get; init; } = Span;
}
public sealed record ExpFamilyDeclaration(string Name, IReadOnlyList<IdentifierExpression> Members, SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan NameSpan { get; init; } = Span;
}
public sealed record ExpContextBlock(IdentifierExpression Family, DslExpression? Condition, IdentifierExpression? Group, DslExpression? Intro, SourceSpan Span) : DslNode(Span);
public sealed record ExpObjectiveExclusionDeclaration(IdentifierExpression Explanation, IReadOnlyList<IdentifierExpression> Exceptions, SourceSpan Span) : DslDeclaration(Span);
public sealed record DefaultTextInputExpGroupDeclaration(IdentifierExpression Group, SourceSpan Span) : DslDeclaration(Span);
public sealed record RoomPropertyDeclaration(string Name,DslExpression Value,SourceSpan Span) : DslNode(Span);
public sealed record RoomValueBlock(IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslNode(Span);
public sealed record PrepareRoomBlock(DslExpression? Condition,IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslNode(Span);
public sealed record DefaultPrepareRoomDeclaration(IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslDeclaration(Span);
public sealed record PrepareDialogDeclaration(IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslDeclaration(Span);
public sealed record RoomDeclaration(string Name,IReadOnlyList<RoomPropertyDeclaration> Properties,SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan NameSpan { get; init; } = Span;
    public SourceSpan EndSpan { get; init; } = Span;
    public PrepareRoomBlock? Preparation { get; init; }
    public RoomValueBlock? DynamicName { get; init; }
    public RoomValueBlock? RoomCycle { get; init; }
    public HandlerDeclaration? RoomChanged { get; init; }
}
public sealed record FunctionDeclaration(string Name,IReadOnlyList<(string Name,string Type)> Parameters,string? ReturnType,IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan NameSpan { get; init; } = Span;
    public IReadOnlyList<SourceSpan> ParameterSpans { get; init; } = Array.Empty<SourceSpan>();
}
public sealed record HandlerDeclaration(string Kind,string First,string? Second,string? Target,DslExpression? Phrase,DslExpression? Explanation,DslExpression? Condition,IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan FirstSpan { get; init; } = Span;
    public SourceSpan EndSpan { get; init; } = Span;
    public bool IsRoomMember { get; init; }
    public SourceSpan? SecondSpan { get; init; }
    public SourceSpan? TargetSpan { get; init; }
}
public sealed record BeforeRoomChangeDeclaration(IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslDeclaration(Span);
public sealed record AfterActionExecutedDeclaration(IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslDeclaration(Span);
public sealed record BeforeActionExecutedDeclaration(IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslDeclaration(Span);
public sealed record StartGameDeclaration(IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslDeclaration(Span);
public sealed record InvariantConditionsDeclaration(IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslDeclaration(Span);
public sealed record StartStateDeclaration(IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslDeclaration(Span);
public sealed record CycleDeclaration(string Variable,SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan VariableSpan { get; init; } = Span;
}
public sealed record NextCycleDeclaration(DslExpression Cycle,SourceSpan Span) : DslDeclaration(Span);
public sealed record CycleElementDeclaration(string Cycle,string Id,bool Important,string? Repeat,DslExpression? Condition,IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslDeclaration(Span)
{
    public SourceSpan CycleSpan { get; init; } = Span;
    public SourceSpan IdSpan { get; init; } = Span;
}
public sealed record DslDocument(string? WorldId, IReadOnlyList<DslDeclaration> Declarations);
public abstract record DslStatement(SourceSpan Span) : DslNode(Span);
public sealed record VariableDeclaration(string Name,DslExpression Initializer,SourceSpan Span) : DslStatement(Span)
{
    public string? Type { get; init; }
    public SourceSpan NameSpan { get; init; } = Span;
}
public sealed record AssignmentStatement(string Name,string Operator,DslExpression Value,SourceSpan Span) : DslStatement(Span)
{
    public SourceSpan NameSpan { get; init; } = Span;
    public DslExpression? Receiver { get; init; }
    public string? MemberName { get; init; }
    public SourceSpan? MemberSpan { get; init; }
}
public sealed record IncrementStatement(string Name,SourceSpan Span) : DslStatement(Span)
{
    public SourceSpan NameSpan { get; init; } = Span;
}
public sealed record ForStatement(string ItemName,DslExpression Collection,IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslStatement(Span);
public sealed record CallStatement(DslExpression Expression,SourceSpan Span) : DslStatement(Span);
public sealed record ReturnStatement(DslExpression? Expression,SourceSpan Span) : DslStatement(Span);
public sealed record IfStatement(IReadOnlyList<(DslExpression Condition,IReadOnlyList<DslStatement> Body)> Branches,IReadOnlyList<DslStatement>? ElseBody,SourceSpan Span) : DslStatement(Span);
public sealed record NarStatement(DslExpression Text,SourceSpan Span) : DslStatement(Span);
public sealed record NarRoomStatement(DslExpression Text,SourceSpan Span) : DslStatement(Span);
public sealed record DialogueStatement(string Character,DslExpression Text,SourceSpan Span) : DslStatement(Span)
{
    public SourceSpan CharacterSpan { get; init; } = Span;
    public DslExpression? Insta { get; init; }
}
public sealed record NextCycleStatement(DslExpression Cycle,SourceSpan Span) : DslStatement(Span);
public sealed record AddCycleElementStatement(string Cycle,string Id,bool Important,string? Repeat,DslExpression? Condition,IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslStatement(Span)
{
    public SourceSpan CycleSpan { get; init; } = Span;
    public SourceSpan IdSpan { get; init; } = Span;
}
public sealed record MakesNoSenseStatement(SourceSpan Span) : DslStatement(Span);
public sealed record MarkHappenedOnceStatement(DslExpression Target,SourceSpan Span) : DslStatement(Span);
public sealed record MarkHappenedStatement(DslExpression Target,SourceSpan Span) : DslStatement(Span);
public sealed record FinishGameStatement(SourceSpan Span) : DslStatement(Span);
public sealed record DoNotAdvanceTimeStatement(SourceSpan Span) : DslStatement(Span);
public sealed record PreventRoomChangeStatement(SourceSpan Span) : DslStatement(Span);
public sealed record NamedCutsceneStatement(string Id,DslExpression Title,IReadOnlyList<DslExpression> Arguments,IReadOnlyList<DslStatement> Body,SourceSpan Span) : DslStatement(Span)
{
    public SourceSpan IdSpan { get; init; } = Span;
}
public sealed record TextInputStatement(DslExpression TextInput,SourceSpan Span) : DslStatement(Span);
public sealed record ExistsExpression(DslExpression Collection,string ItemName,DslExpression Predicate,SourceSpan Span) : DslExpression(Span)
{
    public SourceSpan ItemSpan { get; init; } = Span;
}
public sealed record ListComprehensionExpression(DslExpression Collection,string ItemName,DslExpression Predicate,DslExpression Selector,SourceSpan Span) : DslExpression(Span)
{
    public SourceSpan ItemSpan { get; init; } = Span;
}
public sealed record NarImgStatement(DslExpression ImagePath,string? Size,bool ShowInText,DslExpression Text,SourceSpan Span) : DslStatement(Span);
public abstract record DslExpression(SourceSpan Span) : DslNode(Span);
public sealed record IdentifierExpression(string Name,SourceSpan Span) : DslExpression(Span);
public sealed record ThisExpression(SourceSpan Span) : DslExpression(Span);
public sealed record LiteralExpression(string Value,string Kind,SourceSpan Span) : DslExpression(Span);
public sealed record ListExpression(IReadOnlyList<DslExpression> Elements,SourceSpan Span) : DslExpression(Span);
public sealed record UnaryExpression(string Operator,DslExpression Operand,SourceSpan Span) : DslExpression(Span);
public sealed record BinaryExpression(string Operator,DslExpression Left,DslExpression Right,SourceSpan Span) : DslExpression(Span);
public sealed record CallExpression(string Name,IReadOnlyList<DslArgument> Arguments,SourceSpan Span) : DslExpression(Span)
{
    public DslExpression? Receiver { get; init; }
    public SourceSpan NameSpan { get; init; } = Span;
}
public sealed record MemberAccessExpression(DslExpression Receiver,string MemberName,SourceSpan Span) : DslExpression(Span)
{
    public SourceSpan MemberSpan { get; init; } = Span;
}
public sealed record FunctionReferenceExpression(string Name,SourceSpan Span) : DslExpression(Span);
public sealed record ParenthesizedExpression(DslExpression Expression,SourceSpan Span) : DslExpression(Span);
public sealed record ConditionalExpression(DslExpression Condition,DslExpression WhenTrue,DslExpression WhenFalse,SourceSpan Span) : DslExpression(Span);
public sealed record DslArgument(string? Name,DslExpression Expression,SourceSpan Span);
public static class DslNames
{
    public static string Camel(string name) { var parts=name.Split(new[]{'-'},StringSplitOptions.RemoveEmptyEntries); if(parts.Length==0)return name; return parts[0]+string.Concat(parts.Skip(1).Select(x=>char.ToUpperInvariant(x[0])+x.Substring(1))); }
    public static IEnumerable<string> Candidates(string name) { yield return name; var c=Camel(name); if(c!=name)yield return c; if(c.Length>0)yield return char.ToUpperInvariant(c[0])+c.Substring(1); }
}
