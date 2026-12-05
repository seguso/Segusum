using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace Segusum.Scripting.Core;

public static partial class DslParser
{
    private sealed class ExplicitParser
    {
        private readonly IReadOnlyList<DslToken> tokens;
        private readonly List<DslDiagnostic> diagnostics;
        private readonly string sourceText;
        private readonly DslParserProfile profile;
        private readonly int[] lineStarts;
        private readonly CancellationToken cancellationToken;
        private int consumedSinceCancellationCheck;
        private int position;
        public ExplicitParser(IReadOnlyList<DslToken> tokens, List<DslDiagnostic> diagnostics, string sourceText, DslParserProfile profile, CancellationToken cancellationToken)
        {
            this.tokens = tokens; this.diagnostics = diagnostics; this.sourceText = sourceText; this.profile = profile; this.cancellationToken = cancellationToken;
            lineStarts = BuildLineStarts(sourceText);
        }
        private static int[] BuildLineStarts(string text)
        {
            var starts = new List<int> { 0 };
            for (var i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
            return starts.ToArray();
        }
        private SourceSpan SpanAt(int start, int length)
        {
            start = start < 0 ? 0 : start > sourceText.Length ? sourceText.Length : start;
            var line = Array.BinarySearch(lineStarts, start);
            if (line < 0) line = ~line - 1;
            return new(tokens[0].Span.Path, start, length, line + 1, start - lineStarts[line] + 1);
        }
        private DslToken Current => tokens[position];
        private bool Is(string text) { profile.Count("Is"); return Current.Text == text; }
        private bool Is(DslTokenKind kind) { profile.Count("IsKind"); return Current.Kind == kind; }
        private DslToken Take()
        {
            if (Current.Kind == DslTokenKind.EndOfFile) return Current;
            profile.Count("Take");
            if (++consumedSinceCancellationCheck >= 256) { cancellationToken.ThrowIfCancellationRequested(); consumedSinceCancellationCheck = 0; }
            return tokens[position++];
        }
        private void SkipTerminators() { while (Current.Kind is DslTokenKind.NewLine or DslTokenKind.Semicolon) Take(); }
        private void Need(string text) { if (Is(text)) Take(); else Error($"Expected '{text}'."); }
        private string Word() => WordToken().Text;
        private DslToken WordToken() { profile.Count("WordToken"); if (Current.Kind != DslTokenKind.Identifier) { Error("Expected identifier."); return Current.Kind == DslTokenKind.EndOfFile ? Current : Take(); } return Take(); }
        private void Error(string message) { profile.Count("diagnostics"); diagnostics.Add(new DslDiagnostic("SEGDSL101", message, Current.Span)); }
        private void RecoverLine() { profile.Count("error-recovery"); while (Current.Kind is not (DslTokenKind.NewLine or DslTokenKind.Semicolon or DslTokenKind.EndOfFile)) Take(); }
        private bool AtEndOfLine => Current.Kind is DslTokenKind.NewLine or DslTokenKind.Semicolon or DslTokenKind.EndOfFile;
        private void RequireLineEnd()
        {
            if (AtEndOfLine) return;
            Error("Unexpected token after complete operation. Parenthesize compound arguments.");
            RecoverLine();
        }
        private void SkipNewLines() { while (Is(DslTokenKind.NewLine)) Take(); }
        private DslStatement ReadStatement()
        {
            var span = Current.Span;
            if (Current.Kind != DslTokenKind.Identifier)
            {
                var statement = ParseOperation(span);
                RequireLineEnd();
                return statement;
            }
            var keyword = Word();
            var result = ParseStatement(keyword, span);
            // An implicitly ended sibling add already consumed its newline.
            if (!(keyword == "add" && Is("add"))) RequireLineEnd();
            return result;
        }

        public DslDocument ParseDocument()
        {
            var result = new List<DslDeclaration>(); SkipTerminators(); string? worldId = null;
            var headerStarted = Stopwatch.GetTimestamp();
            if (Is("world")) { Take(); worldId = Word(); SkipTerminators(); }
            else diagnostics.Add(new DslDiagnostic("SEGDSL103", "A .seg file must begin with a world directive.", Current.Span));
            profile.AddPhase("world-header", Stopwatch.GetTimestamp() - headerStarted);
            var declarationsStarted = Stopwatch.GetTimestamp();
            while (Current.Kind != DslTokenKind.EndOfFile)
            {
                var span = Current.Span; var keyword = Word();
                switch (keyword)
                {
                    case "default-prepare-room": result.Add(new DefaultPrepareRoomDeclaration(ParseBody(true), span)); break;
                    case "prepare-dialog": result.Add(new PrepareDialogDeclaration(ParseBody(true), span)); break;
                    case "exp-group": result.Add(ParseExpGroup(span)); break;
                    case "exp-family": result.Add(ParseExpFamily(span)); break;
                    case "exclude-exp-from-objectives": result.Add(ParseExpObjectiveExclusion(span)); break;
                    case "default-text-input-exp-group": result.Add(new DefaultTextInputExpGroupDeclaration(ReferenceToken(), span)); break;
                    case "object": result.Add(ParseObject(span, false)); break;
                    case "character": result.Add(ParseObject(span, true)); break;
                    case "named-cutscene-id": result.Add(ParseNamedCutsceneId(span)); break;
                    case "aspect": result.Add(ParseVisual(span, false)); break;
                    case "alternate-position": result.Add(ParseVisual(span, true)); break;
                    case "explanation":
                    case "explanation-with-cont":
                    case "text-input": result.Add(ParseTextEntity(span, keyword)); break;
                    case "objective": result.Add(profile.Measure("ParseDeclaration.objective", () => ParseObjective(span))); break;
                    case "room": result.Add(profile.Measure("ParseDeclaration.room", () => ParseRoom(span))); break;
                    case "state": result.Add(profile.Measure("ParseDeclaration.state", () => ParseState(span))); break;
                    case "def": result.Add(profile.Measure("ParseDeclaration.def", () => ParseFunction(span))); break;
                    case "combine": result.Add(profile.Measure("ParseDeclaration.handler.combine", () => ParseHandler("combine", span))); break;
                    case "use": result.Add(profile.Measure("ParseDeclaration.handler.use", () => ParseHandler("use", span))); break;
                    case "pickup": result.Add(profile.Measure("ParseDeclaration.handler.pickup", () => ParseHandler("pickup", span))); break;
                    case "talk-here": result.Add(profile.Measure("ParseDeclaration.handler.talk-here", () => ParseHandler("talk-here", span))); break;
                    case "cancel-text-input": result.Add(profile.Measure("ParseDeclaration.handler.cancel-text-input", () => ParseHandler("cancel-text-input", span))); break;
                    case "submit-text-input": result.Add(profile.Measure("ParseDeclaration.handler.submit-text-input", () => ParseHandler("submit-text-input", span))); break;
                    case "room-changed": result.Add(profile.Measure("ParseDeclaration.handler.room-changed", () => ParseHandler("room-changed", span))); break;
                    case "before-room-change": result.Add(profile.Measure("ParseDeclaration.before-room-change", () => new BeforeRoomChangeDeclaration(ParseBody(true), span))); break;
                    case "after-action-executed": result.Add(profile.Measure("ParseDeclaration.after-action-executed", () => new AfterActionExecutedDeclaration(ParseBody(true), span))); break;
                    case "before-action-executed": result.Add(profile.Measure("ParseDeclaration.before-action-executed", () => new BeforeActionExecutedDeclaration(ParseBody(true), span))); break;
                    case "start-game": result.Add(profile.Measure("ParseDeclaration.start-game", () => new StartGameDeclaration(ParseBody(true), span))); break;
                    case "invariant-conditions": result.Add(profile.Measure("ParseDeclaration.invariant-conditions", () => new InvariantConditionsDeclaration(ParseBody(true), span))); break;
                    case "start-state": result.Add(profile.Measure("ParseDeclaration.start-state", () => new StartStateDeclaration(ParseBody(true), span))); break;
                    case "add": result.Add(profile.Measure("ParseDeclaration.add", () => ParseCycleElement(span))); break;
                    case "var": { var token = WordToken(); Need("="); Need("new-cycle"); result.Add(profile.Measure("ParseDeclaration.var", () => new CycleDeclaration(token.Text, span) { VariableSpan = token.Span })); break; }
                    case "next": result.Add(profile.Measure("ParseDeclaration.next", () => new NextCycleDeclaration(ArgumentValue(), span))); break;
                    case "world": diagnostics.Add(new DslDiagnostic("SEGDSL104", worldId == null ? "The world directive must appear before declarations." : "The world directive must appear exactly once before declarations.", span)); RecoverLine(); break;
                    default: Error($"Unexpected declaration '{keyword}'."); RecoverLine(); break;
                }
                RequireLineEnd();
                SkipTerminators();
            }
            profile.AddPhase("declaration-cycle", Stopwatch.GetTimestamp() - declarationsStarted, result.Count);
            return new DslDocument(worldId, result);
        }
        private NamedCutsceneIdDeclaration ParseNamedCutsceneId(SourceSpan span)
        {
            var name = WordToken(); Need(":"); RequireLineEnd(); SkipTerminators();
            var properties = new List<VisualPropertyDeclaration>();
            while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile)
            {
                var property = WordToken(); Need("=");
                properties.Add(new VisualPropertyDeclaration(property.Text, ArgumentValue(), property.Span));
                RequireLineEnd(); SkipTerminators();
            }
            Need("end");
            return new NamedCutsceneIdDeclaration(name.Text, properties, span) { NameSpan = name.Span };
        }
        private IdentifierExpression ReferenceToken()
        {
            var token = WordToken();
            return new IdentifierExpression(token.Text, token.Span);
        }
        private ExpGroupDeclaration ParseExpGroup(SourceSpan span)
        {
            var name = WordToken(); Need(":"); RequireLineEnd(); SkipTerminators();
            var members = new List<IdentifierExpression>();
            var global = false; var globalSeen = false;
            DslExpression? intro = null;
            while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile)
            {
                if (Is("global"))
                {
                    var property = Take(); Need("=");
                    if (globalSeen) diagnostics.Add(new DslDiagnostic("SEGDSL101", "Duplicate exp-group global property.", property.Span));
                    globalSeen = true;
                    if (Is("true") || Is("false")) global = Take().Text == "true";
                    else { Error("exp-group global requires true or false."); RecoverLine(); }
                }
                else if (Is("intro"))
                {
                    var property = Take(); Need("="); var value = ArgumentValue();
                    if (intro != null) diagnostics.Add(new DslDiagnostic("SEGDSL101", "Duplicate exp-group intro.", property.Span));
                    intro ??= value;
                }
                else members.Add(ReferenceToken());
                RequireLineEnd(); SkipTerminators();
            }
            Need("end");
            return new ExpGroupDeclaration(name.Text, members, global, intro, span) { NameSpan = name.Span };
        }
        private ExpFamilyDeclaration ParseExpFamily(SourceSpan span)
        {
            var name = WordToken(); Need(":"); RequireLineEnd(); SkipTerminators();
            var members = new List<IdentifierExpression>();
            while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile)
            {
                members.Add(ReferenceToken()); RequireLineEnd(); SkipTerminators();
            }
            Need("end");
            return new ExpFamilyDeclaration(name.Text, members, span) { NameSpan = name.Span };
        }
        private ExpObjectiveExclusionDeclaration ParseExpObjectiveExclusion(SourceSpan span)
        {
            var explanation = ReferenceToken(); Need(":"); RequireLineEnd(); SkipTerminators();
            var exceptions = new List<IdentifierExpression>();
            while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile)
            {
                Need("except"); exceptions.Add(ReferenceToken()); RequireLineEnd(); SkipTerminators();
            }
            Need("end");
            return new ExpObjectiveExclusionDeclaration(explanation, exceptions, span);
        }
        private ExpContextBlock ParseExpContext(SourceSpan span)
        {
            var family = ReferenceToken(); Need(":"); RequireLineEnd(); SkipTerminators();
            DslExpression? condition = null, intro = null;
            IdentifierExpression? group = null;
            while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile)
            {
                var property = WordToken();
                switch (property.Text)
                {
                    case "when":
                        var guard = ArgumentValue();
                        if (condition != null) diagnostics.Add(new DslDiagnostic("SEGDSL101", "Duplicate exp-context when.", property.Span));
                        condition ??= guard; break;
                    case "group":
                        Need("="); var reference = ReferenceToken();
                        if (group != null) diagnostics.Add(new DslDiagnostic("SEGDSL101", "Duplicate exp-context group.", property.Span));
                        group ??= reference; break;
                    case "intro":
                        Need("="); var value = ArgumentValue();
                        if (intro != null) diagnostics.Add(new DslDiagnostic("SEGDSL101", "Duplicate exp-context intro.", property.Span));
                        intro ??= value; break;
                    default: Error("Unknown exp-context property '" + property.Text + "'."); RecoverLine(); break;
                }
                RequireLineEnd(); SkipTerminators();
            }
            Need("end");
            return new ExpContextBlock(family, condition, group, intro, span);
        }
        private IdentifierExpression? ParseUniqueLink(IdentifierExpression? current, string property)
        {
            var token = Take(); Need("="); var value = ReferenceToken();
            if (current != null) diagnostics.Add(new DslDiagnostic("SEGDSL101", "Duplicate " + property + ".", token.Span));
            return current ?? value;
        }
        private ObjectDeclaration ParseObject(SourceSpan span, bool isCharacter)
        {
            var name = WordToken();
            Need(":"); RequireLineEnd(); SkipTerminators();
            var properties = new List<ObjectPropertyDeclaration>();
            RoomValueBlock? dynamicName = null;
            IdentifierExpression? custom = null;
            var excluded = new List<IdentifierExpression>();
            var contexts = new List<ExpContextBlock>();
            while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile)
            {
                if (Is("CustomExplanations"))
                {
                    custom = ParseUniqueLink(custom, "CustomExplanations");
                    RequireLineEnd(); SkipTerminators(); continue;
                }
                if (Is("exclude-exp"))
                {
                    Take(); excluded.Add(ReferenceToken());
                    RequireLineEnd(); SkipTerminators(); continue;
                }
                if (Is("exp-context"))
                {
                    contexts.Add(ParseExpContext(Take().Span));
                    RequireLineEnd(); SkipTerminators(); continue;
                }
                if (Is("dynamic-name"))
                {
                    var blockSpan = Take().Span;
                    var block = new RoomValueBlock(ParseBody(true), blockSpan);
                    if (dynamicName != null) diagnostics.Add(new DslDiagnostic("SEGDSL101", "Duplicate dynamic-name block in object or character.", blockSpan));
                    dynamicName ??= block;
                    RequireLineEnd(); SkipTerminators(); continue;
                }
                var property = WordToken(); Need("=");
                DslExpression value;
                if (Is("-"))
                {
                    var minus = Take();
                    if (!Is(DslTokenKind.Number))
                    {
                        Error("Expected an integer after '-'.");
                        value = new LiteralExpression("0", "number", minus.Span);
                    }
                    else
                    {
                        var number = Take();
                        value = new LiteralExpression("-" + number.Text, "number",
                            SpanAt(minus.Span.Start, number.Span.Start + number.Span.Length - minus.Span.Start));
                    }
                }
                else value = RootExpression();
                properties.Add(new ObjectPropertyDeclaration(property.Text, value, property.Span));
                RequireLineEnd(); SkipTerminators();
            }
            var endSpan = Current.Span;
            Need("end");
            return new ObjectDeclaration(name.Text, isCharacter, properties, span)
            { NameSpan = name.Span, EndSpan = endSpan, DynamicName = dynamicName,
                CustomExplanations = custom, ExcludedExplanations = excluded, ExplanationContexts = contexts };
        }
        private VisualDeclaration ParseVisual(SourceSpan span, bool isAlternatePosition)
        {
            var name = WordToken();
            Need(":"); RequireLineEnd(); SkipTerminators();
            var properties = new List<VisualPropertyDeclaration>();
            while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile)
            {
                var property = WordToken(); Need("=");
                properties.Add(new VisualPropertyDeclaration(property.Text, RootExpression(), property.Span));
                RequireLineEnd(); SkipTerminators();
            }
            Need("end");
            return new VisualDeclaration(name.Text, isAlternatePosition, properties, span) { NameSpan = name.Span };
        }
        private TextEntityDeclaration ParseTextEntity(SourceSpan span, string keyword)
        {
            var name = WordToken();
            Need(":"); RequireLineEnd(); SkipTerminators();
            var properties = new List<TextEntityPropertyDeclaration>();
            DslExpression? visibleWhen = null;
            IdentifierExpression? continuations = null, correct = null;
            var excluded = new List<IdentifierExpression>();
            while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile)
            {
                if (Is("Continuations"))
                {
                    continuations = ParseUniqueLink(continuations, "Continuations");
                    RequireLineEnd(); SkipTerminators(); continue;
                }
                if (Is("tiCorrectExplanation"))
                {
                    correct = ParseUniqueLink(correct, "tiCorrectExplanation");
                    RequireLineEnd(); SkipTerminators(); continue;
                }
                if (Is("visible-when"))
                {
                    var visibilitySpan = Take().Span;
                    var condition = ArgumentValue();
                    if (visibleWhen != null) diagnostics.Add(new DslDiagnostic("SEGDSL101", "Duplicate visible-when condition.", visibilitySpan));
                    visibleWhen ??= condition;
                    RequireLineEnd(); SkipTerminators(); continue;
                }
                if (Is("exclude-exp"))
                {
                    Take();
                    var target = WordToken();
                    excluded.Add(new IdentifierExpression(target.Text, target.Span));
                    RequireLineEnd(); SkipTerminators(); continue;
                }
                var property = WordToken(); Need("=");
                properties.Add(new TextEntityPropertyDeclaration(property.Text, RootExpression(), property.Span));
                RequireLineEnd(); SkipTerminators();
            }
            var endSpan = Current.Span;
            Need("end");
            return new TextEntityDeclaration(name.Text, keyword, properties, span)
            { NameSpan = name.Span, EndSpan = endSpan, VisibleWhen = visibleWhen, ExcludedExplanations = excluded,
                Continuations = continuations, CorrectExplanation = correct };
        }
        private ObjectiveDeclaration ParseObjective(SourceSpan span)
        {
            var name = WordToken();
            Need(":"); RequireLineEnd(); SkipTerminators();
            var properties = new List<ObjectivePropertyDeclaration>();
            IdentifierExpression? custom = null;
            var excluded = new List<IdentifierExpression>();
            while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile)
            {
                if (Is("CustomExplanations"))
                {
                    custom = ParseUniqueLink(custom, "CustomExplanations");
                    RequireLineEnd(); SkipTerminators(); continue;
                }
                if (Is("exclude-exp"))
                {
                    Take(); excluded.Add(ReferenceToken());
                    RequireLineEnd(); SkipTerminators(); continue;
                }
                var property = WordToken(); Need("=");
                properties.Add(new ObjectivePropertyDeclaration(property.Text, RootExpression(), property.Span));
                RequireLineEnd(); SkipTerminators();
            }
            var endSpan = Current.Span;
            Need("end");
            return new ObjectiveDeclaration(name.Text, properties, span)
            { NameSpan = name.Span, EndSpan = endSpan, CustomExplanations = custom, ExcludedExplanations = excluded };
        }
        private RoomDeclaration ParseRoom(SourceSpan span)
        {
            var name = WordToken();
            Need(":"); RequireLineEnd(); SkipTerminators();
            var properties = new List<RoomPropertyDeclaration>();
            PrepareRoomBlock? aspects = null;
            RoomValueBlock? dynamicName = null, roomCycle = null;
            HandlerDeclaration? roomChanged = null;
            while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile)
            {
                if (Is("prepare-room"))
                {
                    var blockSpan = Take().Span;
                    if (aspects != null) diagnostics.Add(new DslDiagnostic("SEGDSL101", "Duplicate prepare-room block in room.", blockSpan));
                    DslExpression? condition = null;
                    if (Is("when")) { Take(); condition = ArgumentValue(); }
                    var body = ParseBody(true);
                    aspects ??= new PrepareRoomBlock(condition, body, blockSpan);
                    RequireLineEnd(); SkipTerminators();
                    continue;
                }
                if (Is("dynamic-name") || Is("room-cycle"))
                {
                    var keyword = Take();
                    var body = new RoomValueBlock(ParseBody(true), keyword.Span);
                    if (keyword.Text == "dynamic-name")
                    {
                        if (dynamicName != null) diagnostics.Add(new DslDiagnostic("SEGDSL101", "Duplicate dynamic-name block in room.", keyword.Span));
                        dynamicName ??= body;
                    }
                    else
                    {
                        if (roomCycle != null) diagnostics.Add(new DslDiagnostic("SEGDSL101", "Duplicate room-cycle block in room.", keyword.Span));
                        roomCycle ??= body;
                    }
                    RequireLineEnd(); SkipTerminators(); continue;
                }
                if (Is("room-changed"))
                {
                    var blockSpan = Take().Span;
                    var handler = ParseHandlerBody("room-changed", name.Text, null, null, name.Span, null, null, blockSpan);
                    if (roomChanged != null) diagnostics.Add(new DslDiagnostic("SEGDSL101", "Duplicate room-changed block in room.", blockSpan));
                    roomChanged ??= handler with { IsRoomMember = true };
                    RequireLineEnd(); SkipTerminators(); continue;
                }
                var property = WordToken();
                Need("=");
                var value = RootExpression();
                properties.Add(new RoomPropertyDeclaration(property.Text, value, property.Span));
                RequireLineEnd(); SkipTerminators();
            }
            var endSpan = Current.Span;
            Need("end");
            return new RoomDeclaration(name.Text, properties, span) { NameSpan = name.Span, EndSpan = endSpan, Preparation = aspects, DynamicName = dynamicName, RoomCycle = roomCycle, RoomChanged = roomChanged };
        }
        private StateDeclaration ParseState(SourceSpan span)
        {
            var token = WordToken(); Need(":"); var type = ParseTypeName();
            DslExpression? initializer = null;
            if (Is("=")) { Take(); initializer = RootExpression(); }
            return new(token.Text, type, initializer, span) { NameSpan = token.Span };
        }
        private FunctionDeclaration ParseFunction(SourceSpan span)
        {
            var nameToken = WordToken(); var name = nameToken.Text; var parameters = new List<(string Name, string Type)>(); var parameterSpans = new List<SourceSpan>();
            while (!Is("ret") && !Is(":") && Current.Kind != DslTokenKind.NewLine && Current.Kind != DslTokenKind.EndOfFile)
            { var parameterToken = WordToken(); Need(":"); parameters.Add((parameterToken.Text, ParseTypeName())); parameterSpans.Add(parameterToken.Span); if (Is(",")) Take(); }
            string? returnType = null; if (Is("ret")) { Take(); returnType = ParseTypeName(); }
            return new(name, parameters, returnType, ParseBody(true), span) { NameSpan = nameToken.Span, ParameterSpans = parameterSpans };
        }
        private string ParseTypeName()
        {
            var type = Word();
            if (Is("<"))
            {
                Take();
                var arguments = new List<string> { ParseTypeName() };
                while (Is(",")) { Take(); arguments.Add(ParseTypeName()); }
                Need(">");
                type += "<" + string.Join(", ", arguments) + ">";
            }
            while (Is("["))
            {
                Take(); Need("]"); type += "[]";
            }
            if (Is("?")) { Take(); type += "?"; }
            return type;
        }
        private HandlerDeclaration ParseHandler(string kind, SourceSpan span)
        {
            var firstToken = WordToken(); var first = firstToken.Text; string? second = null; string? target = null; SourceSpan? secondSpan = null; SourceSpan? targetSpan = null;
            if (kind == "combine") { Need("with"); var token = WordToken(); second = token.Text; secondSpan = token.Span; }
            else if (kind == "room-changed") { }
            else if (kind is "pickup" or "talk-here" or "cancel-text-input" or "submit-text-input") { }
            else if (Is("for")) { Take(); kind = "use-for"; var token = WordToken(); target = token.Text; targetSpan = token.Span; }
            else { Need("here"); kind = "use-here"; }
            return ParseHandlerBody(kind, first, second, target, firstToken.Span, secondSpan, targetSpan, span);
        }
        private HandlerDeclaration ParseHandlerBody(string kind, string first, string? second, string? target, SourceSpan firstSpan, SourceSpan? secondSpan, SourceSpan? targetSpan, SourceSpan span)
        {
            Need(":"); SkipTerminators(); DslExpression? phrase = null, explanation = null, condition = null; var body = new List<DslStatement>();
            while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile)
            {
                if (Is("phrase")) { Take(); phrase = ArgumentValue(); RequireLineEnd(); }
                else if (Is("exp")) { Take(); explanation = ArgumentValue(); RequireLineEnd(); }
                else if (Is("possible-when")) { Take(); condition = ArgumentValue(); RequireLineEnd(); }
                else body.Add(ReadStatement());
                SkipTerminators();
            }
            var endSpan = Current.Span;
            Need("end"); return new(kind, first, second, target, phrase, explanation, condition, body, span) { FirstSpan = firstSpan, SecondSpan = secondSpan, TargetSpan = targetSpan, EndSpan = endSpan };
        }
        private CycleElementDeclaration ParseCycleElement(SourceSpan span)
        { var cycleToken = WordToken(); var idToken = WordToken(); var cycle = cycleToken.Text; var id = idToken.Text; var important = Is("important"); if (important) Take(); var repeat = ParseRepeatModifier(); var x = ParseBlockWithClause("when"); return new(cycle, id, important, repeat, x.Condition, x.Body, span) { CycleSpan = cycleToken.Span, IdSpan = idToken.Span }; }
        private AddCycleElementStatement ParseAdd(SourceSpan span)
        { var cycleToken = WordToken(); var idToken = WordToken(); var cycle = cycleToken.Text; var id = idToken.Text; var important = Is("important"); if (important) Take(); var repeat = ParseRepeatModifier(); var x = ParseBlockWithClause("when", true); return new(cycle, id, important, repeat, x.Condition, x.Body, span) { CycleSpan = cycleToken.Span, IdSpan = idToken.Span }; }
        private string? ParseRepeatModifier()
        {
            if (Current.Kind != DslTokenKind.Identifier) return null;
            if (Is("once") || Is("forever")) return Take().Text;
            if (Is("when") || Is("nar") || Is("nar-room") || Is("call") || Is("if") || Is("var") || Is("next") || Is("makes-no-sense") || Is("mark-happened-once") || Is("mark-happened") || Is("finish-game") || Is("do-not-advance-time")) return null;
            diagnostics.Add(new DslDiagnostic("SEGDSL102", $"Unknown Repeat modifier '{Current.Text}'. Expected 'once' or 'forever'.", Current.Span));
            return null;
        }
        private (DslExpression? Condition, IReadOnlyList<DslStatement> Body) ParseBlockWithClause(string clause, bool implicitConsecutiveAdd = false)
        {
            SkipTerminators(); DslExpression? condition = null; var body = new List<DslStatement>();
            while (!Is("end") && !(implicitConsecutiveAdd && Is("add")) && Current.Kind != DslTokenKind.EndOfFile)
            {
                if (Is(clause)) { Take(); condition = ArgumentValue(); RequireLineEnd(); }
                else body.Add(ReadStatement());
                SkipTerminators();
            }
            if (implicitConsecutiveAdd && Is("add"))
            {
                // The next add belongs to the same sibling chain. Leave it
                // untouched so the enclosing body can parse it.
            }
            else
            {
                Need("end");
            }
            return (condition, body);
        }
        private IReadOnlyList<DslStatement> ParseBody(bool colon)
        {
            if (colon) Need(":"); SkipTerminators(); var body = new List<DslStatement>();
            while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile) { body.Add(ReadStatement()); SkipTerminators(); }
            Need("end"); return body;
        }
        private DslStatement ParseStatement(string keyword, SourceSpan span)
        {
            profile.Count("statements");
            var category = StatementCategory(keyword);
            return profile.Measure("ParseStatement." + category, () => ParseStatementCore(keyword, span));
        }
        private string StatementCategory(string keyword)
        {
            if (keyword == "if") return "if";
            if (keyword is "ret" or "return") return "return";
            if (keyword is "var") return "variable-declaration";
            if (keyword == "for") return "for";
            if (keyword is "next") return "next";
            if (keyword is "add") return "add-cycle";
            if (keyword is "mark-happened" or "mark-happened-once") return "mark-happened";
            if (keyword == "named-cutscene") return "named-cutscene";
            if (keyword is "text-input") return "call";
            if (Is(":")) return "dialogue";
            if (Is("++")) return "increment";
            if (Is(".") && position + 1 < tokens.Count && tokens[position + 1].Kind == DslTokenKind.Identifier) return "member-access/call";
            if (Is("=") || Is("+=") || Is("-=")) return "assignment";
            return "call";
        }
        private DslStatement ParseStatementCore(string keyword, SourceSpan span)
        {
            switch (keyword)
            {
                case "if": return ParseIf(span); case "ret": return new ReturnStatement(Is(DslTokenKind.NewLine) || Is(DslTokenKind.Semicolon) || Is(DslTokenKind.EndOfFile) ? null : ArgumentValue(), span); case "nar": if (Is(":")) Take(); return new NarStatement(RawTextAfterKeyword(), span);
                case "nar-room": if (Is(":")) Take(); return new NarRoomStatement(RawTextAfterKeyword(), span); case "call": Error("The 'call' keyword is no longer part of the DSL syntax."); return new CallStatement(new IdentifierExpression("_error", span), span);
                case "var":
                {
                    var nameToken = WordToken();
                    var name = nameToken.Text;
                    string? type = null;
                    if (Is(DslTokenKind.Colon)) { Take(); type = ParseTypeName(); }
                    Need("=");
                    return new VariableDeclaration(name, RootExpression(), span) { Type = type, NameSpan = nameToken.Span };
                }
                case "for":
                {
                    var item = Word();
                    Need("in");
                    var collection = ArgumentValue();
                    Need(":");
                    var body = ParseUntilEnd();
                    Need("end");
                    return new ForStatement(item, collection, body, span);
                }
                case "next": return new NextCycleStatement(ArgumentValue(), span); case "add": return ParseAdd(span);
                case "makes-no-sense": return new MakesNoSenseStatement(span); case "prevent-room-change": return new PreventRoomChangeStatement(span); case "mark-happened-once": return new MarkHappenedOnceStatement(ArgumentValue(), span); case "mark-happened": return new MarkHappenedStatement(ArgumentValue(), span); case "finish-game": return new FinishGameStatement(span); case "do-not-advance-time": return new DoNotAdvanceTimeStatement(span);
                case "named-cutscene": return ParseNamedCutscene(span);
                case "text-input": return new TextInputStatement(ArgumentValue(), span);
                case "when": case "phrase": case "exp": case "possible-when":
                {
                    var value = ArgumentValue();
                    return new CallStatement(new CallExpression(keyword, new[] { new DslArgument(null, value, value.Span) }, span)
                    { NameSpan = span }, span);
                }
                case "nar-img": return ParseNarImg(span);
                default:
                    if (Is(":")) return ParseDialogue(keyword, span);
                    position--; // parse the complete operation/assignment target
                    return ParseOperation(span);
            }
        }

        private DslStatement ParseOperation(SourceSpan span)
        {
            var target = Atom();
            if (Is("++") && target is IdentifierExpression increment)
            {
                Take(); return new IncrementStatement(increment.Name, span) { NameSpan = increment.Span };
            }
            if (Is("=") || Is("+=") || Is("-="))
            {
                var op = Take().Text;
                var value = RootExpression();
                if (target is IdentifierExpression name)
                    return new AssignmentStatement(name.Name, op, value, span) { NameSpan = name.Span };
                if (target is MemberAccessExpression member && op == "=")
                    return new AssignmentStatement(member.MemberName, op, value, span)
                    { Receiver = member.Receiver, MemberName = member.MemberName, MemberSpan = member.MemberSpan };
                Error("Invalid assignment target.");
                return new AssignmentStatement("_error", op, value, span);
            }
            if (IsCallTarget(target) && CanStartArgument())
                return new CallStatement(Invocation(target, ReadArguments()), span);
            if (target is CallExpression)
                return new CallStatement(target, span);
            Error("Expected an explicit call: use arguments or () for a zero-argument call.");
            return new CallStatement(target, span);
        }
        private DialogueStatement ParseDialogue(string character, SourceSpan span)
        {
            var colon = Take();
            var lineEnd = sourceText.IndexOf('\n', colon.Span.Start + colon.Span.Length);
            if (lineEnd < 0) lineEnd = sourceText.Length;
            var contentStart = colon.Span.Start + colon.Span.Length;
            if (FindInstaMarker(sourceText.Substring(contentStart, Math.Max(0, lineEnd - contentStart))) < 0)
                return new DialogueStatement(character, RawText(contentStart), span) { CharacterSpan = span };
            return ParseNarrativeLine(character, span, colon, (text, insta) => new DialogueStatement(character, text, span) { CharacterSpan = span, Insta = insta });
        }
        private T ParseNarrativeLine<T>(string keyword, SourceSpan span, DslToken colon, Func<DslExpression, DslExpression?, T> factory)
        {
            var lineEnd = sourceText.IndexOf('\n', colon.Span.Start + colon.Span.Length);
            if (lineEnd < 0) lineEnd = sourceText.Length;
            var contentStart = colon.Span.Start + colon.Span.Length;
            var content = sourceText.Substring(contentStart, Math.Max(0, lineEnd - contentStart));
            var marker = FindInstaMarker(content);
            DslExpression? insta = null;
            var textEnd = marker < 0 ? content.Length : marker;
            if (marker >= 0)
            {
                var markerOffset = contentStart + marker;
                while (position < tokens.Count && tokens[position].Span.Start < markerOffset) position++;
                Need("insta"); Need(":"); insta = ArgumentValue();
                if (Current.Kind == DslTokenKind.Comma)
                    Error("The runtime dial API accepts one insta argument; multiple insta arguments are not supported.");
                while (Current.Kind != DslTokenKind.NewLine && Current.Kind != DslTokenKind.EndOfFile) Take();
            }
            else
            {
                while (Current.Kind != DslTokenKind.NewLine && Current.Kind != DslTokenKind.EndOfFile) Take();
            }
            var text = StripComment(content.Substring(0, textEnd)).Trim();
            if (text.Length == 0) Error("Dialogue text cannot be empty.");
            var expression = new LiteralExpression(text, text.Length >= 2 && text[0] == '"' && text[text.Length - 1] == '"' ? "string" : "raw-string", SpanAt(contentStart, text.Length));
            return factory(expression, insta);
        }
        private static int FindInstaMarker(string content)
        {
            var quoted = false;
            for (var i = 0; i + 5 < content.Length; i++)
            {
                if (content[i] == '"' && (i == 0 || content[i - 1] != '\\')) quoted = !quoted;
                if (!quoted && content.IndexOf("insta:", i, StringComparison.Ordinal) == i
                    && (i == 0 || !char.IsLetterOrDigit(content[i - 1]) && content[i - 1] != '_')) return i;
            }
            return -1;
        }
        private NamedCutsceneStatement ParseNamedCutscene(SourceSpan span)
        {
            var id = WordToken(); SkipHeaderNewLines(); var title = ArgumentValue(); var args = new List<DslExpression>();
            while (Current.Kind != DslTokenKind.EndOfFile)
            {
                SkipHeaderNewLines();
                if (Is(":") || Current.Kind == DslTokenKind.EndOfFile) break;
                // Named-cutscene arguments are normally simple atoms, but a
                // generated C# array is emitted as the existing SEG list
                // literal. Parse that structured expression instead of
                // letting ParseSimpleExpression stall on '['.
                args.Add(ArgumentValue());
            }
            Need(":"); return new NamedCutsceneStatement(id.Text, title, args, ParseBody(false), span) { IdSpan = id.Span };
        }
        private void SkipHeaderNewLines() { while (Current.Kind == DslTokenKind.NewLine) Take(); }
        private NarImgStatement ParseNarImg(SourceSpan span)
        {
            var path = ParseSimpleExpression(); string? size = null; var show = false;
            while (!Is(":") && Current.Kind != DslTokenKind.NewLine && Current.Kind != DslTokenKind.EndOfFile)
            {
                var modifier = Word();
                if (modifier == "size") size = Word();
                else if (modifier == "show-in-text") show = true;
                else Error($"Unknown nar-img modifier '{modifier}'.");
            }
            Need(":"); return new NarImgStatement(path, size, show, RawTextAfterKeyword(), span);
        }
        private DslExpression ParseSimpleExpression()
        {
            var span = Current.Span;
            if (Current.Kind == DslTokenKind.String) return new LiteralExpression(Take().Text, "string", span);
            if (Current.Kind == DslTokenKind.Number) return new LiteralExpression(Take().Text, "number", span);
            if (Is("null")) { Take(); return new LiteralExpression("null", "null", span); }
            var token = WordToken(); return new IdentifierExpression(token.Text, token.Span);
        }
        private IfStatement ParseIf(SourceSpan span)
        {
            var branches = new List<(DslExpression Condition, IReadOnlyList<DslStatement> Body)>(); var condition = ArgumentValue(); Need(":"); branches.Add((condition, ParseUntilBranchBoundary())); IReadOnlyList<DslStatement>? otherwise = null;
            while (Is("elif")) { Take(); var c = ArgumentValue(); Need(":"); branches.Add((c, ParseUntilBranchBoundary())); }
            if (Is("else")) { Take(); Need(":"); otherwise = ParseUntilEnd(); }
            Need("end"); return new(branches, otherwise, span);
        }
        private IReadOnlyList<DslStatement> ParseUntilBranchBoundary()
        { SkipTerminators(); var body = new List<DslStatement>(); while (!Is("elif") && !Is("else") && !Is("end") && Current.Kind != DslTokenKind.EndOfFile) { body.Add(ReadStatement()); SkipTerminators(); } return body; }
        private IReadOnlyList<DslStatement> ParseUntilEnd()
        { SkipTerminators(); var body = new List<DslStatement>(); while (!Is("end") && Current.Kind != DslTokenKind.EndOfFile) { body.Add(ReadStatement()); SkipTerminators(); } return body; }
        private DslExpression RawTextAfterKeyword()
        {
            var start = Current.Span.Start;
            var end = sourceText.IndexOf('\n', start);
            if (end < 0) end = sourceText.Length;
            while (position < tokens.Count && tokens[position].Kind != DslTokenKind.NewLine && tokens[position].Kind != DslTokenKind.EndOfFile) position++;
            var text = StripComment(sourceText.Substring(Math.Min(start, sourceText.Length), Math.Max(0, end - Math.Min(start, sourceText.Length)))).Trim();
            if (text.Length == 0) Error("Narrative text cannot be empty.");
            return new LiteralExpression(text, "raw-string", Current.Span);
        }
        private DslExpression RawText(int start)
        {
            var end = sourceText.IndexOf('\n', start); if (end < 0) end = sourceText.Length;
            while (position < tokens.Count && tokens[position].Kind != DslTokenKind.NewLine && tokens[position].Kind != DslTokenKind.EndOfFile) position++;
            var actualStart = Math.Min(start, sourceText.Length);
            var text = StripComment(sourceText.Substring(actualStart, Math.Max(0, end - actualStart))).Trim();
            if (text.Length == 0) Error("Dialogue text cannot be empty.");
            return new LiteralExpression(text, text.Length >= 2 && text[0] == '"' && text[text.Length - 1] == '"' ? "string" : "raw-string", SpanAt(actualStart, text.Length));
        }
        private static string StripComment(string text)
        {
            for (var i = 0; i + 1 < text.Length; i++)
                if (text[i] == '/' && text[i + 1] == '/' && (i == 0 || char.IsWhiteSpace(text[i - 1])))
                    return text.Substring(0, i);
            return text;
        }
        // New syntax: only a complete operation or assignment RHS permits
        // a bare invocation. Parenthesized arguments delimit nested calls.
        private bool CanStartArgument()
        {
            return (Current.Kind is DslTokenKind.Identifier or DslTokenKind.Number or DslTokenKind.String
                or DslTokenKind.LParen or DslTokenKind.LBracket)
                && Current.Text is not ("and" or "or" or "not" or "if" or "then" or "else" or "elif"
                    or "end" or "when" or "with" or "for" or "here" or "exists"
                    or "not-seen-recently" or "was-seen-at-least-once");
        }

        private static bool IsCallTarget(DslExpression e) => e is IdentifierExpression or MemberAccessExpression;
        private DslExpression Invocation(DslExpression target, IReadOnlyList<DslArgument> args) => target switch
        {
            IdentifierExpression name => new CallExpression(name.Name, args, name.Span) { NameSpan = name.Span },
            MemberAccessExpression member => new CallExpression(member.MemberName, args, member.Span)
                { Receiver = member.Receiver, NameSpan = member.MemberSpan },
            _ => throw new InvalidOperationException("Invalid invocation target.")
        };

        private IReadOnlyList<DslArgument> ReadArguments(bool insideParentheses = false)
        {
            if (Is("(") && position + 1 < tokens.Count && tokens[position + 1].Text == ")")
            {
                Take(); Take();
                if (insideParentheses) Error("Use (f), not (f ()), for nested zero-argument calls.");
                return Array.Empty<DslArgument>();
            }
            var args = new List<DslArgument>();
            while (CanStartArgument())
            {
                var span = Current.Span;
                string? name = null;
                if (Current.Kind == DslTokenKind.Identifier && position + 1 < tokens.Count && tokens[position + 1].Text == "=")
                { name = Take().Text; Take(); }
                args.Add(new DslArgument(name, ArgumentValue(), span));
                if (insideParentheses) SkipNewLines();
            }
            return args;
        }

        private DslExpression RootExpression(bool insideParentheses = false)
        {
            SkipNewLines();
            var left = Prefix();
            if (insideParentheses) SkipNewLines();
            if (IsCallTarget(left) && CanStartArgument())
                return Invocation(left, ReadArguments(insideParentheses));
            return BinaryRest(left, 0);
        }

        private DslExpression Expression(int minimumPrecedence = 0)
            => BinaryRest(Prefix(), minimumPrecedence);

        private DslExpression BinaryRest(DslExpression left, int minimumPrecedence)
        {
            while (true)
            {
                ConsumeExpressionContinuation();
                var precedence = Precedence(Current.Text);
                if (precedence <= minimumPrecedence) break;
                var op = Take().Text;
                if (IsComparison(op) && left is BinaryExpression b && IsComparison(b.Operator))
                    diagnostics.Add(new DslDiagnostic("SEGDSL105", "Chained comparisons are not supported; use an explicit logical expression.", Current.Span));
                left = new BinaryExpression(op, left, Expression(precedence), left.Span);
            }
            return left;
        }

        private void ConsumeExpressionContinuation()
        {
            if (!Is(DslTokenKind.NewLine)) return;
            int next = position;
            while (tokens[next].Kind == DslTokenKind.NewLine) next++;
            if (Precedence(tokens[next].Text) > 0) while (position < next) Take();
        }
        private static int Precedence(string op) => op switch
        { "or" => 1, "and" => 2, "not" => 3, "==" or "!=" or ">" or ">=" or "<" or "<=" => 4, "+" or "-" => 5, "*" or "/" or "%" => 6, _ => 0 };
        private static bool IsComparison(string op) => op is "==" or "!=" or ">" or ">=" or "<" or "<=";

        private DslExpression Prefix()
        {
            SkipNewLines(); var span = Current.Span;
            if (Is("not")) { Take(); return new UnaryExpression("not", Expression(Precedence("not")), span); }
            if (Is("exists")) return ParseExists(span);
            if (Is("if"))
            {
                Take(); var condition = ArgumentValue(); Need("then");
                var whenTrue = ArgumentValue(); Need("else");
                return new ConditionalExpression(condition, whenTrue, ArgumentValue(), span);
            }
            var value = Atom();
            if (value is IdentifierExpression identifier)
            {
                if (Is("not-seen-recently")) { Take(); return new CallExpression("not-seen-recently", new[] { new DslArgument(null, identifier, span), new DslArgument(null, Prefix(), Current.Span) }, span); }
                if (Is("was-seen-at-least-once")) { Take(); return new CallExpression("was-seen-at-least-once", new[] { new DslArgument(null, identifier, span) }, span); }
            }
            return value;
        }

        private DslExpression ArgumentValue()
        {
            if (Current.Text is "not" or "if" or "exists" or "and" or "or")
                Error("Compound arguments must be parenthesized.");
            return Atom();
        }

        private DslExpression Atom()
        {
            var span = Current.Span;
            DslExpression value;
            if (Is("("))
            {
                Take(); SkipNewLines();
                var inner = RootExpression(true);
                SkipNewLines(); Need(")");
                // (name) / (receiver.method) explicitly denote zero-arg calls.
                // WHERE consumes its own delimiter, not this rule.
                value = IsCallTarget(inner) ? Invocation(inner, Array.Empty<DslArgument>())
                    : inner is CallExpression ? inner : new ParenthesizedExpression(inner, span);
            }
            else if (Is("["))
            {
                Take(); SkipTerminators();
                if (Is("from")) value = ParseListComprehension(span);
                else
                {
                    var elements = new List<DslExpression>();
                    while (!Is("]") && !Is(DslTokenKind.EndOfFile))
                    {
                        elements.Add(Expression()); SkipTerminators();
                        if (!Is(",")) break;
                        Take(); SkipTerminators();
                    }
                    Need("]"); value = new ListExpression(elements, span);
                }
            }
            else if (Is(DslTokenKind.String)) return new LiteralExpression(Take().Text, "string", span);
            else if (Is(DslTokenKind.Number)) return new LiteralExpression(Take().Text, "number", span);
            else if (Is("true") || Is("false")) return new LiteralExpression(Take().Text, "bool", span);
            else if (Is("null")) { Take(); return new LiteralExpression("null", "null", span); }
            else if (Is("new-cycle")) { Take(); return new LiteralExpression("new-cycle", "cycle", span); }
            else if (Is("ref")) { Take(); return new FunctionReferenceExpression(Word(), span); }
            else if (Is("this")) { Take(); value = new ThisExpression(span); }
            else
            {
                var identifier = WordToken();
                value = new IdentifierExpression(identifier.Text, identifier.Span);
            }
            while (Is("."))
            {
                Take(); var member = WordToken();
                value = new MemberAccessExpression(value, member.Text, value.Span) { MemberSpan = member.Span };
            }
            return value;
        }

        private ExistsExpression ParseExists(SourceSpan span)
        {
            Take(); Need("["); SkipTerminators(); Need("from");
            var collection = ArgumentValue();
            var item = WordToken(); SkipTerminators(); Need("where"); SkipNewLines();
            var predicate = ArgumentValue(); SkipTerminators(); Need("]");
            return new ExistsExpression(collection, item.Text, predicate, span) { ItemSpan = item.Span };
        }

        private ListComprehensionExpression ParseListComprehension(SourceSpan span)
        {
            Need("from"); var collection = ArgumentValue(); var item = WordToken();
            SkipTerminators(); Need("where"); SkipNewLines();
            var groupingSpan = Current.Span;
            Need("("); var predicate = RootExpression(); SkipNewLines(); Need(")");
            SkipTerminators(); Need("select"); SkipNewLines();
            var selector = ArgumentValue(); SkipTerminators(); Need("]");
            return new ListComprehensionExpression(collection, item.Text,
                new ParenthesizedExpression(predicate, groupingSpan), selector, span) { ItemSpan = item.Span };
        }
    }
}
