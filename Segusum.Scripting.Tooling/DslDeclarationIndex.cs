using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Segusum.Scripting.Core;
using Segusum.Scripting.Semantics;

namespace Segusum.Scripting.Tooling;

/// <summary>
/// Navigation-only index of explicit, unqualified DSL calls and function
/// declarations. It never binds arguments, validates the program or guesses
/// an overload. Other syntax is resolved by the full semantic workspace.
/// </summary>
public sealed class DslDeclarationIndex
{
    private readonly Dictionary<string, (DslSource Source, DslParseResult Parsed)> documents;
    private readonly Dictionary<string, FunctionDeclaration[]> functions;
    private readonly DslBinder candidateResolver;
    private readonly bool canUseIndex;
    private readonly Dictionary<string, (SourceText Text, CallExpression[] Calls)> callSites = new(StringComparer.OrdinalIgnoreCase);

    public DslDeclarationIndex(Compilation compilation, INamedTypeSymbol world,
        IEnumerable<(DslSource Source, DslParseResult Parsed)> sources,
        CSharpSemanticIndexCache? semanticIndexes = null)
    {
        documents = sources.ToDictionary(x => x.Source.Path, StringComparer.OrdinalIgnoreCase);
        var parsed = documents.Values.Select(x => x.Parsed).ToArray();
        // The current semantic host is not yet a multi-world document store.
        // Do not guess if supplied sources mix worlds or have syntax errors.
        canUseIndex = parsed.Length != 0 && parsed.All(x => x.Diagnostics.Count == 0 &&
            x.Document.WorldId != null && x.Document.WorldId == parsed[0].Document.WorldId);
        functions = parsed.SelectMany(x => x.Document.Declarations.OfType<FunctionDeclaration>())
            .GroupBy(x => Key(x.Name), StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.Ordinal);
        candidateResolver = new DslBinder(compilation, world, _ => { }, semanticIndexes);
    }

    private static string Key(string name) => DslNames.Camel(name).ToUpperInvariant();

