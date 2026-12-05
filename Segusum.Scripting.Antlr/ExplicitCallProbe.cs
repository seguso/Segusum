using System.Diagnostics;
using System.Text.Json;
using Antlr4.Runtime;
using Antlr4.Runtime.Atn;
using Antlr4.Runtime.Tree;
using Segusum.Scripting.Antlr.Generated;
using Segusum.Scripting.Core;

namespace Segusum.Scripting.Antlr;

// Syntax characterization only: AST and semantic migration are separate.
internal static class ExplicitCallProbe
{
    private sealed record Fixture(string Name, string Source, bool Valid, string[] Calls);
    private sealed record Outcome(string Name, bool ExpectedValid, bool Accepted,
        string[] ExpectedCalls, string[] ActualCalls, string[] Diagnostics, double ParseMs, bool Passed,
        string? Exception = null);
    private sealed class Errors(List<string> messages) : BaseErrorListener
    {
        public override void SyntaxError(TextWriter output, IRecognizer recognizer, IToken offendingSymbol,
            int line, int charPositionInLine, string msg, RecognitionException e) =>
            messages.Add($"{line}:{charPositionInLine + 1} {msg}");
    }
    private static Fixture Example(string name, string body, bool valid, params string[] calls) =>
        new(name, "world game\ndef example:\n" +
            string.Join("\n", body.Split('\n').Select(l => "    " + l)) + "\nend\n", valid, calls);

