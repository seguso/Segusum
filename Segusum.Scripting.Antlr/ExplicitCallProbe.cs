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
        string[] ExpectedCalls, string[] ActualCalls, string[] Diagnostics, double ParseMs, bool Passed);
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
            Example("nested", "(f x y (g z))", true, "f", "g"),
            Example("nested-receiver", "var a = ((getActor).hasObject x)", true, "(getActor).hasObject", "getActor"),
            Example("zero-and-property", "var a = (getCurrentRoom)\nvar b = actor.name\nvar c = (actor.getCurrentRoom)", true,
                "getCurrentRoom", "actor.getCurrentRoom"),
            Example("zero-statement", "(refresh)", true, "refresh"),
            Example("zero-member-statement", "(actor.refresh)", true, "actor.refresh"),
            Example("named", "var a = (f flag=true value=(g z))\n(f flag=false)", true, "f", "g", "f"),
            Example("assignment", "x = (f flag=true)\nactor.flag = false\nx += 1", true, "f"),
            Example("arithmetic-grouping", "var a = (x + y) * 2\nvar b = (f (x + y))", true, "f"),
            Example("boolean", "if (f x) and not (actor.hasObject y):\n    (changeRoom nextRoom)\nend", true,
                "f", "actor.hasObject", "changeRoom"),
            Example("query-property", "var a = [from things x where (x.isHere) select x]", true),
            Example("query-call", "var a = [from things x where ((actor.hasObject x)) select (f x)]", true,
                "actor.hasObject", "f"),
            Example("query-zero", "var a = [from things x where ((x.isHere)) select x]", true, "x.isHere"),
            Example("exists", "var a = exists [from things x where (actor.hasObject x)]", true, "actor.hasObject"),
            Example("raw-dialogue", "olivia: (foo x) named=value [from things x where a select b]", true),
            Example("domain-operator", "var a = eventId was-seen-at-least-once", true),
            Example("old-bare-call", "var a = f x", false),
            Example("old-bare-member-call", "var a = actor.hasObject x", false),
            Example("old-statement-call", "f x", false),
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
            parser.Interpreter.PredictionMode = PredictionMode.LL;
            parser.RemoveErrorListeners();
            parser.AddErrorListener(new Errors(diagnostics));
            var started = Stopwatch.GetTimestamp();
            var tree = parser.document();
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var calls = new List<string>();
            void Walk(IParseTree node)
            {
                if (node is ExplicitCallsParser.InvocationContext invocation)
                    calls.Add(invocation.callTarget()?.GetText() ?? "");
                for (int i = 0; i < node.ChildCount; i++) Walk(node.GetChild(i));
            }
            Walk(tree);
            bool accepted = diagnostics.Count == 0;
            bool passed = accepted == fixture.Valid && (!accepted || fixture.Calls.SequenceEqual(calls));
            results.Add(new(fixture.Name, fixture.Valid, accepted, fixture.Calls, calls.ToArray(),
                diagnostics.ToArray(), elapsed, passed));
            Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {fixture.Name}: {string.Join(", ", calls)}");
            if (!passed) foreach (var diagnostic in diagnostics) Console.WriteLine(diagnostic);
        }
        bool success = results.All(r => r.Passed);
        File.WriteAllText(reportPath, JsonSerializer.Serialize(new
        {
            phase = "tranche-8f-explicit-call-syntax-probe",
            syntaxOnly = true, passed = success, total = results.Count, failures = results.Count(r => !r.Passed),
            files = results
        }, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Console.WriteLine("Explicit call syntax report: " + reportPath);
        return success ? 0 : 1;
    }
}