    public SemanticDefinition? TryGetDefinition(string path, int line, int column, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!canUseIndex || !documents.TryGetValue(path, out var document)) return null;
        if (!callSites.TryGetValue(path, out var sites))
        {
            var calls = new List<CallExpression>();
            foreach (var rootDeclaration in document.Parsed.Document.Declarations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var node in Descendants(rootDeclaration, cancellationToken))
                    if (node is CallExpression { Receiver: null } call &&
                        call.Name is not ("not-seen-recently" or "was-seen-at-least-once"))
                        calls.Add(call);
            }
            sites = (SourceText.From(document.Source.Text), calls.ToArray());
            callSites[path] = sites;
        }
        if (line < 1 || line > sites.Text.Lines.Count || column < 1) return null;
        var textLine = sites.Text.Lines[line - 1];
        int offset = textLine.Start + column - 1;
        if (offset >= textLine.End) return null;
        bool At(SourceSpan span, string name) =>
            span.Start <= offset && offset < span.Start + span.Length &&
            span.Start >= 0 && span.Length == name.Length && span.Start + span.Length <= sites.Text.Length &&
            string.Equals(sites.Text.ToString(new TextSpan(span.Start, span.Length)), name, StringComparison.Ordinal);

        var declaration = document.Parsed.Document.Declarations.OfType<FunctionDeclaration>()
            .FirstOrDefault(f => At(f.NameSpan, f.Name));
        if (declaration != null)
            return UniqueFunction(declaration.Name);

        var matching = sites.Calls.Where(c => At(c.NameSpan, c.Name)).ToArray();
        if (matching.Length != 1) return null;
        var name = matching[0].Name;
        if (functions.ContainsKey(Key(name)))
            return UniqueFunction(name); // DSL function precedence, even if its call has bad arguments.

        var candidates = candidateResolver.GetUnqualifiedCallCandidates(name)
            .Distinct(SymbolEqualityComparer.Default).OfType<IMethodSymbol>().ToArray();
        if (candidates.Length != 1 || candidates[0].MethodKind != MethodKind.Ordinary) return null;
        var method = candidates[0];
        var location = method.Locations.FirstOrDefault(x => x.IsInSource);
        if (location?.SourceTree == null) return null;
        var start = location.GetLineSpan().StartLinePosition;
        var file = location.SourceTree.FilePath;
        if (string.IsNullOrEmpty(file)) return null;
        var span = new SourceSpan(file, location.SourceSpan.Start, location.SourceSpan.Length,
            start.Line + 1, start.Character + 1);
        return new SemanticDefinition(method.Name, new SemanticLocation(file, span, "csharp-definition"), method, null);
    }

    private SemanticDefinition? UniqueFunction(string name)
    {
        if (!functions.TryGetValue(Key(name), out var candidates) || candidates.Length != 1) return null;
        var function = candidates[0];
        var identity = new DslSymbolIdentity(function.Name, "function", function.NameSpan, default);
        return new SemanticDefinition(function.Name,
            new SemanticLocation(function.NameSpan.Path, function.NameSpan, "dsl-definition"), null, identity);
    }

    // Traverse the shared AST, never raw text/regex. A word in a comment,
    // dialogue, argument name, variable reference or receiver is not a call.
    private static IEnumerable<DslNode> Descendants(DslNode root, CancellationToken ct)
    {
        var stack = new Stack<DslNode>();
        stack.Push(root);
        while (stack.Count != 0)
        {
            ct.ThrowIfCancellationRequested();
            var node = stack.Pop();
            yield return node;
            foreach (var child in Children(node))
                if (child != null) stack.Push(child);
        }
    }

    private static IEnumerable<DslNode?> Children(DslNode node)
    {
        switch (node)
        {
            case ExpGroupDeclaration group:
                foreach (var member in group.Members) yield return member;
                yield return group.Intro; break;
            case ExpFamilyDeclaration family:
                foreach (var member in family.Members) yield return member; break;
            case ExpObjectiveExclusionDeclaration rule:
                yield return rule.Explanation;
                foreach (var exception in rule.Exceptions) yield return exception; break;
            case DefaultTextInputExpGroupDeclaration rule: yield return rule.Group; break;
            case ExpContextBlock context:
                yield return context.Family; yield return context.Condition; yield return context.Group; yield return context.Intro; break;
            case TextEntityDeclaration textEntity:
                foreach (var p in textEntity.Properties) yield return p.Value;
                yield return textEntity.VisibleWhen;
                yield return textEntity.Continuations; yield return textEntity.CorrectExplanation;
                foreach (var target in textEntity.ExcludedExplanations) yield return target;
                break;
            case NamedCutsceneIdDeclaration scene: foreach (var p in scene.Properties) yield return p.Value; break;
            case VisualDeclaration visual: foreach (var p in visual.Properties) yield return p.Value; break;
            case ObjectDeclaration entity:
                foreach (var p in entity.Properties) yield return p.Value;
                if (entity.DynamicName != null) foreach (var x in entity.DynamicName.Body) yield return x;
                yield return entity.CustomExplanations;
                foreach (var target in entity.ExcludedExplanations) yield return target;
                foreach (var context in entity.ExplanationContexts) yield return context;
                break;
            case ObjectiveDeclaration goal:
                foreach (var p in goal.Properties) yield return p.Value;
                yield return goal.CustomExplanations;
                foreach (var target in goal.ExcludedExplanations) yield return target; break;
            case RoomDeclaration r:
                foreach (var p in r.Properties) yield return p.Value;
                if (r.Preparation != null) yield return r.Preparation.Condition;
                foreach (var x in DslRoomSemantics.ValueAndPreparationStatements(r)) yield return x;
                if (r.RoomChanged != null) yield return r.RoomChanged;
                break;
            case DefaultPrepareRoomDeclaration a: foreach (var x in a.Body) yield return x; break;
            case PrepareDialogDeclaration a: foreach (var x in a.Body) yield return x; break;
            case StateDeclaration s: yield return s.Initializer; break;
            case FunctionDeclaration f: foreach (var x in f.Body) yield return x; break;
            case HandlerDeclaration h:
                yield return h.Phrase; yield return h.Explanation; yield return h.Condition;
                foreach (var x in h.Body) yield return x; break;
            case BeforeRoomChangeDeclaration b: foreach (var x in b.Body) yield return x; break;
            case AfterActionExecutedDeclaration a: foreach (var x in a.Body) yield return x; break;
            case BeforeActionExecutedDeclaration b: foreach (var x in b.Body) yield return x; break;
            case StartGameDeclaration s: foreach (var x in s.Body) yield return x; break;
            case StartStateDeclaration s: foreach (var x in s.Body) yield return x; break;
            case InvariantConditionsDeclaration s: foreach (var x in s.Body) yield return x; break;
            case CycleElementDeclaration c:
                yield return c.Condition; foreach (var x in c.Body) yield return x; break;
            case NextCycleDeclaration n: yield return n.Cycle; break;
            case VariableDeclaration v: yield return v.Initializer; break;
            case AssignmentStatement a: yield return a.Receiver; yield return a.Value; break;
            case ForStatement f: yield return f.Collection; foreach (var x in f.Body) yield return x; break;
            case CallStatement c: yield return c.Expression; break;
            case ReturnStatement r: yield return r.Expression; break;
            case IfStatement i:
                foreach (var branch in i.Branches)
                {
                    yield return branch.Condition;
                    foreach (var x in branch.Body) yield return x;
                }
                if (i.ElseBody != null) foreach (var x in i.ElseBody) yield return x;
                break;
            case NarStatement n: yield return n.Text; break;
            case NarRoomStatement n: yield return n.Text; break;
            case DialogueStatement d: yield return d.Text; yield return d.Insta; break;
            case NextCycleStatement n: yield return n.Cycle; break;
            case AddCycleElementStatement a: yield return a.Condition; foreach (var x in a.Body) yield return x; break;
            case MarkHappenedOnceStatement m: yield return m.Target; break;
            case MarkHappenedStatement m: yield return m.Target; break;
            case NamedCutsceneStatement n:
                yield return n.Title; foreach (var x in n.Arguments) yield return x;
                foreach (var x in n.Body) yield return x; break;
            case TextInputStatement t: yield return t.TextInput; break;
            case NarImgStatement n: yield return n.ImagePath; yield return n.Text; break;
            case ExistsExpression e: yield return e.Collection; yield return e.Predicate; break;
            case ListComprehensionExpression q: yield return q.Collection; yield return q.Predicate; yield return q.Selector; break;
            case ListExpression l: foreach (var x in l.Elements) yield return x; break;
            case UnaryExpression u: yield return u.Operand; break;
            case BinaryExpression b: yield return b.Left; yield return b.Right; break;
            case CallExpression c:
                yield return c.Receiver; foreach (var x in c.Arguments) yield return x.Expression; break;
            case MemberAccessExpression m: yield return m.Receiver; break;
            case ParenthesizedExpression p: yield return p.Expression; break;
            case ConditionalExpression c: yield return c.Condition; yield return c.WhenTrue; yield return c.WhenFalse; break;
        }
    }
}
