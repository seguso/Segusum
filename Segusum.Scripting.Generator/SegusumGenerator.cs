using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Segusum.Scripting.Core;
using Segusum.Scripting.Semantics;

namespace Segusum.Scripting.Generator;

[Generator]
public sealed class SegusumGenerator : IIncrementalGenerator
{
    private readonly bool legacyVerification;
    public SegusumGenerator() { }

    // Offline differential verification only. Roslyn's normal parameterless
    // constructor always selects the production parser; no fallback.
    public static SegusumGenerator CreateLegacyVerificationGenerator() => new SegusumGenerator(true);
    private SegusumGenerator(bool legacyVerification) => this.legacyVerification = legacyVerification;

    private static readonly DiagnosticDescriptor Error = new("SEGDSL200", "Segusum DSL error", "{0}", "Segusum DSL", DiagnosticSeverity.Error, true);
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var files = context.AdditionalTextsProvider.Where(x => x.Path.EndsWith(".seg", StringComparison.OrdinalIgnoreCase))
            .Select((x, ct) => new DslSource(x.Path, x.GetText(ct)?.ToString() ?? ""));
        context.RegisterSourceOutput(files.Collect().Combine(context.CompilationProvider), (sp, pair) => Generate(sp, pair.Left, pair.Right, legacyVerification));
    }
    private static void Generate(SourceProductionContext sp, ImmutableArray<DslSource> sources, Compilation compilation, bool legacyVerification)
    {
        try { GenerateCore(sp, sources, compilation, legacyVerification); }
        catch (Exception ex)
        {
            var details = ex.ToString().Replace("\r\n", " | ").Replace("\n", " | ").Replace("\r", " | ");
            sp.ReportDiagnostic(Diagnostic.Create(Error, Location.None, "Segusum generator failure: " + details));
        }
    }
    private static void GenerateCore(SourceProductionContext sp, ImmutableArray<DslSource> sources, Compilation compilation, bool legacyVerification)
    {
        var parsed = sources.Select(x => (Source: x, Result: legacyVerification ? DslParser.ParseLegacy(x) : DslParser.Parse(x))).ToArray();
        foreach (var item in parsed) foreach (var diagnostic in item.Result.Diagnostics) sp.ReportDiagnostic(Diagnostic.Create(Error, ToLocation(diagnostic.Span), diagnostic.Message));
        var worldAttribute = compilation.GetTypeByMetadataName("Seg.SegusumWorldAttribute");
        var worldMap = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        foreach (var type in compilation.Assembly.GlobalNamespace.GetNamespaceMembers().SelectMany(NamespaceTypes))
        {
            var attribute = type.GetAttributes().FirstOrDefault(x => SymbolEqualityComparer.Default.Equals(x.AttributeClass, worldAttribute));
            if (attribute == null) continue;
            var id = attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is string value ? value : "";
            var location = type.Locations.FirstOrDefault() ?? Location.None;
            if (string.IsNullOrWhiteSpace(id)) { sp.ReportDiagnostic(Diagnostic.Create(Error, location, "SegusumWorld id cannot be empty.")); continue; }
            if (!DerivesWorldBase(type)) { sp.ReportDiagnostic(Diagnostic.Create(Error, location, $"World '{id}' must derive from Seg.WorldBase.")); continue; }
            if (!IsPartial(type)) { sp.ReportDiagnostic(Diagnostic.Create(Error, location, $"World '{id}' must be declared partial.")); continue; }
            if (worldMap.ContainsKey(id)) sp.ReportDiagnostic(Diagnostic.Create(Error, location, $"Duplicate SegusumWorld id '{id}'."));
            else worldMap[id] = type;
        }
        if (parsed.Any(x => x.Result.Document.WorldId == null)) return;
        var groupedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in parsed.GroupBy(x => x.Result.Document.WorldId!, StringComparer.Ordinal))
        {
            if (!worldMap.TryGetValue(group.Key, out var world))
            {
                sp.ReportDiagnostic(Diagnostic.Create(Error, Location.None, $"Unknown SegusumWorld id '{group.Key}'."));
                continue;
            }
            groupedIds.Add(group.Key);
            GenerateWorld(sp, group.SelectMany(x => x.Result.Document.Declarations).ToArray(), compilation, world, group.Key);
        }
        foreach (var entry in worldMap.Where(x => !groupedIds.Contains(x.Key))) GenerateWorld(sp, Array.Empty<DslDeclaration>(), compilation, entry.Value, entry.Key);
    }
    private static void GenerateWorld(SourceProductionContext sp, IReadOnlyList<DslDeclaration> declarations, Compilation compilation, INamedTypeSymbol world, string worldId)
    {
        var semanticDiagnostics = new List<DslDiagnostic>();
        var binder = new DslBinder(compilation, world, semanticDiagnostics.Add);
        binder.Bind(declarations);
        foreach (var diagnostic in semanticDiagnostics) sp.ReportDiagnostic(Diagnostic.Create(Error, ToLocation(diagnostic.Span), diagnostic.Message));
        if (semanticDiagnostics.Count != 0) return;
        declarations = DslRoomSemantics.ExpandRoomHandlers(declarations);
        var sb = new StringBuilder(SegusumGeneratedSource.Marker + "\n#nullable enable\n#line hidden\nusing System;\nusing Seg;\nusing System.Linq;\nusing static Seg.Utils;\n");
        sb.Append("namespace ").Append(world.ContainingNamespace.ToDisplayString()).Append(";\n\n");
        sb.Append("partial class ").Append(world.Name).AppendLine("\n{");
        foreach (var room in declarations.OfType<RoomDeclaration>())
        {
            EmitLine(sb, room.Span);
            sb.Append(" private Room ").Append(Name(room.Name)).AppendLine(" = new Room");
            sb.AppendLine(" {");
            foreach (var property in room.Properties)
            {
                DslRoomSemantics.TryGetString(property.Value, out var literal);
                EmitLine(sb, property.Span);
                sb.Append("  ").Append(property.Name).Append(" = ").Append(Emit(literal, binder.Model));
                if (DslRoomSemantics.IsTranslatable(property.Name)) sb.Append(".translatable()");
                sb.AppendLine(",");
                EmitDefaultLine(sb);
            }
            sb.AppendLine(" };");
            EmitDefaultLine(sb);
        }
        foreach (var goal in declarations.OfType<ObjectiveDeclaration>())
        {
            EmitLine(sb, goal.Span);
            sb.Append(" private Objective ").Append(Name(goal.Name)).AppendLine(" = new Objective");
            sb.AppendLine(" {");
            foreach (var property in goal.Properties.Where(p =>
                goal.CustomExplanations == null || !DslExplanationLinkSemantics.IsDeferredText(p.Name)))
            {
                DslRoomSemantics.TryGetString(property.Value, out var literal);
                EmitLine(sb, property.Span);
                sb.Append("  ").Append(property.Name).Append(" = ").Append(Emit(literal, binder.Model));
                if (DslObjectiveSemantics.IsTranslatable(property.Name)) sb.Append(".translatable()");
                sb.AppendLine(",");
                EmitDefaultLine(sb);
            }
            sb.AppendLine(" };");
            EmitDefaultLine(sb);
        }
        foreach (var entity in declarations.OfType<ObjectDeclaration>()
                     .OrderBy(x => x.Span.Path, StringComparer.Ordinal).ThenBy(x => x.Span.Start))
        {
            EmitLine(sb, entity.Span);
            sb.Append(" private ").Append(entity.RuntimeType).Append(' ').Append(Name(entity.Name))
                .Append(" = new ").AppendLine(entity.RuntimeType);
            sb.AppendLine(" {");
            foreach (var property in entity.Properties.Where(p =>
                entity.CustomExplanations == null || !DslExplanationLinkSemantics.IsDeferredText(p.Name)))
            {
                EmitLine(sb, property.Span);
                sb.Append("  ").Append(property.Name).Append(" = ").Append(Emit(property.Value, binder.Model));
                if (DslObjectSemantics.IsTranslatable(property.Name)) sb.Append(".translatable()");
                sb.AppendLine(",");
                EmitDefaultLine(sb);
            }
            sb.AppendLine(" };");
            EmitDefaultLine(sb);
        }
        foreach (var entity in declarations.OfType<TextEntityDeclaration>()
                     .OrderBy(x => x.Span.Path, StringComparer.Ordinal).ThenBy(x => x.Span.Start))
        {
            EmitLine(sb, entity.Span);
            sb.Append(" private ").Append(entity.RuntimeType).Append(' ').Append(Name(entity.Name))
                .Append(" = new ").Append(entity.RuntimeType).Append('(');
            // Explanation constructors are positional; TextInput has optional
            // named parameters, whose omission preserves the original defaults.
            var properties = entity.Keyword == "text-input" ? entity.Properties :
                DslTextEntitySemantics.Properties(entity.Keyword).Select(name => entity.Properties.Single(p => p.Name == name)).ToArray();
            var first = true;
            foreach (var property in properties)
            {
                if (!first) sb.Append(", ");
                first = false;
                if (entity.Keyword == "text-input") sb.Append(property.Name).Append(": ");
                sb.Append(Emit(property.Value, binder.Model));
                if (DslTextEntitySemantics.IsTranslatable(entity.Keyword, property.Name)) sb.Append(".translatable()");
            }
            sb.AppendLine(");");
            EmitDefaultLine(sb);
        }
        foreach (var visual in declarations.OfType<VisualDeclaration>()
                     .OrderBy(x => x.Span.Path, StringComparer.Ordinal).ThenBy(x => x.Span.Start))
        {
            EmitLine(sb, visual.Span);
            sb.Append(" private ").Append(visual.RuntimeType).Append(' ').Append(Name(visual.Name))
                .Append(" = new ").AppendLine(visual.RuntimeType);
            sb.AppendLine(" {");
            foreach (var property in visual.Properties)
            {
                EmitLine(sb, property.Span);
                sb.Append("  ").Append(property.Name).Append(" = ").Append(Emit(property.Value, binder.Model)).AppendLine(",");
                EmitDefaultLine(sb);
            }
            sb.AppendLine(" };");
            EmitDefaultLine(sb);
        }
        foreach (var state in declarations.OfType<StateDeclaration>())
        {
            EmitLine(sb, state.Span);
            sb.Append(" private ").Append(Type(state.Type)).Append(' ').Append(Name(state.Name));
            if (state.Initializer != null) sb.Append(" = ").Append(Emit(state.Initializer, binder.Model, state.Type));
            sb.AppendLine(";");
            EmitDefaultLine(sb);
        }
        foreach (var cycle in declarations.OfType<CycleDeclaration>()) { EmitLine(sb, cycle.Span); sb.Append(" private readonly Cycle ").Append(Name(cycle.Variable)).AppendLine(" = new Cycle();"); EmitDefaultLine(sb); }
        foreach (var element in declarations.SelectMany(AllCycleElements).GroupBy(x => Name(x.Id), StringComparer.Ordinal).Select(x => x.First()).Where(x => world.GetMembers(Name(x.Id)).Length == 0))
        { EmitLine(sb, element.Span); sb.Append(" public CycleElemId ").Append(Name(element.Id)).AppendLine(" { get; set; } = new();"); EmitDefaultLine(sb); }
        var explicitSceneIds = declarations.OfType<NamedCutsceneIdDeclaration>().ToArray();
        foreach (var scene in explicitSceneIds)
        {
            EmitLine(sb, scene.Span);
            sb.Append(" private NamedCutSceneId ").Append(Name(scene.Name)).Append(" = new NamedCutSceneId { serId = ")
                .Append(Emit(scene.Properties.Single(p => p.Name == "serId").Value, binder.Model))
                .Append(", titleUntranslated = ").Append(Emit(scene.Properties.Single(p => p.Name == "title").Value, binder.Model))
                .AppendLine(".translatable() };");
            EmitDefaultLine(sb);
        }
        var explicitSceneNames = new HashSet<string>(explicitSceneIds.Select(s => Name(s.Name)), StringComparer.OrdinalIgnoreCase);
        foreach (var id in declarations.SelectMany(AllNamedCutscenes).GroupBy(x => Name(x.Id), StringComparer.Ordinal).Select(x => x.First())
            .Where(x => !explicitSceneNames.Contains(Name(x.Id)) && world.GetMembers(Name(x.Id)).Length == 0))
        { EmitLine(sb, id.Span); sb.Append(" public NamedCutSceneId ").Append(Name(id.Id)).Append(" = new NamedCutSceneId { serId = \"").Append(EscapeString(id.Id)).Append("\", titleUntranslated = ").Append(Emit(id.Title, binder.Model)).AppendLine(".translatable() };"); EmitDefaultLine(sb); }
        foreach (var function in declarations.OfType<FunctionDeclaration>()) EmitFunction(sb, function, binder.Model);
        foreach (var before in declarations.OfType<BeforeRoomChangeDeclaration>().Take(1)) EmitBeforeRoomChange(sb, before, binder.Model);
        foreach (var after in declarations.OfType<AfterActionExecutedDeclaration>().Take(1)) EmitAfterActionExecuted(sb, after, binder.Model);
        foreach (var before in declarations.OfType<BeforeActionExecutedDeclaration>().Take(1)) EmitBeforeActionExecuted(sb, before, binder.Model);
        foreach (var start in declarations.OfType<StartGameDeclaration>().Take(1)) EmitStartGame(sb, start, binder.Model);
        foreach (var start in declarations.OfType<StartStateDeclaration>().Take(1)) EmitStartState(sb, start, binder.Model);
        foreach (var invariant in declarations.OfType<InvariantConditionsDeclaration>().Take(1)) EmitInvariantConditions(sb, invariant, binder.Model);
        EmitRoomPreparation(sb, declarations, binder.Model);
        EmitRoomValue(sb, declarations, binder.Model, "dynamicRoomName", "string", r => r.DynamicName);
        EmitRoomValue(sb, declarations, binder.Model, "getRoomCycle", "Cycle", r => r.RoomCycle);
        EmitObjectNames(sb, declarations, binder.Model);
        EmitExplanationVisibility(sb, declarations, binder.Model);
        EmitExplanationLinks(sb, declarations, binder.Model);
        sb.AppendLine("#line hidden\n protected override void configureGeneratedActionHandlers()\n {");
        foreach (var handler in declarations.OfType<HandlerDeclaration>()) EmitHandler(sb, handler, sp, binder.Model);
        foreach (var element in declarations.OfType<CycleElementDeclaration>()) EmitCycleElement(sb, element, sp, "  ", binder.Model);
        foreach (var next in declarations.OfType<NextCycleDeclaration>()) { EmitLine(sb, next.Span); sb.Append("  execNextInCycle(").Append(Emit(next.Cycle, binder.Model)).AppendLine(");"); EmitDefaultLine(sb); }
        sb.AppendLine(" #line hidden\n }\n}\n#line default");
        sp.AddSource("Segusum.Generated." + SanitizeHint(worldId) + ".g.cs", sb.ToString());
    }
    private static Location ToLocation(SourceSpan span) => Location.Create(span.Path, new Microsoft.CodeAnalysis.Text.TextSpan(span.Start, span.Length), new Microsoft.CodeAnalysis.Text.LinePositionSpan(new(span.Line - 1, span.Column - 1), new(span.Line - 1, span.Column - 1 + Math.Max(1, span.Length))));
    private static IEnumerable<INamedTypeSymbol> NamespaceTypes(INamespaceSymbol ns) { foreach (var t in ns.GetTypeMembers()) yield return t; foreach (var n in ns.GetNamespaceMembers()) foreach (var t in NamespaceTypes(n)) yield return t; }
    private static bool DerivesWorldBase(INamedTypeSymbol type) { for (var b = type.BaseType; b != null; b = b.BaseType) if (b.ToDisplayString() == "Seg.WorldBase") return true; return false; }
    private static bool IsPartial(INamedTypeSymbol type) => type.DeclaringSyntaxReferences.Any(x => x.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax declaration && declaration.Modifiers.Any(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PartialKeyword));
    private static string SanitizeHint(string value) => new(value.Select(x => char.IsLetterOrDigit(x) ? x : '_').ToArray());
    private static void EmitFunction(StringBuilder sb, FunctionDeclaration function, BoundModel model)
    {
        EmitLine(sb, function.Span);
        sb.Append(" private ").Append(Type(function.ReturnType ?? "void")).Append(' ').Append(Name(function.Name)).Append('(').Append(string.Join(",", function.Parameters.Select(x => Type(x.Type) + " " + Name(x.Name)))).AppendLine(")\n {");
        EmitDefaultLine(sb);
        foreach (var statement in function.Body) EmitStatement(sb, statement, "  ", null, model, function.ReturnType);
        sb.AppendLine(" #line hidden\n }");
        EmitDefaultLine(sb);
    }
    private static void EmitBeforeRoomChange(StringBuilder sb, BeforeRoomChangeDeclaration declaration, BoundModel model)
    {
        EmitLine(sb, declaration.Span);
        sb.AppendLine(" protected override bool hasGeneratedBeforeRoomChange => true;");
        sb.AppendLine(" protected override void beforeRoomChangeGenerated(Room from, Room to, WalkPath fromToSegment, WalkPath fullPath, BeforeRoomChangeInput e)");
        sb.AppendLine(" {"); EmitDefaultLine(sb);
        foreach (var statement in declaration.Body) EmitStatement(sb, statement, "  ", "e", model);
        sb.AppendLine(" #line hidden\n }"); EmitDefaultLine(sb);
    }
    private static void EmitAfterActionExecuted(StringBuilder sb, AfterActionExecutedDeclaration declaration, BoundModel model)
    {
        EmitLine(sb, declaration.Span);
        sb.AppendLine(" public override void after_action_executed(CutScene cs, ActionContext actionContext)");
        sb.AppendLine(" {"); EmitDefaultLine(sb);
        foreach (var statement in declaration.Body) EmitStatement(sb, statement, "  ", null, model);
        sb.AppendLine(" #line hidden\n }"); EmitDefaultLine(sb);
    }
    private static void EmitBeforeActionExecuted(StringBuilder sb, BeforeActionExecutedDeclaration declaration, BoundModel model)
    {
        EmitLine(sb, declaration.Span);
        sb.AppendLine(" public override void beforeActionExecuted(LogicObj lo, Objective obj, Room ro, out bool cancel)");
        sb.AppendLine(" {"); EmitDefaultLine(sb);
        sb.AppendLine("  cancel = false;");
        foreach (var statement in declaration.Body) EmitStatement(sb, statement, "  ", null, model);
        sb.AppendLine(" #line hidden\n }"); EmitDefaultLine(sb);
    }
    private static void EmitStartGame(StringBuilder sb, StartGameDeclaration declaration, BoundModel model)
    {
        EmitLine(sb, declaration.Span);
        sb.AppendLine(" public override void startGameCutScene()");
        sb.AppendLine(" {"); EmitDefaultLine(sb);
        foreach (var statement in declaration.Body) EmitStatement(sb, statement, "  ", null, model);
        sb.AppendLine(" #line hidden\n }"); EmitDefaultLine(sb);
    }
    private static void EmitStartState(StringBuilder sb, StartStateDeclaration declaration, BoundModel model)
    {
        EmitLine(sb, declaration.Span);
        sb.AppendLine(" public override void setStartState()");
        sb.AppendLine(" {"); EmitDefaultLine(sb);
        foreach (var statement in declaration.Body) EmitStatement(sb, statement, "  ", null, model);
        sb.AppendLine(" #line hidden\n }"); EmitDefaultLine(sb);
    }
    private static void EmitInvariantConditions(StringBuilder sb, InvariantConditionsDeclaration declaration, BoundModel model)
    {
        EmitLine(sb, declaration.Span);
        sb.AppendLine(" public override void invariantConditions()");
        sb.AppendLine(" {"); EmitDefaultLine(sb);
        foreach (var statement in declaration.Body) EmitStatement(sb, statement, "  ", null, model);
        sb.AppendLine(" #line hidden\n }"); EmitDefaultLine(sb);
    }
    private static void EmitRoomPreparation(StringBuilder sb, IReadOnlyList<DslDeclaration> declarations, BoundModel model)
    {
        var rooms = declarations.OfType<RoomDeclaration>().Where(r => r.Preparation != null).ToArray();
        var fallback = declarations.OfType<DefaultPrepareRoomDeclaration>().FirstOrDefault();
        var dialog = declarations.OfType<PrepareDialogDeclaration>().FirstOrDefault();
        if (rooms.Length != 0 || fallback != null)
        {
            EmitLine(sb, rooms.FirstOrDefault()?.Preparation?.Span ?? fallback!.Span);
            sb.AppendLine(" public override void prepareRoom(Room __segRoomTarget)");
            sb.AppendLine(" {"); EmitDefaultLine(sb);
            // Room declarations create distinct instances. Test the identity
            // before evaluating any optional guard. A false guard falls through.
            for (var index = 0; index < rooms.Length; index++)
            {
                var location = rooms[index]; var aspects = location.Preparation!;
                EmitLine(sb, aspects.Span);
                sb.Append(index == 0 ? "  if (" : "  else if (").Append("__segRoomTarget == this.").Append(Name(location.Name));
                if (aspects.Condition != null) sb.Append(" && (").Append(Emit(aspects.Condition, model)).Append(')');
                sb.AppendLine(")\n  {"); EmitDefaultLine(sb);
                foreach (var statement in aspects.Body) EmitStatement(sb, statement, "   ", null, model);
                sb.AppendLine("  }"); EmitDefaultLine(sb);
            }
            if (fallback != null)
            {
                EmitLine(sb, fallback.Span);
                if (rooms.Length != 0) sb.AppendLine("  else");
                sb.AppendLine("  {"); EmitDefaultLine(sb);
                foreach (var statement in fallback.Body) EmitStatement(sb, statement, "   ", null, model);
                sb.AppendLine("  }");
            }
            sb.AppendLine(" #line hidden\n }"); EmitDefaultLine(sb);
        }
        if (dialog != null)
        {
            EmitLine(sb, dialog.Span);
            sb.AppendLine(" public override void prepareDialog()");
            sb.AppendLine(" {"); EmitDefaultLine(sb);
            foreach (var statement in dialog.Body) EmitStatement(sb, statement, "  ", null, model);
            sb.AppendLine(" #line hidden\n }"); EmitDefaultLine(sb);
        }
    }

    private static void EmitRoomValue(StringBuilder sb, IReadOnlyList<DslDeclaration> declarations, BoundModel model,
        string method, string returnType, Func<RoomDeclaration, RoomValueBlock?> select)
    {
        var rooms = declarations.OfType<RoomDeclaration>().Where(r => select(r) != null).ToArray();
        if (rooms.Length == 0) return;
        EmitLine(sb, select(rooms[0])!.Span);
        sb.Append(" public override ").Append(returnType).Append(' ').Append(method).AppendLine("(Room __segRoomTarget)");
        sb.AppendLine(" {"); EmitDefaultLine(sb);
        foreach (var location in rooms)
        {
            var block = select(location)!;
            EmitLine(sb, block.Span);
            sb.Append("  if (__segRoomTarget == this.").Append(Name(location.Name)).AppendLine(")\n  {");
            EmitDefaultLine(sb);
            foreach (var statement in block.Body) EmitStatement(sb, statement, "   ", null, model, returnType);
            sb.AppendLine("  }"); EmitDefaultLine(sb);
        }
        sb.AppendLine("  return null;\n }"); EmitDefaultLine(sb);
    }

    private static void EmitObjectNames(StringBuilder sb, IReadOnlyList<DslDeclaration> declarations, BoundModel model)
    {
        var objects = declarations.OfType<ObjectDeclaration>().Where(x => x.DynamicName != null)
            .OrderBy(x => x.Span.Path, StringComparer.Ordinal).ThenBy(x => x.Span.Start).ToArray();
        if (objects.Length == 0) return;
        EmitLine(sb, objects[0].DynamicName!.Span);
        sb.AppendLine(" public override string dynamicObjectName(LogicObj lo, bool withArticle, bool isForDialog)");
        sb.AppendLine(" {"); EmitDefaultLine(sb);
        foreach (var entity in objects)
        {
            var block = entity.DynamicName!;
            EmitLine(sb, block.Span);
            sb.Append("  if (object.ReferenceEquals(lo, this.").Append(Name(entity.Name)).AppendLine("))\n  {");
            EmitDefaultLine(sb);
            foreach (var statement in block.Body) EmitStatement(sb, statement, "   ", null, model, "string", translateNameReturn: true);
            sb.AppendLine("  }"); EmitDefaultLine(sb);
        }
        sb.AppendLine("  return null;\n }"); EmitDefaultLine(sb);
    }

    private static string EmitNameReturn(DslExpression expression, BoundModel model) => expression switch
    {
        LiteralExpression literal when DslLiteralSemantics.IsStringLiteral(literal) => Emit(literal, model) + ".translatable()",
        ParenthesizedExpression grouped => "(" + EmitNameReturn(grouped.Expression, model) + ")",
        ConditionalExpression conditional => "(" + Emit(conditional.Condition, model) + " ? " +
            EmitNameReturn(conditional.WhenTrue, model) + " : " + EmitNameReturn(conditional.WhenFalse, model) + ")",
        _ => Emit(expression, model, "string")
    };

    private static void EmitExplanationVisibility(StringBuilder sb, IReadOnlyList<DslDeclaration> declarations, BoundModel model)
    {
        var entities = declarations.OfType<TextEntityDeclaration>()
            .OrderBy(x => x.Span.Path, StringComparer.Ordinal).ThenBy(x => x.Span.Start).ToArray();
        var visible = entities.Where(e => e.VisibleWhen != null).ToArray();
        if (visible.Length != 0)
        {
            EmitLine(sb, visible[0].Span);
            sb.AppendLine(" public override bool explanationIsVisible(Explanation ex)\n {");
            EmitDefaultLine(sb);
            foreach (var entity in visible)
            {
                EmitLine(sb, entity.VisibleWhen!.Span);
                sb.Append("  if (object.ReferenceEquals(ex, this.").Append(Name(entity.Name)).Append(")) return ")
                    .Append(Emit(entity.VisibleWhen, model)).AppendLine(";");
                EmitDefaultLine(sb);
            }
            sb.AppendLine("  return true;\n }"); EmitDefaultLine(sb);
        }
        var filtered = entities.Where(e => e.ExcludedExplanations.Count != 0).ToArray();
        if (filtered.Length != 0)
        {
            EmitLine(sb, filtered[0].Span);
            sb.AppendLine(" public override bool explanationIsVisibleForTextInput(TextInput ti, Explanation e)\n {");
            EmitDefaultLine(sb);
            foreach (var entity in filtered)
            {
                EmitLine(sb, entity.Span);
                sb.Append("  if (object.ReferenceEquals(ti, this.").Append(Name(entity.Name)).AppendLine("))");
                sb.Append("   return ").Append(string.Join(" && ", entity.ExcludedExplanations.Select(x =>
                    "!object.ReferenceEquals(e, this." + Emit(x, model) + ")"))).AppendLine(";");
                EmitDefaultLine(sb);
            }
            sb.AppendLine("  return true;\n }"); EmitDefaultLine(sb);
        }
    }

    private static void EmitExplanationLinks(StringBuilder sb, IReadOnlyList<DslDeclaration> declarations, BoundModel model)
    {
        var links = declarations.Where(DslExplanationLinkSemantics.HasLinks)
            .OrderBy(x => x.Span.Path, StringComparer.Ordinal).ThenBy(x => x.Span.Start).ToArray();
        if (links.Length == 0) return;
        string Ref(IdentifierExpression reference) => "this." + Emit(reference, model);
        string ArrayOf(string type, IEnumerable<IdentifierExpression> members) =>
            "new " + type + "[] { " + string.Join(", ", members.Select(Ref)) + " }";
        string Intro(DslExpression? value) => value == null ? "null" : Emit(value, model) + ".translatable()";
        var groups = links.OfType<ExpGroupDeclaration>().ToArray();
        var families = links.OfType<ExpFamilyDeclaration>().ToArray();
        foreach (var group in groups)
        {
            EmitLine(sb, group.Span);
            sb.Append(" private Explanation[] ").Append(Name(group.Name)).AppendLine(" = null;");
            EmitDefaultLine(sb);
        }
        foreach (var family in families)
        {
            EmitLine(sb, family.Span);
            sb.Append(" private LogicObj[] ").Append(Name(family.Name)).AppendLine(" = null;");
            EmitDefaultLine(sb);
        }
        var global = groups.SingleOrDefault(g => g.Global);
        if (global != null)
        {
            EmitLine(sb, global.Span);
            // Preserve a fresh array on every call, even before configuration.
            sb.Append(" public override Explanation[] getGlobalExplanations() => ").Append(ArrayOf("Explanation", global.Members)).AppendLine(";");
            EmitDefaultLine(sb);
        }
        EmitLine(sb, links[0].Span);
        sb.AppendLine(" protected override void configureObjectLinks()\n {");
        EmitDefaultLine(sb);
        foreach (var group in groups)
        {
            EmitLine(sb, group.Span);
            sb.Append("  this.").Append(Name(group.Name)).Append(" = ")
                .Append(group.Global ? "getGlobalExplanations()" : ArrayOf("Explanation", group.Members)).AppendLine(";");
            if (group.Intro != null)
                sb.Append("  registerExplanationGroup(this.").Append(Name(group.Name)).Append(", ").Append(Intro(group.Intro)).AppendLine(");");
            EmitDefaultLine(sb);
        }
        foreach (var family in families)
        {
            EmitLine(sb, family.Span);
            sb.Append("  this.").Append(Name(family.Name)).Append(" = ").Append(ArrayOf("LogicObj", family.Members)).AppendLine(";");
            sb.Append("  registerUseWithExplanationFamily(this.").Append(Name(family.Name)).AppendLine(");");
            EmitDefaultLine(sb);
        }
        foreach (var entity in links.OfType<ObjectDeclaration>())
            foreach (var context in entity.ExplanationContexts)
            {
                EmitLine(sb, context.Span);
                sb.Append("  registerUseWithExplanationContext(this.").Append(Name(entity.Name)).Append(", () => ")
                    .Append(Emit(context.Condition!, model)).Append(", ").Append(Ref(context.Group!)).Append(", ")
                    .Append(Intro(context.Intro)).Append(", ").Append(Ref(context.Family)).AppendLine(");");
                EmitDefaultLine(sb);
            }
        void Exclude(string name, IReadOnlyList<IdentifierExpression> exclusions, bool objective, SourceSpan span)
        {
            if (exclusions.Count == 0) return;
            EmitLine(sb, span);
            sb.Append(objective ? "  explanationsToExcludeOfObjective.Add(this." : "  explanationsToExcludeOfLo.Add(this.")
                .Append(Name(name)).Append(objective ? ".serId, new System.Collections.Generic.List<string> { " : ".loId, new System.Collections.Generic.List<string> { ")
                .Append(string.Join(", ", exclusions.Select(x => Ref(x) + ".expId"))).AppendLine(" });");
            EmitDefaultLine(sb);
        }
        foreach (var entity in links.OfType<ObjectDeclaration>())
            Exclude(entity.Name, entity.ExcludedExplanations, false, entity.Span);
        foreach (var goal in links.OfType<ObjectiveDeclaration>())
            Exclude(goal.Name, goal.ExcludedExplanations, true, goal.Span);
        foreach (var rule in links.OfType<ExpObjectiveExclusionDeclaration>())
        {
            EmitLine(sb, rule.Span);
            sb.AppendLine("  foreach (var __segObjective in getAllObjectives())\n  {");
            if (rule.Exceptions.Count != 0)
                sb.Append("   if (").Append(string.Join(" || ", rule.Exceptions.Select(x => "object.ReferenceEquals(__segObjective, " + Ref(x) + ")"))).AppendLine(") continue;");
            sb.AppendLine("   if (explanationsToExcludeOfObjective.ContainsKey(__segObjective.serId))");
            sb.Append("    explanationsToExcludeOfObjective[__segObjective.serId].Add(").Append(Ref(rule.Explanation)).AppendLine(".expId);");
            sb.AppendLine("   else");
            sb.Append("    explanationsToExcludeOfObjective.Add(__segObjective.serId, new System.Collections.Generic.List<string> { ").Append(Ref(rule.Explanation)).AppendLine(".expId });");
            sb.AppendLine("  }"); EmitDefaultLine(sb);
        }
        void Custom(string name, IdentifierExpression? group, IEnumerable<(string Name, DslExpression Value, SourceSpan Span)> properties)
        {
            if (group == null) return;
            EmitLine(sb, group.Span);
            sb.Append("  this.").Append(Name(name)).Append(".CustomExplanations = ").Append(Ref(group)).AppendLine(";");
            EmitDefaultLine(sb);
            foreach (var property in properties.Where(x => DslExplanationLinkSemantics.IsDeferredText(x.Name)))
            {
                EmitLine(sb, property.Span);
                sb.Append("  this.").Append(Name(name)).Append('.').Append(property.Name).Append(" = ").Append(Intro(property.Value)).AppendLine(";");
                EmitDefaultLine(sb);
            }
        }
        foreach (var entity in links.OfType<ObjectDeclaration>())
            Custom(entity.Name, entity.CustomExplanations, entity.Properties.Select(p => (p.Name, p.Value, p.Span)));
        foreach (var goal in links.OfType<ObjectiveDeclaration>())
            Custom(goal.Name, goal.CustomExplanations, goal.Properties.Select(p => (p.Name, p.Value, p.Span)));
        foreach (var entity in links.OfType<TextEntityDeclaration>())
        {
            EmitLine(sb, entity.Span);
            if (entity.Continuations != null)
                sb.Append("  this.").Append(Name(entity.Name)).Append(".Continuations = ").Append(Ref(entity.Continuations)).AppendLine(";");
            if (entity.CorrectExplanation != null)
                sb.Append("  this.").Append(Name(entity.Name)).Append(".tiCorrectExplanation = ").Append(Ref(entity.CorrectExplanation)).AppendLine(";");
            EmitDefaultLine(sb);
        }
        foreach (var rule in links.OfType<DefaultTextInputExpGroupDeclaration>())
        {
            EmitLine(sb, rule.Span);
            sb.AppendLine("  foreach (var __segTextInput in getAllTextInputs())");
            sb.AppendLine("   if (__segTextInput.tiCorrectExplanation != null)");
            sb.Append("    __segTextInput.tiVisibleExplanations = ").Append(Ref(rule.Group)).AppendLine(";");
            EmitDefaultLine(sb);
        }
        sb.AppendLine(" }"); EmitDefaultLine(sb);
    }

    private static void EmitHandler(StringBuilder sb, HandlerDeclaration handler, SourceProductionContext sp, BoundModel model)
    {
        EmitLine(sb, handler.Span);
        if (handler.Kind == "combine") sb.Append("  addHandlerCombine(").Append(EmitIdentifier(handler.First, model)).Append(',').Append(EmitIdentifier(handler.Second!, model)).Append(',').Append(Emit(handler.Phrase ?? new LiteralExpression("\"\"", "string", handler.Span), model));
        else if (handler.Kind == "use-for") sb.Append("  addHandlerUseFor(").Append(EmitIdentifier(handler.First, model)).Append(',').Append(EmitIdentifier(handler.Target!, model));
        else if (handler.Kind == "room-changed") sb.Append("  addRoomChangedHandler(").Append(handler.IsRoomMember ? "this." + Name(handler.First) : EmitIdentifier(handler.First, model));
        else if (handler.Kind == "pickup") sb.Append("  addHandlerPickUp(").Append(EmitIdentifier(handler.First, model));
        else if (handler.Kind == "talk-here") sb.Append("  addHandlerTalkHere(").Append(EmitIdentifier(handler.First, model));
        else if (handler.Kind == "cancel-text-input") sb.Append("  addHandlerCancelTextInput(").Append(EmitIdentifier(handler.First, model));
        else if (handler.Kind == "submit-text-input") sb.Append("  addHandlerSubmitTextInput(").Append(EmitIdentifier(handler.First, model));
        else sb.Append("  addHandlerUseHere(").Append(EmitIdentifier(handler.First, model));
        if (handler.Explanation != null && handler.Kind == "use-for") sb.Append(", ").Append(Emit(handler.Explanation, model));
        else if (handler.Explanation != null && handler.Kind == "combine") sb.Append(", explanation: ").Append(Emit(handler.Explanation, model));
        else if (handler.Explanation != null) sp.ReportDiagnostic(Diagnostic.Create(Error, ToLocation(handler.Explanation.Span), "Explanation is not supported by the use-here runtime API."));
        if (handler.Kind == "use-here" && handler.Phrase != null) sb.Append(", ").Append(Emit(handler.Phrase, model));
        var handlerInputName = handler.Kind == "room-changed" ? "i" : "e";
        sb.Append(", handler: ").Append(handlerInputName).Append(" => {\n"); EmitDefaultLine(sb); foreach (var statement in handler.Body) EmitStatement(sb, statement, "   ", handlerInputName, model); sb.Append("#line hidden\n  }");
        if (handler.Condition != null) { sb.Append(", isPossibleNow: () =>\n"); EmitLine(sb, handler.Condition.Span); sb.Append(Emit(handler.Condition, model)).AppendLine(); EmitDefaultLine(sb); }
        sb.AppendLine(");"); EmitDefaultLine(sb);
    }
    private static void EmitCycleElement(StringBuilder sb, CycleElementDeclaration element, SourceProductionContext sp, string indent, BoundModel model)
    { EmitAdd(sb, element.Cycle, element.Id, element.Important, element.Repeat, element.Condition, element.Body, element.Span, sp, indent, model); }
    private static void EmitAdd(StringBuilder sb, string cycle, string id, bool important, string? repeat, DslExpression? condition, IReadOnlyList<DslStatement> body, SourceSpan span, SourceProductionContext sp, string indent, BoundModel model)
    {
        EmitLine(sb, span);
        sb.Append(indent).Append(EmitIdentifier(cycle, model)).Append(".addToCycle(").Append(EmitIdentifier(id, model));
        if (important) sb.Append(", Importance.Important");
        if (repeat is "once" or "forever") sb.Append(", Repeat.").Append(repeat == "once" ? "OnlyOnce" : "Forever");
        if (condition != null) { sb.Append(", x =>\n"); EmitLine(sb, condition.Span); sb.AppendLine("("); sb.Append(Emit(condition, model)).AppendLine(")"); EmitDefaultLine(sb); }
        sb.Append(", x => {\n"); EmitDefaultLine(sb); foreach (var statement in body) EmitStatement(sb, statement, indent + "  ", null, model); sb.Append("#line hidden\n").Append(indent).AppendLine("});"); EmitDefaultLine(sb);
    }
    private static void EmitStatement(StringBuilder sb, DslStatement statement, string indent, string? input, BoundModel model, string? expectedReturnType = null, bool translateNameReturn = false)
    {
        EmitLine(sb, statement.Span);
        switch (statement)
        {
            case VariableDeclaration v:
                sb.Append(indent);
                if (v.Type != null) sb.Append(v.Type).Append(' ');
                else sb.Append("var ");
                sb.Append(Name(v.Name)).Append(" = ").Append(Emit(v.Initializer, model)).AppendLine(";");
                break;
            case AssignmentStatement a: sb.Append(indent).Append(a.Receiver == null ? Name(a.Name) : Emit(a.Receiver, model) + "." + Name(a.MemberName ?? a.Name)).Append(a.Operator).Append(Emit(a.Value, model)).AppendLine(";"); break;
            case IncrementStatement i: sb.Append(indent).Append(Name(i.Name)).AppendLine("++;"); break;
            case ForStatement f:
                sb.Append(indent).Append("foreach (var ").Append(Name(f.ItemName)).Append(" in ").Append(Emit(f.Collection, model)).AppendLine(")");
                sb.Append(indent).AppendLine("{");
                foreach (var child in f.Body) EmitStatement(sb, child, indent + "  ", input, model, expectedReturnType, translateNameReturn);
                sb.Append(indent).AppendLine("}");
                break;
            case ReturnStatement r:
                sb.Append(indent).Append("return");
                if (r.Expression != null) sb.Append(' ').Append(translateNameReturn ? EmitNameReturn(r.Expression, model) : Emit(r.Expression, model, expectedReturnType));
                sb.AppendLine(";");
                break;
            case CallStatement c: sb.Append(indent).Append(Emit(c.Expression, model)).AppendLine(";"); break;
            case NarStatement n: sb.Append(indent).Append("narText(").Append(Emit(n.Text, model)).AppendLine(");"); break;
            case NarRoomStatement n: sb.Append(indent).Append("narRoom(").Append(Emit(n.Text, model)).Append(", curRoom, false, false);").AppendLine(); break;
            case NarImgStatement n:
                sb.Append(indent).Append("narImg(").Append(Emit(n.Text, model)).Append(", ").Append(Emit(n.ImagePath, model));
                if (n.Size == "medium") sb.Append(", NarSize.Medium"); else if (n.Size == "fullscreen") sb.Append(", NarSize.FullScreen");
                if (n.ShowInText) sb.Append(", alsoShowGraphicsInTextMode: true");
                sb.AppendLine(");"); break;
            case DialogueStatement d:
                sb.Append(indent).Append("dial(").Append(EmitIdentifier(d.Character, model)).Append(',').Append(Emit(d.Text, model));
                if (d.Insta != null) sb.Append(", insta: ").Append(Emit(d.Insta, model));
                sb.AppendLine(");"); break;
            case TextInputStatement t: sb.Append(indent).Append(input ?? "e").Append(".textInputToShow = ").Append(Emit(t.TextInput, model)).AppendLine(";"); break;
            case MarkHappenedOnceStatement mark: sb.Append(indent).Append("setIfNeverHappened(ref ").Append(Emit(mark.Target, model)).AppendLine(");"); break;
            case MarkHappenedStatement mark: sb.Append(indent).Append(Emit(mark.Target, model)).AppendLine(" = System.DateTime.Now;"); break;
            case NamedCutsceneStatement n:
                sb.Append(indent).Append("using (namedCutScene(").Append(EmitIdentifier(n.Id, model));
                if (n.Arguments.Count != 0) sb.Append(", ").Append(string.Join(", ", n.Arguments.Select(x => Emit(x, model))));
                sb.AppendLine("))"); sb.Append(indent).AppendLine("{");
                foreach (var child in n.Body) EmitStatement(sb, child, indent + "  ", input, model, expectedReturnType, translateNameReturn);
                sb.Append(indent).AppendLine("}"); break;
            case NextCycleStatement n: sb.Append(indent).Append("execNextInCycle(").Append(Emit(n.Cycle, model)).AppendLine(");"); break;
            case AddCycleElementStatement a: EmitAdd(sb, a.Cycle, a.Id, a.Important, a.Repeat, a.Condition, a.Body, a.Span, default, indent, model); break;
            case IfStatement i:
                for (var index = 0; index < i.Branches.Count; index++) { sb.Append(indent).Append(index == 0 ? "if (" : "else if (").Append(Emit(i.Branches[index].Condition, model)).AppendLine(")\n" + indent + "{"); foreach (var child in i.Branches[index].Body) EmitStatement(sb, child, indent + "  ", input, model, expectedReturnType, translateNameReturn); sb.Append(indent).AppendLine("}"); }
                if (i.ElseBody != null) { sb.Append(indent).AppendLine("else\n" + indent + "{"); foreach (var child in i.ElseBody) EmitStatement(sb, child, indent + "  ", input, model, expectedReturnType, translateNameReturn); sb.Append(indent).AppendLine("}"); } break;
            case MakesNoSenseStatement when input != null: sb.Append(indent).Append(input).AppendLine(".makesNoSenseAtThisTime = true;"); break;
            case FinishGameStatement when input != null: sb.Append(indent).Append(input).AppendLine(".gameFinished = true;"); break;
            case DoNotAdvanceTimeStatement when input != null: sb.Append(indent).Append(input).AppendLine(".timeMustAdvance = false;"); break;
            case PreventRoomChangeStatement when input != null: sb.Append(indent).Append(input).AppendLine(".canChangeRoom = false;"); break;
            default: sb.Append(indent).AppendLine("/* SEGDSL: unsupported statement */"); break;
        }
        EmitDefaultLine(sb);
    }
    private static void EmitLine(StringBuilder sb, SourceSpan span) => sb.Append("#line ").Append(Math.Max(1, span.Line)).Append(" \"").Append(EscapeLinePath(span.Path)).AppendLine("\"");
    private static void EmitDefaultLine(StringBuilder sb) => sb.AppendLine("#line default");
    private static string EscapeLinePath(string path) => path.Replace("\\", "\\\\").Replace("\"", "\\\"");
    private static string EmitIdentifier(string name, BoundModel model) => model.References.TryGetValue(name, out var resolved) ? resolved : Name(name);
    private static string Emit(DslExpression expression, BoundModel model, string? expectedType = null) => expression switch
    {
        IdentifierExpression i => model.Values.TryGetValue(i, out var value) ? (value.Kind is BoundSymbolKind.CSharpMethod or BoundSymbolKind.Function ? value.CSharpName + "()" : value.CSharpName) : Name(i.Name),
        ThisExpression => "this",
        LiteralExpression l => l.Kind == "cycle" ? "new Cycle()" : l.Kind == "raw-string" ? "\"" + EscapeString(l.Value) + "\"" : l.Value,
        ListExpression l => EmitList(l, model),
        ParenthesizedExpression p => "(" + Emit(p.Expression, model) + ")", UnaryExpression u => EmitUnary(u, model),
        ConditionalExpression c => "(" + Emit(c.Condition, model) + " ? " + Emit(c.WhenTrue, model) + " : " + Emit(c.WhenFalse, model) + ")",
        BinaryExpression b => Emit(b.Left, model) + " " + (b.Operator == "and" ? "&&" : b.Operator == "or" ? "||" : b.Operator) + " " + Emit(b.Right, model),
        CallExpression c when model.DomainOperations.TryGetValue(c, out var domain) && domain.Kind == BoundDomainOperationKind.NotSeenRecently => Emit(domain.Receiver, model) + ".notSeenRecently(" + Emit(domain.Argument!, model) + ")",
        CallExpression c when model.DomainOperations.TryGetValue(c, out var seen) && seen.Kind == BoundDomainOperationKind.WasSeenAtLeastOnce => "wasSeenAtLeastOnce(" + Emit(seen.Receiver, model) + ")",
        ExistsExpression e => "System.Linq.Enumerable.Any(" + Emit(e.Collection, model) + ", " + Name(e.ItemName) + " => " + Emit(e.Predicate, model) + ")",
        ListComprehensionExpression q => "System.Linq.Enumerable.Select(System.Linq.Enumerable.Where(" + Emit(q.Collection, model) + ", " + Name(q.ItemName) + " => " + Emit(q.Predicate, model) + "), " + Name(q.ItemName) + " => " + Emit(q.Selector, model) + ").ToArray()",
        MemberAccessExpression m when model.Values.TryGetValue(m, out var words) && words.CSharpName == "splittaInputEFaiLower(e)" => words.CSharpName,
        MemberAccessExpression m when model.Values.TryGetValue(m, out var staticField) && staticField.Symbol is IFieldSymbol { IsStatic: true } => staticField.CSharpName,
        MemberAccessExpression m when model.Values.TryGetValue(m, out var staticProperty) && staticProperty.Symbol is IPropertySymbol { IsStatic: true } => staticProperty.CSharpName,
        MemberAccessExpression m when model.Values.TryGetValue(m, out var member) && member.Kind == BoundSymbolKind.CSharpMethod
            => MaterializeArrayIfRequired(Emit(m.Receiver, model) + "." + member.CSharpName + "()", expectedType, (member.Symbol as IMethodSymbol)?.ReturnType),
        MemberAccessExpression m when model.Values.TryGetValue(m, out var property) => Emit(m.Receiver, model) + "." + property.CSharpName,
        CallExpression c when model.Calls.TryGetValue(c, out var bound) => EmitBoundCall(bound, model, expectedType),
        _ => "default"
    };
    private static string EmitBoundCall(BoundCall bound, BoundModel model, string? expectedType)
    {
        var call = (bound.Receiver == null ? bound.TargetName : bound.Method?.IsStatic == true ? bound.Method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + "." + bound.TargetName : Emit(bound.Receiver, model) + "." + bound.TargetName)
            + "(" + string.Join(", ", bound.Arguments.Select(a => (a.Source.Name == null ? "" : Name(a.ParameterName) + ": ") + Emit(a.Source.Expression, model))) + ")";
        // SEG deliberately treats array/list materialization as one collection
        // abstraction.  When a collection expression is returned through an
        // explicitly array-typed C# signature, materialize the enumerable at
        // this boundary instead of losing the source type information.
        return MaterializeArrayIfRequired(call, expectedType, bound.ReturnType);
    }
    private static string MaterializeArrayIfRequired(string expression, string? expectedType, ITypeSymbol? actualType)
        => expectedType?.EndsWith("[]", StringComparison.Ordinal) == true
            && actualType is not IArrayTypeSymbol
            && IsEnumerable(actualType)
            ? expression + ".ToArray()"
            : expression;
    private static bool IsEnumerable(ITypeSymbol? type)
        => type is IArrayTypeSymbol || type is INamedTypeSymbol named && (named.Name == "IEnumerable" || named.AllInterfaces.Any(x => x.Name == "IEnumerable"));
    private static string EmitList(ListExpression list, BoundModel model)
    {
        var type = model.ContextualTypes.TryGetValue(list, out var contextual) && contextual != null
            ? contextual
            : model.ExpressionTypes.TryGetValue(list, out var actual) ? actual : null;
        var array = type as IArrayTypeSymbol;
        var named = type as INamedTypeSymbol;
        var elementType = array?.ElementType ?? (named is { IsGenericType: true, TypeArguments.Length: 1 } ? named.TypeArguments[0] : null);
        var elements = string.Join(", ", list.Elements.Select(x => Emit(x, model)));
        if (elementType == null) return "new[] { " + elements + " }";
        var rendered = elementType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        return array != null
            ? "new " + rendered + "[] { " + elements + " }"
            : "new System.Collections.Generic.List<" + rendered + ">() { " + elements + " }";
    }
    private static string EmitUnary(UnaryExpression expression, BoundModel model)
    {
        var operand = Emit(expression.Operand, model);
        if (expression.Operator == "not" && expression.Operand is BinaryExpression)
            operand = "(" + operand + ")";
        return (expression.Operator == "not" ? "!" : expression.Operator) + operand;
    }
    private static string Name(string name) { var x = name.Contains('-') ? DslNames.Camel(name) : name; return x is "object" or "string" or "int" or "bool" ? "@" + x : x; }
    private static string EscapeString(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
    private static string Type(string type)
    {
        type = type.Trim();
        if (type.EndsWith("[]", StringComparison.Ordinal)) return Type(type.Substring(0, type.Length - 2)) + "[]";
        if (type.EndsWith("?", StringComparison.Ordinal)) return Type(type.Substring(0, type.Length - 1)) + "?";
        var open = type.IndexOf('<');
        if (open >= 0 && type.EndsWith(">", StringComparison.Ordinal))
        {
            var head = type.Substring(0, open).Trim();
            var args = SplitTypeArguments(type.Substring(open + 1, type.Length - open - 2)).Select(Type);
            var qualified = head switch
            {
                "List" => "System.Collections.Generic.List",
                "Dictionary" => "System.Collections.Generic.Dictionary",
                "IEnumerable" => "System.Collections.Generic.IEnumerable",
                _ => head
            };
            return qualified + "<" + string.Join(", ", args) + ">";
        }
        return type == "int" ? "int" : type == "bool" ? "bool" : type == "string" ? "string" : type == "DateTime" ? "System.DateTime" : type;
    }
    private static IEnumerable<string> SplitTypeArguments(string text)
    {
        var depth = 0; var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '<') depth++;
            else if (text[i] == '>') depth--;
            else if (text[i] == ',' && depth == 0) { yield return text.Substring(start, i - start).Trim(); start = i + 1; }
        }
        yield return text.Substring(start).Trim();
    }
    private static IEnumerable<CycleElementDeclaration> AllCycleElements(DslDeclaration declaration) => declaration switch
    {
        CycleElementDeclaration e => new[] { e }.Concat(FindNested(e.Body)),
        HandlerDeclaration h => FindNested(h.Body),
        FunctionDeclaration f => FindNested(f.Body),
        BeforeRoomChangeDeclaration b => FindNested(b.Body),
        AfterActionExecutedDeclaration a => FindNested(a.Body),
        BeforeActionExecutedDeclaration b => FindNested(b.Body),
        StartGameDeclaration s => FindNested(s.Body),
        StartStateDeclaration s => FindNested(s.Body),
        InvariantConditionsDeclaration s => FindNested(s.Body),
        ObjectDeclaration { DynamicName: { } name } => FindNested(name.Body),
        RoomDeclaration r => FindNested(DslRoomSemantics.ValueAndPreparationStatements(r)),
        DefaultPrepareRoomDeclaration a => FindNested(a.Body),
        PrepareDialogDeclaration a => FindNested(a.Body),
        _ => Enumerable.Empty<CycleElementDeclaration>()
    };
    private static IEnumerable<CycleElementDeclaration> FindNested(IEnumerable<DslStatement> statements) => statements.SelectMany(s => s switch
    {
        AddCycleElementStatement a => new[] { new CycleElementDeclaration(a.Cycle, a.Id, a.Important, a.Repeat, a.Condition, a.Body, a.Span) }.Concat(FindNested(a.Body)),
        IfStatement i => i.Branches.SelectMany(x => FindNested(x.Body)).Concat(i.ElseBody == null ? Enumerable.Empty<CycleElementDeclaration>() : FindNested(i.ElseBody)),
        NamedCutsceneStatement n => FindNested(n.Body),
        _ => Enumerable.Empty<CycleElementDeclaration>()
    });
    private static IEnumerable<NamedCutsceneStatement> AllNamedCutscenes(DslDeclaration declaration) => declaration switch
    {
        HandlerDeclaration h => FindNamedCutscenes(h.Body),
        FunctionDeclaration f => FindNamedCutscenes(f.Body),
        CycleElementDeclaration c => FindNamedCutscenes(c.Body),
        BeforeRoomChangeDeclaration b => FindNamedCutscenes(b.Body),
        AfterActionExecutedDeclaration a => FindNamedCutscenes(a.Body),
        BeforeActionExecutedDeclaration b => FindNamedCutscenes(b.Body),
        StartGameDeclaration s => FindNamedCutscenes(s.Body),
        StartStateDeclaration s => FindNamedCutscenes(s.Body),
        InvariantConditionsDeclaration s => FindNamedCutscenes(s.Body),
        ObjectDeclaration { DynamicName: { } name } => FindNamedCutscenes(name.Body),
        RoomDeclaration r => FindNamedCutscenes(DslRoomSemantics.ValueAndPreparationStatements(r)),
        DefaultPrepareRoomDeclaration a => FindNamedCutscenes(a.Body),
        PrepareDialogDeclaration a => FindNamedCutscenes(a.Body),
        _ => Enumerable.Empty<NamedCutsceneStatement>()
    };
    private static IEnumerable<NamedCutsceneStatement> FindNamedCutscenes(IEnumerable<DslStatement> statements) => statements.SelectMany(s => s switch
    {
        NamedCutsceneStatement n => new[] { n }.Concat(FindNamedCutscenes(n.Body)), IfStatement i => i.Branches.SelectMany(x => FindNamedCutscenes(x.Body)).Concat(i.ElseBody == null ? Enumerable.Empty<NamedCutsceneStatement>() : FindNamedCutscenes(i.ElseBody)), AddCycleElementStatement a => FindNamedCutscenes(a.Body), _ => Enumerable.Empty<NamedCutsceneStatement>()
    });
}