    public static int Run(string reportPath)
    {
        var fixtures = new[]
        {
            Example("nested", "f x y (g z)", true, "f", "g"),
            Example("parenthesized-root-optional", "(f x y (g z))", true, "f", "g"),
            Example("root-two-arguments", "changeRoom f r", true, "changeRoom"),
            Example("root-nested-call", "changeRoom (f r)", true, "changeRoom", "f"),
            Example("root-nested-zero", "changeRoom (f)", true, "changeRoom", "f"),
            Example("nested-receiver", "var a = ((getActor).hasObject x)", true, "(getActor).hasObject", "getActor"),
            Example("zero-and-property", "var a = (getCurrentRoom)\nvar b = actor.name\nvar c = (actor.getCurrentRoom)", true,
                "getCurrentRoom", "actor.getCurrentRoom"),
            Example("zero-statement", "refresh ()", true, "refresh"),
            Example("zero-member-statement", "actor.refresh ()", true, "actor.refresh"),
            Example("parenthesized-zero-root-optional", "(refresh)", true, "refresh"),
            Example("root-member", "actor.hasObject x", true, "actor.hasObject"),
            Example("named", "var a = (f flag=true value=(g z))\nf flag=false", true, "f", "g", "f"),
            Example("root-named-and-nested", "f flag=true value=(g z)", true, "f", "g"),
            Example("assignment", "x = (f flag=true)\nactor.flag = false\nx += 1", true, "f"),
            Example("arithmetic-grouping", "var a = (x + y) * 2\nvar b = (f (x + y))", true, "f"),
            Example("boolean", "if ((f x) and not (actor.hasObject y)):\n    changeRoom nextRoom\nend", true,
                "f", "actor.hasObject", "changeRoom"),
            Example("query-property", "var a = [from things x where (x.isHere) select x]", true),
            Example("query-call", "var a = [from things x where ((actor.hasObject x)) select (f x)]", true,
                "actor.hasObject", "f"),
            Example("query-zero", "var a = [from things x where ((x.isHere)) select x]", true, "x.isHere"),
            Example("exists", "var a = exists [from things x where (actor.hasObject x)]", true, "actor.hasObject"),
            Example("raw-dialogue", "speaker: (foo x) named=value [from things x where a select b]", true),
            Example("domain-operator", "var a = eventId was-seen-at-least-once", true),
            Example("assignment-root-call", "var a = f x", true, "f"),
            Example("assignment-root-member-call", "var a = actor.hasObject x", true, "actor.hasObject"),
            Example("assignment-root-nested", "var a = f (g x) y", true, "f", "g"),
            Example("assignment-root-zero", "var a = getRoom ()", true, "getRoom"),
            Example("assignment-root-property", "var a = actor.name\nvar b = getRoom", true),
            Example("assignment-existing", "r = getRoom x\nactor.room = getRoom ()", true, "getRoom", "getRoom"),
            Example("assignment-call-receiver", "(curCutScene).canBeSkipped = true", true, "curCutScene"),
            Example("assignment-nested-receiver", "((getActor).getScene).canBeSkipped = (f)", true, "(getActor).getScene", "getActor", "f"),
            Example("assignment-member-chain", "actor.scene.canBeSkipped = true", true),
            Example("zero-call-chain", "var a = (e.chosenText.Trim).ToLower ()", true, "(e.chosenText.Trim).ToLower", "e.chosenText.Trim"),
            Example("assignment-named", "var a = f flag=true value=(g x)", true, "f", "g"),
            Example("assignment-arithmetic", "var a = x + y\nvar b = (f y) + 10", true, "f"),
            Example("assignment-not", "var a = not (f x)", true, "f"),
            Example("assignment-bare-call-in-arithmetic", "var a = f y + 10", false),
            Example("assignment-bare-call-in-not", "var a = not f x", false),
            Example("return-call", "ret (getRoom x)", true, "getRoom"),
            Example("return-simple", "ret true\nret x\nret", true),
            Example("return-grouped-arithmetic", "ret (a + b)", true),
            Example("return-bare-call", "ret getRoom x", false),
            Example("return-bare-arithmetic", "ret a + b", false),
            Example("if-simple", "if actor.isVisible:\n    ret true\nend", true),
            Example("if-call", "if (objectiveIsCurrent obj):\n    ret true\nend", true, "objectiveIsCurrent"),
            Example("if-bare-call", "if objectiveIsCurrent obj:\n    ret true\nend", false),
            Example("if-grouped-not", "if (not (f x)):\n    ret true\nend", true, "f"),
            Example("if-bare-not", "if not (f x):\n    ret true\nend", false),
            Example("if-bare-compound", "if (f x) and (g y):\n    ret true\nend", false),
            Example("when-simple", "when ready", true),
            Example("when-call", "when (it.notSeenRecently 15)", true, "it.notSeenRecently"),
            Example("when-bare-call", "when it.notSeenRecently 15", false),
            Example("when-compound", "when ((f x) and (g y))", true, "f", "g"),
            Example("when-bare-compound", "when (f x) and (g y)", false),
            Example("call-grouped-not-argument", "f (not (g x))", true, "f", "g"),
            Example("call-bare-not-argument", "f not (g x)", false),
            Example("named-compound-argument", "f flag=(x and y)", true, "f"),
            Example("named-bare-compound-argument", "f flag=x and y", false),
            Example("query-single-grouped-call", "var a = [from things x where (actor.hasObject x) select x]", true, "actor.hasObject"),
            Example("root-statement-call", "f x", true, "f"),
            Example("root-zero-with-extra-argument", "f () x", false),
            Example("nested-empty-argument-list", "var a = (f ())", false),
            Example("root-old-named-colon", "f x flag: true", false),
            Example("old-zero-statement", "refresh", false),
            Example("old-member-statement", "actor.refresh", false),
            Example("old-named-colon", "(f flag: true)", false),
            Example("old-query", "var a = [from things x where x.isHere select x]", false),
            Example("partial-query", "var a = [from things x where (x.isHere) and true select x]", false),
            Example("csharp-call", "var a = f(x, y)", false)
        };
        // Same lexer token ordering in both generated grammars is required.
        for (int type = 1; type <= SegGrammarParser.OTHER; type++)
            if (SegGrammarParser.DefaultVocabulary.GetSymbolicName(type) !=
                ExplicitCallsParser.DefaultVocabulary.GetSymbolicName(type))
                throw new InvalidOperationException("Explicit grammar token vocabulary differs at " + type);
        var results = new List<Outcome>();
        foreach (var fixture in fixtures)
        {
            var source = new DslSource("<fixture:" + fixture.Name + ">", fixture.Source);
            var lexerDiagnostics = new List<DslDiagnostic>();
            var tokens = DslLexer.Lex(source, lexerDiagnostics);
            var framed = LogicalTokenFramer.Frame(source, tokens, null, CancellationToken.None, false);
            var diagnostics = lexerDiagnostics.Select(d => d.Message).ToList();
            var stream = new CommonTokenStream(new ListTokenSource(framed, source.Path));
            var parser = new ExplicitCallsParser(stream);
            parser.ErrorHandler = new FramedTokenErrorStrategy();
            parser.Interpreter.PredictionMode = PredictionMode.LL;
            parser.RemoveErrorListeners();
            parser.AddErrorListener(new Errors(diagnostics));
            var started = Stopwatch.GetTimestamp();
            var calls = new List<string>();
            string? exception = null;
            try
            {
                var tree = parser.document();
                void Walk(IParseTree node)
                {
                    if (node is ExplicitCallsParser.InvocationContext invocation)
                        calls.Add(invocation.callTarget()?.GetText() ?? "");
                    else if (node is ExplicitCallsParser.RootInvocationContext root)
                        calls.Add(root.rootCallTarget()?.GetText() ?? "");
                    else if (node is ExplicitCallsParser.ValueInvocationContext value)
                        calls.Add(value.callTarget()?.GetText() ?? "");
                    for (int i = 0; i < node.ChildCount; i++) Walk(node.GetChild(i));
                }
                Walk(tree);
            }
            catch (Exception ex)
            {
                // Unexpected implementation errors must never count as a
                // successful rejection, but the remaining tests must run.
                exception = ex.ToString();
                Console.WriteLine(exception);
            }
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            bool accepted = exception == null && diagnostics.Count == 0;
            bool passed = exception == null && accepted == fixture.Valid &&
                (!accepted || fixture.Calls.SequenceEqual(calls));
            results.Add(new(fixture.Name, fixture.Valid, accepted, fixture.Calls, calls.ToArray(),
                diagnostics.ToArray(), elapsed, passed, exception));
            Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {fixture.Name}: {string.Join(", ", calls)}");
            if (!passed) foreach (var diagnostic in diagnostics) Console.WriteLine(diagnostic);
        }
        bool success = results.All(r => r.Passed);
        File.WriteAllText(reportPath, JsonSerializer.Serialize(new
        {
            phase = "tranche-8f3-root-expression-and-arguments",
            syntaxOnly = true, passed = success, total = results.Count, failures = results.Count(r => !r.Passed),
            files = results
        }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Console.WriteLine("Explicit call syntax report: " + reportPath);
        return success ? 0 : 1;
    }
}
