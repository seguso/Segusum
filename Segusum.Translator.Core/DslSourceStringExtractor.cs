using Segusum.Scripting.Core;

namespace Segusum.Translator.Core;

public sealed class DslSourceStringExtractor
{
    public IReadOnlyList<SourceString> Extract(string root, IEnumerable<string>? relativeFiles = null)
    {
        var files = relativeFiles?.ToArray() ?? Directory.EnumerateFiles(root, "*.seg", SearchOption.AllDirectories)
            .Where(x => !x.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj" or ".git"))
            .Select(x => Path.GetRelativePath(root, x)).ToArray();
        var result = new List<SourceString>();
        foreach (var relativePath in files)
        {
            var path = Path.Combine(root, relativePath);
            if (!File.Exists(path)) continue;
            var document = DslParser.Parse(new DslSource(relativePath, File.ReadAllText(path))).Document;
            foreach (var declaration in document.Declarations)
            {
                if (declaration is NamedCutsceneIdDeclaration scene)
                    foreach (var property in scene.Properties)
                        if (property.Name == "title") Add(result, property.Value, relativePath, property.Value.Span.Line);
                if (declaration is ExpGroupDeclaration { Intro: { } groupIntro })
                    Add(result, groupIntro, relativePath, groupIntro.Span.Line);
                if (declaration is ObjectDeclaration entity)
                {
                    foreach (var property in entity.Properties)
                        if (DslObjectSemantics.IsTranslatable(property.Name))
                            Add(result, property.Value, relativePath, property.Value.Span.Line);
                    foreach (var context in entity.ExplanationContexts)
                        if (context.Intro != null) Add(result, context.Intro, relativePath, context.Intro.Span.Line);
                    if (entity.DynamicName != null)
                    {
                        Walk(entity.DynamicName.Body, result, relativePath);
                        foreach (var literal in DslRoomSemantics.DynamicNameLiterals(entity.DynamicName.Body))
                            Add(result, literal, relativePath, literal.Span.Line);
                    }
                }
                if (declaration is TextEntityDeclaration textEntity)
                    foreach (var property in textEntity.Properties)
                        if (DslTextEntitySemantics.IsTranslatable(textEntity.Keyword, property.Name))
                            Add(result, property.Value, relativePath, property.Value.Span.Line);
                if (declaration is ObjectiveDeclaration goal)
                    foreach (var property in goal.Properties)
                        if (DslObjectiveSemantics.IsTranslatable(property.Name))
                            Add(result, property.Value, relativePath, property.Value.Span.Line);
                if (declaration is RoomDeclaration room)
                {
                    foreach (var property in room.Properties)
                        if (DslRoomSemantics.IsTranslatable(property.Name) &&
                            DslRoomSemantics.TryGetString(property.Value, out var literal))
                            Add(result, literal, relativePath, literal.Span.Line);
                    Walk(DslRoomSemantics.ValueAndPreparationStatements(room), result, relativePath);
                    if (room.DynamicName != null)
                        foreach (var literal in DslRoomSemantics.DynamicNameLiterals(room.DynamicName.Body)) Add(result, literal, relativePath, literal.Span.Line);
                    if (room.RoomChanged != null)
                    {
                        if (room.RoomChanged.Phrase != null) Add(result, room.RoomChanged.Phrase, relativePath, room.RoomChanged.Phrase.Span.Line);
                        Walk(room.RoomChanged.Body, result, relativePath);
                    }
                }
                if (declaration is DefaultPrepareRoomDeclaration fallback) Walk(fallback.Body, result, relativePath);
                if (declaration is PrepareDialogDeclaration dialog) Walk(dialog.Body, result, relativePath);
                if (declaration is FunctionDeclaration function) Walk(function.Body, result, relativePath);
                if (declaration is HandlerDeclaration handler)
                {
                    if (handler.Phrase is not null) Add(result, handler.Phrase, relativePath, handler.Phrase.Span.Line);
                    Walk(handler.Body, result, relativePath);
                }
                if (declaration is CycleElementDeclaration cycle) Walk(cycle.Body, result, relativePath);
                if (declaration is BeforeRoomChangeDeclaration beforeRoomChange) Walk(beforeRoomChange.Body, result, relativePath);
                if (declaration is AfterActionExecutedDeclaration afterActionExecuted) Walk(afterActionExecuted.Body, result, relativePath);
                if (declaration is BeforeActionExecutedDeclaration beforeActionExecuted) Walk(beforeActionExecuted.Body, result, relativePath);
                if (declaration is StartGameDeclaration startGame) Walk(startGame.Body, result, relativePath);
                if (declaration is InvariantConditionsDeclaration invariant) Walk(invariant.Body, result, relativePath);
            }
        }
        return result.GroupBy(x => x.Value, StringComparer.Ordinal).Select(x => x.First()).ToArray();
    }

    private static void Walk(IEnumerable<DslStatement> body, List<SourceString> result, string path)
    {
        foreach (var statement in body)
        {
            switch (statement)
            {
                case NarStatement narrative: Add(result, narrative.Text, path, narrative.Text.Span.Line); break;
                case NarRoomStatement narrative: Add(result, narrative.Text, path, narrative.Text.Span.Line); break;
                case NarImgStatement narrative: Add(result, narrative.Text, path, narrative.Text.Span.Line); break;
                case DialogueStatement dialogue: Add(result, dialogue.Text, path, dialogue.Text.Span.Line); break;
                case CallStatement { Expression: CallExpression call } when DslNarrativeCallSemantics.TryGetTextArgument(call, out var text):
                    Add(result, text, path, text.Span.Line); break;
                case IfStatement conditional:
                    foreach (var branch in conditional.Branches) Walk(branch.Body, result, path);
                    if (conditional.ElseBody is not null) Walk(conditional.ElseBody, result, path);
                    break;
                case AddCycleElementStatement cycle: Walk(cycle.Body, result, path); break;
                case NamedCutsceneStatement cutscene:
                    Add(result, cutscene.Title, path, cutscene.Title.Span.Line);
                    Walk(cutscene.Body, result, path);
                    break;
            }
        }
    }

    private static void Add(List<SourceString> result, DslExpression expression, string path, int line)
    {
        if (expression is LiteralExpression literal && DslLiteralSemantics.IsStringLiteral(literal))
            result.Add(new SourceString(DslLiteralSemantics.DecodeForTranslation(literal), path, line));
    }
}
