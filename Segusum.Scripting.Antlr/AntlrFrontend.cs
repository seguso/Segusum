using System.Diagnostics;
using Antlr4.Runtime;
using Antlr4.Runtime.Atn;
using Antlr4.Runtime.Misc;
using Antlr4.Runtime.Tree;
using Segusum.Scripting.Core;
using Segusum.Scripting.Antlr.Generated;

namespace Segusum.Scripting.Antlr;

/// <summary>Experimental parse-tree frontend; the production parser remains
/// unchanged. The old lexer is the token/UTF-16 compatibility boundary.</summary>
public static class AntlrFrontend
{
    private static readonly Dictionary<string, int> Vocabulary = new(StringComparer.Ordinal)
    {
        ["world"] = SegGrammarParser.WORLD,
        ["state"] = SegGrammarParser.STATE,
        ["def"] = SegGrammarParser.DEF,
        ["ret"] = SegGrammarParser.RET,
        ["combine"] = SegGrammarParser.COMBINE,
        ["with"] = SegGrammarParser.WITH,
        ["use"] = SegGrammarParser.USE,
        ["here"] = SegGrammarParser.HERE,
        ["for"] = SegGrammarParser.FOR,
        ["pickup"] = SegGrammarParser.PICKUP,
        ["talk-here"] = SegGrammarParser.TALK_HERE,
        ["cancel-text-input"] = SegGrammarParser.CANCEL_TEXT_INPUT,
        ["submit-text-input"] = SegGrammarParser.SUBMIT_TEXT_INPUT,
        ["room-changed"] = SegGrammarParser.ROOM_CHANGED,
        ["before-room-change"] = SegGrammarParser.BEFORE_ROOM_CHANGE,
        ["after-action-executed"] = SegGrammarParser.AFTER_ACTION_EXECUTED,
        ["before-action-executed"] = SegGrammarParser.BEFORE_ACTION_EXECUTED,
        ["start-game"] = SegGrammarParser.START_GAME,
        ["add"] = SegGrammarParser.ADD,
        ["var"] = SegGrammarParser.VAR,
        ["new-cycle"] = SegGrammarParser.NEW_CYCLE,
        ["next"] = SegGrammarParser.NEXT,
        ["phrase"] = SegGrammarParser.PHRASE,
        ["exp"] = SegGrammarParser.EXP,
        ["possible-when"] = SegGrammarParser.POSSIBLE_WHEN,
        ["important"] = SegGrammarParser.IMPORTANT,
        ["once"] = SegGrammarParser.ONCE,
        ["forever"] = SegGrammarParser.FOREVER,
        ["when"] = SegGrammarParser.WHEN,
        ["end"] = SegGrammarParser.END,
        ["if"] = SegGrammarParser.IF,
        ["elif"] = SegGrammarParser.ELIF,
        ["else"] = SegGrammarParser.ELSE,
        ["then"] = SegGrammarParser.THEN,
        ["in"] = SegGrammarParser.IN,
        ["nar"] = SegGrammarParser.NAR,
        ["nar-room"] = SegGrammarParser.NAR_ROOM,
        ["nar-img"] = SegGrammarParser.NAR_IMG,
        ["size"] = SegGrammarParser.SIZE,
        ["show-in-text"] = SegGrammarParser.SHOW_IN_TEXT,
        ["call"] = SegGrammarParser.CALL,
        ["makes-no-sense"] = SegGrammarParser.MAKES_NO_SENSE,
        ["prevent-room-change"] = SegGrammarParser.PREVENT_ROOM_CHANGE,
        ["mark-happened-once"] = SegGrammarParser.MARK_HAPPENED_ONCE,
        ["mark-happened"] = SegGrammarParser.MARK_HAPPENED,
        ["finish-game"] = SegGrammarParser.FINISH_GAME,
        ["do-not-advance-time"] = SegGrammarParser.DO_NOT_ADVANCE_TIME,
        ["named-cutscene"] = SegGrammarParser.NAMED_CUTSCENE,
        ["text-input"] = SegGrammarParser.TEXT_INPUT,
        ["and"] = SegGrammarParser.AND,
        ["or"] = SegGrammarParser.OR,
        ["not"] = SegGrammarParser.NOT,
        ["exists"] = SegGrammarParser.EXISTS,
        ["from"] = SegGrammarParser.FROM,
        ["where"] = SegGrammarParser.WHERE,
        ["select"] = SegGrammarParser.SELECT,
        ["true"] = SegGrammarParser.TRUE,
        ["false"] = SegGrammarParser.FALSE,
        ["null"] = SegGrammarParser.NULL,
        ["ref"] = SegGrammarParser.REF,
        ["this"] = SegGrammarParser.THIS,
        ["not-seen-recently"] = SegGrammarParser.NOT_SEEN_RECENTLY,
        ["was-seen-at-least-once"] = SegGrammarParser.WAS_SEEN_AT_LEAST_ONCE,
        ["\n"] = SegGrammarParser.NL,
        [";"] = SegGrammarParser.SEMI,
        [":"] = SegGrammarParser.COLON,
        [","] = SegGrammarParser.COMMA,
        ["("] = SegGrammarParser.LPAREN,
        [")"] = SegGrammarParser.RPAREN,
        ["["] = SegGrammarParser.LBRACKET,
        ["]"] = SegGrammarParser.RBRACKET,
        ["."] = SegGrammarParser.DOT,
        ["="] = SegGrammarParser.ASSIGN,
        ["+="] = SegGrammarParser.PLUS_ASSIGN,
        ["-="] = SegGrammarParser.MINUS_ASSIGN,
        ["++"] = SegGrammarParser.INC,
        ["=="] = SegGrammarParser.EQ,
        ["!="] = SegGrammarParser.NE,
        [">="] = SegGrammarParser.GE,
        ["<="] = SegGrammarParser.LE,
        [">"] = SegGrammarParser.GT,
        ["<"] = SegGrammarParser.LT,
        ["+"] = SegGrammarParser.PLUS,
        ["-"] = SegGrammarParser.MINUS,
        ["*"] = SegGrammarParser.STAR,
        ["/"] = SegGrammarParser.SLASH,
        ["%"] = SegGrammarParser.PERCENT,
        ["?"] = SegGrammarParser.QUESTION,
    };

