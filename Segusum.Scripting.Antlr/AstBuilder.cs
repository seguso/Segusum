using Antlr4.Runtime;
using Antlr4.Runtime.Tree;
using Segusum.Scripting.Core;
using Segusum.Scripting.Antlr.Generated;
using static Segusum.Scripting.Antlr.Generated.SegGrammarParser;

namespace Segusum.Scripting.Antlr;

/// <summary>Converts a valid ANTLR tree into the existing public DSL AST.
/// No legacy parser calls, no semantic binding, no fallback ASTs.
/// The span convention intentionally matches the original parser (often
/// only the first token, not the complete syntactic construct).</summary>
internal sealed class AstBuilder(DslSource source, IReadOnlyList<DslToken> originalTokens, CancellationToken ct)
    : SegGrammarBaseVisitor<DslDocument>
{
    private static T? Child<T>(ParserRuleContext c) where T : ParserRuleContext => c.GetRuleContext<T>(0);
    private static T Required<T>(ParserRuleContext c) where T : ParserRuleContext =>
        Child<T>(c) ?? throw new InvalidOperationException($"Missing {typeof(T).Name} in {c.GetType().Name} at {c.Start.Line}:{c.Start.Column + 1}");
    private static T[] Children<T>(ParserRuleContext c) where T : ParserRuleContext => c.GetRuleContexts<T>();
    private static bool Has(ParserRuleContext c, int type) => c.GetToken(type, 0) != null;
    private static IToken Token(ParserRuleContext c, int type) => c.GetToken(type, 0).Symbol;
    private SourceSpan Span(IToken t) => new(source.Path, t.StartIndex, Math.Max(0, t.StopIndex - t.StartIndex + 1), t.Line, t.Column + 1);
    private SourceSpan Span(ParserRuleContext c) => Span(c.Start);
    private static InvalidOperationException Unsupported(ParserRuleContext c) =>
        new($"Unsupported AST shape {c.GetType().Name} at {c.Start.Line}:{c.Start.Column + 1}: {c.Start.Text}");
    private int visits;
    private void Check() { if ((++visits & 255) == 0) ct.ThrowIfCancellationRequested(); }

    public override DslDocument VisitDocument(DocumentContext c)
    {
        ct.ThrowIfCancellationRequested();
        var declarations = Children<DeclarationContext>(c).Select(Declaration).ToArray();
        return new DslDocument(Required<WordContext>(c).Start.Text, declarations);
    }

    private DslDeclaration Declaration(DeclarationContext c)
    {
        Check();
        var span = Span(c);
        if (Child<FunctionDeclarationContext>(c) is { } function)
        {
            var name = Required<WordContext>(function);
            var parameters = Children<ParameterContext>(function);
            return new FunctionDeclaration(name.Start.Text,
                parameters.Select(p => (Required<ParameterNameContext>(p).Start.Text, TypeName(Required<TypeNameContext>(p)))).ToArray(),
                Child<TypeNameContext>(function) is { } ret ? TypeName(ret) : null,
                Body(Required<BodyContext>(function)), span)
            {
                NameSpan = Span(name),
                ParameterSpans = parameters.Select(p => Span(Required<ParameterNameContext>(p))).ToArray()
            };
        }
        if (Child<HandlerDeclarationContext>(c) is { } handler) return Handler(handler);
        if (Child<EventDeclarationContext>(c) is { } ev)
        {
            var body = Body(Required<BodyContext>(ev));
            return ev.Start.Type switch
            {
                BEFORE_ROOM_CHANGE => new BeforeRoomChangeDeclaration(body, span),
                AFTER_ACTION_EXECUTED => new AfterActionExecutedDeclaration(body, span),
                BEFORE_ACTION_EXECUTED => new BeforeActionExecutedDeclaration(body, span),
                START_GAME => new StartGameDeclaration(body, span),
                _ => throw Unsupported(ev)
            };
        }
        if (Child<TopLevelAddContext>(c) is { } add)
        {
            var h = CycleHeader(Required<CycleHeaderContext>(add));
            var body = new List<DslStatement>();
            DslExpression? condition = null;
            foreach (var item in Children<TopLevelCycleItemContext>(add))
                if (item.Start.Type == WHEN) condition = Expr(item); else AddStatements(item, body);
            return new CycleElementDeclaration(h.Cycle.Text, h.Id.Text, h.Important, h.Repeat, condition, body, span)
            { CycleSpan = Span(h.Cycle), IdSpan = Span(h.Id) };
        }
        var words = Children<WordContext>(c);
        return c.Start.Type switch
        {
            STATE => new StateDeclaration(words[0].Start.Text, words[1].Start.Text, Expr(c), span) { NameSpan = Span(words[0]) },
            VAR => new CycleDeclaration(words[0].Start.Text, span) { VariableSpan = Span(words[0]) },
            NEXT => new NextCycleDeclaration(Expr(c), span),
            _ => throw Unsupported(c)
        };
    }

    private static string TypeName(TypeNameContext c)
    {
        string type = Required<WordContext>(c).Start.Text;
        var args = Children<TypeNameContext>(c);
        if (args.Length != 0) type += "<" + string.Join(", ", args.Select(TypeName)) + ">";
        foreach (var _ in c.GetTokens(LBRACKET)) type += "[]";
        if (Has(c, QUESTION)) type += "?";
        return type;
    }

    private HandlerDeclaration Handler(HandlerDeclarationContext c)
    {
        var header = Required<HandlerHeaderContext>(c);
        var words = Children<WordContext>(header);
        var first = words[0].Start;
        IToken? second = header.Start.Type == COMBINE ? words[1].Start : null;
        IToken? target = header.Start.Type == USE && Has(header, FOR) ? words[1].Start : null;
        string kind = header.Start.Type == USE ? target != null ? "use-for" : "use-here" : header.Start.Text;
        DslExpression? phrase = null, explanation = null, condition = null;
        var body = new List<DslStatement>();
        foreach (var item in Children<HandlerItemContext>(c))
        {
            switch (item.Start.Type)
            {
                case PHRASE: phrase = Expr(item); break;
                case EXP: explanation = Expr(item); break;
                case POSSIBLE_WHEN: condition = Expr(item); break;
                default: AddStatements(item, body); break;
            }
        }
        return new HandlerDeclaration(kind, first.Text, second?.Text, target?.Text, phrase, explanation, condition, body, Span(c))
        { FirstSpan = Span(first), SecondSpan = second == null ? null : Span(second), TargetSpan = target == null ? null : Span(target) };
    }

    private static (IToken Cycle, IToken Id, bool Important, string? Repeat) CycleHeader(CycleHeaderContext c)
    {
        var words = Children<WordContext>(c);
        return (words[0].Start, words[1].Start, Has(c, IMPORTANT), Has(c, ONCE) ? "once" : Has(c, FOREVER) ? "forever" : null);
    }

    private IReadOnlyList<DslStatement> Body(BodyContext c)
    {
        var body = new List<DslStatement>();
        foreach (var statement in Children<StatementContext>(c)) AddStatements(statement, body);
        return body;
    }

    private void AddStatements(ParserRuleContext c, List<DslStatement> body)
    {
        Check();
        if (Child<CommonStatementContext>(c) is { } common) { body.Add(Statement(common)); return; }
        if (Child<NestedAddChainContext>(c) is { } chain)
        {
            foreach (var element in Children<NestedAddElementContext>(chain))
            {
                var h = CycleHeader(Required<CycleHeaderContext>(element));
                DslExpression? condition = null;
                var nested = new List<DslStatement>();
                foreach (var item in Children<NestedCycleItemContext>(element))
                    if (item.Start.Type == WHEN) condition = Expr(item); else AddStatements(item, nested);
                body.Add(new AddCycleElementStatement(h.Cycle.Text, h.Id.Text, h.Important, h.Repeat, condition, nested, Span(element))
                { CycleSpan = Span(h.Cycle), IdSpan = Span(h.Id) });
            }
            return;
        }
        if (Child<ClauseGenericStatementContext>(c) is { } clause)
        { body.Add(Generic(clause.Start, Required<GenericTailContext>(clause))); return; }
        if (Child<GenericTailContext>(c) is { } tail) { body.Add(Generic(c.Start, tail)); return; }
        throw Unsupported(c);
    }

    private DslStatement Statement(CommonStatementContext c)
    {
        Check();
        var span = Span(c);
        if (Child<IfStatementContext>(c) is { } iff)
        {
            var expressions = Children<ExpressionContext>(iff);
            var bodies = Children<BodyContext>(iff);
            var branches = expressions.Select((e, i) => (Expression(e), Body(bodies[i]))).ToArray();
            return new IfStatement(branches, Has(iff, ELSE) ? Body(bodies[^1]) : null, span);
        }
        if (Child<NamedCutsceneContext>(c) is { } cut)
        {
            var id = Required<WordContext>(cut);
            var args = new List<DslExpression>();
            DslExpression? title = null;
            for (int i = 0; i < cut.ChildCount; i++)
            {
                if (cut.GetChild(i) is SimpleAtomContext atom)
                { if (title == null) title = Simple(atom); else args.Add(Simple(atom)); }
                else if (cut.GetChild(i) is ListValueContext list) args.Add(List(list));
            }
            return new NamedCutsceneStatement(id.Start.Text, title ?? throw Unsupported(cut), args, Body(Required<BodyContext>(cut)), span)
            { IdSpan = Span(id) };
        }
        if (Child<StatementNameContext>(c) is { } name) return Generic(name.Start, Required<GenericTailContext>(c));
        switch (c.Start.Type)
        {
            case RET: return new ReturnStatement(Child<ExpressionContext>(c) is { } e ? Expression(e) : null, span);
            case VAR:
                var word = Required<WordContext>(c);
                return new VariableDeclaration(word.Start.Text, Expr(c), span)
                { NameSpan = Span(word), Type = Child<TypeNameContext>(c) is { } t ? TypeName(t) : null };
            case FOR: return new ForStatement(Required<WordContext>(c).Start.Text, Expr(c), Body(Required<BodyContext>(c)), span);
            case NEXT: return new NextCycleStatement(Expr(c), span);
            case MAKES_NO_SENSE: return new MakesNoSenseStatement(span);
            case PREVENT_ROOM_CHANGE: return new PreventRoomChangeStatement(span);
            case FINISH_GAME: return new FinishGameStatement(span);
            case DO_NOT_ADVANCE_TIME: return new DoNotAdvanceTimeStatement(span);
            case MARK_HAPPENED_ONCE: return new MarkHappenedOnceStatement(Expr(c), span);
            case MARK_HAPPENED: return new MarkHappenedStatement(Expr(c), span);
            case TEXT_INPUT: return new TextInputStatement(Expr(c), span);
            case NAR: return new NarStatement(Narrative(c), span);
            case NAR_ROOM: return new NarRoomStatement(Narrative(c), span);
            case NAR_IMG:
                var sizes = Children<WordContext>(c);
                return new NarImgStatement(Simple(Required<SimpleAtomContext>(c)), sizes.LastOrDefault()?.Start.Text,
                    Has(c, SHOW_IN_TEXT), Narrative(c), span);
            default: throw Unsupported(c);
        }
    }

    private DslStatement Generic(IToken head, GenericTailContext c)
    {
        var span = Span(head);
        if (Has(c, RAW_TEXT))
        {
            var raw = (RawPayloadToken)Token(c, RAW_TEXT);
            var text = StripComment(raw.Text).Trim();
            var literal = new LiteralExpression(text, text.Length >= 2 && text[0] == '"' && text[^1] == '"' ? "string" : "raw-string",
                new SourceSpan(source.Path, raw.StartIndex, text.Length, raw.Line, raw.Column + 1));
            return new DialogueStatement(head.Text, literal, span)
            { CharacterSpan = span, Insta = Child<ExpressionContext>(c) is { } e ? Expression(e) : null };
        }
        if (Has(c, INC)) return new IncrementStatement(head.Text, span) { NameSpan = span };
        if (Has(c, DOT))
        {
            var member = Required<WordContext>(c).Start;
            var receiver = new IdentifierExpression(head.Text, span);
            if (Has(c, ASSIGN)) return new AssignmentStatement(member.Text, "=", Expr(c), span)
            { Receiver = receiver, MemberName = member.Text, MemberSpan = Span(member) };
            var args = Arguments(c);
            DslExpression expression = args.Count == 0
                ? new MemberAccessExpression(receiver, member.Text, span) { MemberSpan = Span(member) }
                : new CallExpression(member.Text, args, span) { Receiver = receiver, NameSpan = Span(member) };
            return new CallStatement(expression, span);
        }
        if (c.Start.Type is ASSIGN or PLUS_ASSIGN or MINUS_ASSIGN)
            return new AssignmentStatement(head.Text, c.Start.Text, Expr(c), span) { NameSpan = span };
        return new CallStatement(new CallExpression(head.Text, Arguments(c), span) { NameSpan = span }, span);
    }

    private DslExpression Narrative(ParserRuleContext c)
    {
        var raw = (RawPayloadToken)Token(c, RAW_TEXT);
        int start = raw.FirstSpan.Start;
        int end = source.Text.IndexOf('\n', start);
        if (end < 0) end = source.Text.Length;
        var text = StripComment(source.Text.Substring(start, end - start)).Trim();
        return new LiteralExpression(text, "raw-string", raw.BoundarySpan);
    }

    private static string StripComment(string text)
    {
        for (int i = 0; i + 1 < text.Length; i++)
            if (text[i] == '/' && text[i + 1] == '/' && (i == 0 || char.IsWhiteSpace(text[i - 1])))
                return text.Substring(0, i);
        return text;
    }

    private DslExpression Expr(ParserRuleContext c) => Expression(Required<ExpressionContext>(c));
    private DslExpression Expression(ExpressionContext c) => Reduce(Required<OrExprContext>(c));

    // The grammar already encodes precedence. Fold each precedence level
    // left-to-right rather than reparsing the original token stream.
    private DslExpression Reduce(ParserRuleContext c)
    {
        Check();
        if (c is PrefixContext or ArgumentAtomContext) return Prefix(c);
        DslExpression? left = null;
        string? op = null;
        for (int i = 0; i < c.ChildCount; i++)
        {
            if (c.GetChild(i) is ParserRuleContext child)
            {
                var right = Reduce(child);
                left = left == null ? right : new BinaryExpression(op ?? throw Unsupported(c), left, right, left.Span);
            }
            else if (c.GetChild(i) is ITerminalNode terminal) op = terminal.Symbol.Text;
        }
        return left ?? throw Unsupported(c);
    }

    private DslExpression Prefix(ParserRuleContext c)
    {
        var span = Span(c);
        DslExpression value;
        if (c.Start.Type == NOT)
            return new UnaryExpression("not", Reduce(Required<ComparisonContext>(c)), span);
        if (c.Start.Type == IF)
        {
            var e = Children<ExpressionContext>(c);
            return new ConditionalExpression(Expression(e[0]), Expression(e[1]), Expression(e[2]), span);
        }
        if (c.Start.Type == EXISTS)
        {
            var item = Required<WordContext>(c);
            return new ExistsExpression(Collection(Required<CollectionContext>(c)), item.Start.Text, Expr(c), span)
            { ItemSpan = Span(item) };
        }
        if (c.Start.Type == LPAREN) value = new ParenthesizedExpression(Expr(c), span);
        else if (Child<ListValueContext>(c) is { } list) value = List(list);
        else if (c.Start.Type == REF) return new FunctionReferenceExpression(Required<WordContext>(c).Start.Text, span);
        else if (c.Start.Type == THIS) value = new ThisExpression(span);
        else if (Child<ExpressionNameContext>(c) is { } name)
        {
            value = new IdentifierExpression(name.Start.Text, Span(name));
            if (Has(c, NOT_SEEN_RECENTLY))
            {
                var argument = Required<PrefixContext>(c);
                return new CallExpression("not-seen-recently", new[] {
                    new DslArgument(null, value, span),
                    new DslArgument(null, Prefix(argument), FollowingSpan(argument.Stop))
                }, span);
            }
            if (Has(c, WAS_SEEN_AT_LEAST_ONCE))
                return new CallExpression("was-seen-at-least-once", new[] { new DslArgument(null, value, span) }, span);
            if (Child<NonemptyArgumentsContext>(c) != null)
                return new CallExpression(name.Start.Text, Arguments(c), span) { NameSpan = Span(name) };
        }
        else return c.Start.Type switch
        {
            STRING => new LiteralExpression(c.Start.Text, "string", span),
            NUMBER => new LiteralExpression(c.Start.Text, "number", span),
            TRUE or FALSE => new LiteralExpression(c.Start.Text, "bool", span),
            NULL => new LiteralExpression("null", "null", span),
            NEW_CYCLE => new LiteralExpression("new-cycle", "cycle", span),
            _ => throw Unsupported(c)
        };
        foreach (var suffix in Children<MemberSuffixContext>(c))
        {
            var member = Required<WordContext>(suffix).Start;
            var args = Arguments(suffix);
            value = args.Count == 0
                ? new MemberAccessExpression(value, member.Text, span) { MemberSpan = Span(member) }
                : new CallExpression(member.Text, args, span) { Receiver = value, NameSpan = Span(member) };
        }
        return value;
    }

    private DslExpression Simple(SimpleAtomContext c) => c.Start.Type switch
    {
        STRING => new LiteralExpression(c.Start.Text, "string", Span(c)),
        NUMBER => new LiteralExpression(c.Start.Text, "number", Span(c)),
        NULL => new LiteralExpression("null", "null", Span(c)),
        _ => new IdentifierExpression(c.Start.Text, Span(c))
    };

    private DslExpression Collection(CollectionContext c)
    {
        var value = Simple(Required<SimpleAtomContext>(c));
        foreach (var member in Children<WordContext>(c))
            value = new MemberAccessExpression(value, member.Start.Text, value.Span) { MemberSpan = Span(member) };
        return value;
    }

    private DslExpression List(ListValueContext c)
    {
        var exprs = Children<ExpressionContext>(c);
        if (!Has(c, FROM)) return new ListExpression(exprs.Select(Expression).ToArray(), Span(c));
        var item = Required<WordContext>(c);
        return new ListComprehensionExpression(Collection(Required<CollectionContext>(c)), item.Start.Text,
            new ParenthesizedExpression(Expression(exprs[0]), Span(Token(c, LPAREN))),
            Expression(exprs[1]), Span(c)) { ItemSpan = Span(item) };
    }

    private IReadOnlyList<DslArgument> Arguments(ParserRuleContext c)
    {
        var args = Child<NonemptyArgumentsContext>(c) ??
            (Child<ArgumentsContext>(c) is { } wrapper ? Child<NonemptyArgumentsContext>(wrapper) : null);
        if (args == null) return Array.Empty<DslArgument>();
        return Children<ArgumentContext>(args).Select(a =>
            new DslArgument(Child<ArgumentNameContext>(a)?.Start.Text,
                Child<ExpressionContext>(a) is { } expr ? Expression(expr) : Prefix(Required<ArgumentAtomContext>(a)),
                Span(a))).ToArray();
    }

    // One unusual legacy postfix operator stores the span AFTER its operand.
    // Preserve this compatibility quirk using the original lexer tokens.
    private SourceSpan FollowingSpan(IToken stop)
    {
        int lo = 0, hi = originalTokens.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (originalTokens[mid].Span.Start <= stop.StopIndex) lo = mid + 1;
            else hi = mid;
        }
        return originalTokens[Math.Min(lo, originalTokens.Count - 1)].Span;
    }
}
