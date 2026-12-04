using System.Diagnostics;
using Antlr4.Runtime;
using Antlr4.Runtime.Atn;
using Antlr4.Runtime.Misc;
using Segusum.Scripting.Antlr.Generated;
using Segusum.Scripting.Core;

namespace Segusum.Scripting.Antlr;

internal static class ExplicitAstFrontend
{
    internal sealed record Result(DslDocument Document, string PredictionMode,
        double LexAndFrameMs, double ParseMs, double AstMs);
    private sealed class Errors(List<string> messages) : BaseErrorListener
    {
        public override void SyntaxError(TextWriter output, IRecognizer recognizer, IToken offendingSymbol,
            int line, int charPositionInLine, string msg, RecognitionException e) =>
            messages.Add($"{line}:{charPositionInLine + 1} {msg}");
    }
    public static Result Parse(DslSource source, CancellationToken ct = default)
    {
        var timer = Stopwatch.StartNew();
        var diagnostics = new List<DslDiagnostic>();
        var tokens = DslLexer.Lex(source, diagnostics, ct);
        if (diagnostics.Count != 0) throw new InvalidOperationException(string.Join("\n", diagnostics.Take(20)));
        var framed = LogicalTokenFramer.Frame(source, tokens, null, ct, false);
        double lexMs = timer.Elapsed.TotalMilliseconds;
        ExplicitCallsParser.DocumentContext Attempt(bool sll)
        {
            var parser = new ExplicitCallsParser(new CheckedStream(new ListTokenSource(framed, source.Path), ct));
            parser.Interpreter.PredictionMode = sll ? PredictionMode.SLL : PredictionMode.LL;
            parser.ErrorHandler = sll ? new BailErrorStrategy() : new FramedTokenErrorStrategy();
            parser.RemoveErrorListeners();
            var errors = new List<string>();
            parser.AddErrorListener(new Errors(errors));
            var tree = parser.document();
            if (errors.Count != 0) throw new InvalidOperationException("Syntax errors in " + source.Path + "\n" + string.Join("\n", errors.Take(30)));
            return tree;
        }
        string mode = "SLL";
        ExplicitCallsParser.DocumentContext tree;
        try { tree = Attempt(true); }
        catch (ParseCanceledException) when (!ct.IsCancellationRequested)
        {
            mode = "LL-fallback";
            tree = Attempt(false);
        }
        double parseMs = timer.Elapsed.TotalMilliseconds - lexMs;
        var ast = new ExplicitAstBuilder(source, tokens, ct).Build(tree);
        return new(ast, mode, lexMs, parseMs, timer.Elapsed.TotalMilliseconds - lexMs - parseMs);
    }

    private sealed class CheckedStream(ITokenSource source, CancellationToken ct) : CommonTokenStream(source)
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
}