    public sealed record SyntaxIssue(int Line, int Column, int Offset, string Token, string Message);
    public sealed record ParseResult(SegGrammarParser.DocumentContext Tree,
        IReadOnlyList<DslDiagnostic> LexerDiagnostics, IReadOnlyList<SyntaxIssue> SyntaxDiagnostics,
        int TokenCount, int OriginalTokenCount, int RawPayloadCount, string PredictionMode, double LexAndAdaptMs,
        double LexerMs,
        IReadOnlyList<AttemptMetrics> Attempts, StructuralSummary? StreamedStructure = null,
        DslDocument? Ast = null, double AstBuildMs = 0);

    public sealed record StructuralSummary(string? World, int[] DeclarationOffsets, int[] StatementOffsets);

    public sealed record DecisionMetrics(int Decision, string Rule, int Calls, double TotalMs, double MaxMs);
    public sealed record AttemptMetrics(string Mode, double ElapsedMs, string Outcome, IReadOnlyList<DecisionMetrics> HotDecisions);

    public static ParseResult Parse(DslSource source, CancellationToken cancellationToken = default,
        TimeSpan? attemptBudget = null, bool llOnly = false, bool profile = true,
        bool eagerTokens = false, bool streamStructure = false, bool buildAst = false)
    {
        if (buildAst && streamStructure) throw new ArgumentException("The AST visitor requires a parse tree.");
        var lexTimer = Stopwatch.StartNew();
        var lexerDiagnostics = new List<DslDiagnostic>();
        var tokens = DslLexer.Lex(source, lexerDiagnostics, cancellationToken);
        double lexerMs = lexTimer.Elapsed.TotalMilliseconds;
        int originalTokenCount = tokens.Count;
        var adapted = PrepareTokens(source, tokens, cancellationToken, eagerTokens, profile);
        int rawPayloadCount = adapted.Count(t => t.Type == SegGrammarParser.RAW_TEXT);
        lexTimer.Stop();
        var budget = attemptBudget ?? TimeSpan.FromSeconds(8);
        var attempts = new List<AttemptMetrics>();

        (SegGrammarParser.DocumentContext? Tree, List<SyntaxIssue> Diagnostics, StructuralSummary? Structure) TryParse(bool sll)
        {
            string mode = sll ? "SLL" : "LL";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(budget);
            var ct = timeout.Token;
            var stream = new CheckedTokenStream(new ListTokenSource(adapted, source.Path), ct);
            // Benchmark the ordinary generated parser without a simulator
            // override allocating and timing every adaptive prediction.
            SegGrammarParser parser = profile
                ? new InstrumentedParser(stream, ct, sll)
                : new SegGrammarParser(stream);
            parser.Interpreter.PredictionMode = sll ? PredictionMode.SLL : PredictionMode.LL;
            var simulator = (parser as InstrumentedParser)?.Simulator;
            var syntaxDiagnostics = new List<SyntaxIssue>();
            parser.RemoveErrorListeners();
            parser.AddErrorListener(new ErrorCollector(syntaxDiagnostics));
            if (sll) parser.ErrorHandler = new BailErrorStrategy();
            // The listener is attempt-local: discard partial SLL reductions.
            var listener = streamStructure ? new StructureListener() : null;
            if (listener != null)
            {
                parser.BuildParseTree = false;
                parser.AddParseListener(listener);
            }
            var timer = Stopwatch.StartNew();
            var outcome = "error";
            using var heartbeat = simulator == null ? null : new Timer(_ => simulator.LogProgress(mode),
                null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            if (profile) Console.Error.WriteLine($"antlrAttempt mode={mode} tokens={adapted.Count} budgetMs={budget.TotalMilliseconds:0}");
            try
            {
                var tree = parser.document();
                ct.ThrowIfCancellationRequested();
                outcome = syntaxDiagnostics.Count == 0 ? "success" : "syntax-errors";
                return (tree, syntaxDiagnostics, listener?.Snapshot());
            }
            catch (ParseCanceledException) when (sll && !ct.IsCancellationRequested)
            {
                outcome = "bail-fallback";
                if (profile) Console.Error.WriteLine("antlrFallback reason=sll-syntax-or-context-conflict");
                return (null, syntaxDiagnostics, null);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                outcome = "timeout";
                throw new TimeoutException($"ANTLR {mode} exceeded {budget.TotalMilliseconds:0} ms; {simulator?.LastLocation ?? "unprofiled"}");
            }
            finally
            {
                var metrics = simulator?.Metrics() ?? Array.Empty<DecisionMetrics>();
                attempts.Add(new AttemptMetrics(mode, timer.Elapsed.TotalMilliseconds, outcome, metrics));
                if (profile)
                {
                    Console.Error.WriteLine($"antlrAttemptEnd mode={mode} outcome={outcome} elapsedMs={timer.Elapsed.TotalMilliseconds:0.0} last={simulator?.LastLocation}");
                    foreach (var m in metrics.Take(8))
                        Console.Error.WriteLine($"antlrDecision mode={mode} decision={m.Decision} rule={m.Rule} calls={m.Calls} totalMs={m.TotalMs:0.0} maxMs={m.MaxMs:0.0}");
                }
            }
        }

        ParseResult Complete(SegGrammarParser.DocumentContext tree, List<SyntaxIssue> issues,
            string mode, StructuralSummary? structure)
        {
            DslDocument? ast = null;
            double astMs = 0;
            if (buildAst && lexerDiagnostics.Count == 0 && issues.Count == 0)
            {
                var started = Stopwatch.GetTimestamp();
                ast = new AstBuilder(source, tokens, cancellationToken).VisitDocument(tree);
                astMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            return new ParseResult(tree, lexerDiagnostics, issues, adapted.Count, originalTokenCount, rawPayloadCount,
                mode, lexTimer.Elapsed.TotalMilliseconds, lexerMs, attempts, structure, ast, astMs);
        }

        if (!llOnly)
        {
            var first = TryParse(true);
            if (first.Tree != null && first.Diagnostics.Count == 0)
                return Complete(first.Tree, first.Diagnostics, "SLL", first.Structure);
        }
        // A syntax bail in SLL is not itself a grammar rejection. Retry
        // from the beginning with a fresh parser and full LL prediction.
        // A timeout is different: do not run the same expensive input twice.
        var second = TryParse(false);
        return Complete(second.Tree!, second.Diagnostics, llOnly ? "LL" : "LL-fallback", second.Structure);
    }

    internal static int TokenType(DslToken token) => token.Kind switch
    {
        DslTokenKind.EndOfFile => TokenConstants.EOF,
        DslTokenKind.String => SegGrammarParser.STRING,
        DslTokenKind.Number => SegGrammarParser.NUMBER,
        DslTokenKind.NewLine => SegGrammarParser.NL,
        DslTokenKind.Semicolon => SegGrammarParser.SEMI,
        DslTokenKind.Colon => SegGrammarParser.COLON,
        DslTokenKind.Comma => SegGrammarParser.COMMA,
        DslTokenKind.LParen => SegGrammarParser.LPAREN,
        DslTokenKind.RParen => SegGrammarParser.RPAREN,
        DslTokenKind.LBracket => SegGrammarParser.LBRACKET,
        DslTokenKind.RBracket => SegGrammarParser.RBRACKET,
        _ => Vocabulary.TryGetValue(token.Text, out int type) ? type :
            token.Kind == DslTokenKind.Identifier ? SegGrammarParser.ID : SegGrammarParser.OTHER
    };

    internal static IToken Materialize(DslToken token, int type) => new CommonToken(type, token.Text)
    {
        StartIndex = token.Span.Start,
        StopIndex = token.Span.Start + token.Span.Length - 1,
        Line = token.Span.Line,
        Column = token.Span.Column - 1
    };

    private static List<IToken> PrepareTokens(DslSource source, IReadOnlyList<DslToken> tokens,
        CancellationToken ct, bool eager, bool profile)
    {
        // The eager route is an A/B control: allocate the entire original
        // ANTLR token list before framing, just like tranche 7d.
        List<IToken>? materialized = null;
        if (eager)
        {
            materialized = new List<IToken>(tokens.Count);
            foreach (var token in tokens)
            {
                ct.ThrowIfCancellationRequested();
                materialized.Add(Materialize(token, TokenType(token)));
            }
        }
        return LogicalTokenFramer.Frame(source, tokens, materialized, ct, profile);
    }

    // Test the actual parser input, not just the number of declarations.
    // The control uses the same framing decisions but eager materialization.
    internal static int VerifyFramedTokens(DslSource source)
    {
        var tokens = DslLexer.Lex(source, new List<DslDiagnostic>());
        var eager = PrepareTokens(source, tokens, CancellationToken.None, true, false);
        var deferred = PrepareTokens(source, tokens, CancellationToken.None, false, false);
        if (eager.Count != deferred.Count)
            throw new InvalidOperationException("Framed token count mismatch: " + source.Path);
        for (int i = 0; i < eager.Count; i++)
        {
            var a = eager[i];
            var b = deferred[i];
            if (a.Type != b.Type || a.Text != b.Text || a.StartIndex != b.StartIndex ||
                a.StopIndex != b.StopIndex || a.Line != b.Line || a.Column != b.Column ||
                a.Channel != b.Channel)
                throw new InvalidOperationException($"Framed token mismatch at index {i}: {source.Path}");
        }
        return deferred.Count;
    }

    // Generic rule callbacks work without a generated typed listener.
    // Probe structural reductions only, not the final DSL AST.
    internal static bool IsCountedStatement(ParserRuleContext ctx) =>
        ctx is SegGrammarParser.CommonStatementContext or
            SegGrammarParser.NestedAddElementContext or SegGrammarParser.ClauseGenericStatementContext ||
        ctx is SegGrammarParser.GenericTailContext && ctx.Parent is
            (SegGrammarParser.StatementContext or SegGrammarParser.HandlerItemContext);

    private sealed class StructureListener : IParseTreeListener
    {
        private string? world;
        private readonly List<int> declarations = new();
        private readonly List<int> statements = new();

        public void EnterEveryRule(ParserRuleContext ctx)
        {
            if (ctx is SegGrammarParser.DeclarationContext)
                declarations.Add(ctx.Start.StartIndex);
            else if (IsCountedStatement(ctx))
                statements.Add(ctx.Start.StartIndex);
            else if (ctx is SegGrammarParser.WordContext && ctx.Parent is SegGrammarParser.DocumentContext)
                world = ctx.Start.Text;
        }

        public void ExitEveryRule(ParserRuleContext ctx) { }
        public void VisitTerminal(ITerminalNode node) { }
        public void VisitErrorNode(IErrorNode node) { }
        public StructuralSummary Snapshot() => new(world, declarations.ToArray(), statements.ToArray());
    }

    private sealed class CheckedTokenStream(ITokenSource source, CancellationToken ct) : CommonTokenStream(source)
    {
        private int checks;
        public override IToken LT(int k)
        {
            if ((++checks & 255) == 0) ct.ThrowIfCancellationRequested();
            return base.LT(k);
        }
        public override void Consume()
        {
            if ((++checks & 255) == 0) ct.ThrowIfCancellationRequested();
            base.Consume();
        }
    }

    private sealed class InstrumentedParser : SegGrammarParser
    {
        public DecisionSimulator Simulator { get; }
        public InstrumentedParser(ITokenStream input, CancellationToken ct, bool sll) : base(input)
        {
            Simulator = new DecisionSimulator(this, ct);
            Simulator.PredictionMode = sll ? Antlr4.Runtime.Atn.PredictionMode.SLL : Antlr4.Runtime.Atn.PredictionMode.LL;
            Interpreter = Simulator;
        }
    }

    // Instrument actual adaptive predictions, not just the parser rule
    // stack. The timer can report a decision even while it has not returned.
    private sealed class DecisionSimulator : ParserATNSimulator
    {
        private readonly CancellationToken ct;
        private readonly string[] rules;
        private readonly int[] calls;
        private readonly long[] ticks;
        private readonly long[] maxTicks;
        private sealed record DecisionLocation(int Decision, string Rule, int Line, int Column, int Offset, long Started);
        private DecisionLocation? last;
        private bool predicting;
        public DecisionSimulator(SegGrammarParser parser, CancellationToken ct)
            : base(parser, parser.Atn, parser.Interpreter.decisionToDFA, new PredictionContextCache())
        {
            this.ct = ct;
            rules = Enumerable.Range(0, parser.Atn.NumberOfDecisions)
                .Select(i => parser.RuleNames[parser.Atn.GetDecisionState(i).ruleIndex]).ToArray();
            calls = new int[rules.Length];
            ticks = new long[rules.Length];
            maxTicks = new long[rules.Length];
        }

        public override int AdaptivePredict(ITokenStream input, int decision, ParserRuleContext outerContext)
        {
            ct.ThrowIfCancellationRequested();
            var token = input.LT(1);
            long started = Stopwatch.GetTimestamp();
            Volatile.Write(ref last, new DecisionLocation(decision, rules[decision], token.Line,
                token.Column + 1, token.StartIndex, started));
            Volatile.Write(ref predicting, true);
            try { return base.AdaptivePredict(input, decision, outerContext); }
            finally
            {
                long elapsed = Stopwatch.GetTimestamp() - started;
                calls[decision]++;
                ticks[decision] += elapsed;
                maxTicks[decision] = Math.Max(maxTicks[decision], elapsed);
                Volatile.Write(ref predicting, false);
            }
        }

        public string LastLocation
        {
            get
            {
                var p = Volatile.Read(ref last);
                return p == null ? "no-adaptive-decision" :
                    $"decision={p.Decision} rule={p.Rule} line={p.Line} column={p.Column} offset={p.Offset}";
            }
        }

        public void LogProgress(string mode)
        {
            var p = Volatile.Read(ref last);
            if (p == null) return;
            bool active = Volatile.Read(ref predicting);
            Console.Error.WriteLine($"antlrProgress mode={mode} activeDecision={active} {LastLocation} sinceDecisionStartMs={Stopwatch.GetElapsedTime(p.Started).TotalMilliseconds:0}");
        }

        public IReadOnlyList<DecisionMetrics> Metrics() =>
            Enumerable.Range(0, rules.Length).Where(i => calls[i] != 0)
                .OrderByDescending(i => ticks[i]).Take(12)
                .Select(i => new DecisionMetrics(i, rules[i], calls[i],
                    ticks[i] * 1000.0 / Stopwatch.Frequency, maxTicks[i] * 1000.0 / Stopwatch.Frequency)).ToArray();
    }

    private sealed class ErrorCollector(List<SyntaxIssue> issues) : BaseErrorListener
    {
        public override void SyntaxError(TextWriter output, IRecognizer recognizer, IToken offendingSymbol,
            int line, int charPositionInLine, string msg, RecognitionException e)
        {
            issues.Add(new SyntaxIssue(line, charPositionInLine + 1,
                offendingSymbol?.StartIndex ?? -1, offendingSymbol?.Text ?? "", msg));
        }
    }
}
