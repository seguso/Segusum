using System.Diagnostics;
using System.Text.Json;
using Antlr4.Runtime.Tree;
using Antlr4.Runtime;
using Segusum.Scripting.Antlr.Generated;
using Segusum.Scripting.Antlr;
using Segusum.Scripting.Core;

// Run exclusively on the experimental frontend. Never generate C# game
// code, modify author files, or change the parser used by the extension.
string? Option(string name)
{
    var i = Array.IndexOf(args, name);
    if (i < 0) return null;
    if (i + 1 == args.Length || args[i+1].StartsWith("--", StringComparison.Ordinal))
        throw new ArgumentException("Missing value for " + name);
    return args[i+1];
}

var reportPath = Path.GetFullPath(Option("--report") ?? Path.Combine(Path.GetTempPath(),
    "segusum-antlr-grammar-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + ".json"));
if (args.Contains("--explicit-calls", StringComparer.Ordinal))
    return ExplicitCallProbe.Run(reportPath);
var root = Path.GetFullPath(Option("--root") ??
    new[] { "../Litgir/WebApiLitGir", "../litgir/WebApiLitGir" }
        .FirstOrDefault(Directory.Exists) ?? "../Litgir/WebApiLitGir");
if (args.Contains("--migrate-explicit-calls", StringComparer.Ordinal))
    return await ExplicitCallMigration.RunAsync(root, reportPath, Option("--project"));
if (args.Contains("--explicit-ast", StringComparer.Ordinal))
    return await ExplicitAstBenchmark.RunAsync(root, reportPath, Option("--project"),
        Option("--baseline-root"), Option("--baseline-ref") ?? "1092d818d7dbaa82dd0ae6e4c54fcdbaf6a07976",
        int.Parse(Option("--warm-runs") ?? "7", System.Globalization.CultureInfo.InvariantCulture));
// SLL with LL fallback is the best aggregate result so far.
var mode = Option("--mode") ?? "sll-ll";
var syntaxProfile = args.Contains("--syntax-profile", StringComparer.Ordinal);
// The 8d A/B control is preserved in commit 97e5693c. With the new
// grammar only grouped input is valid; the old flag is a compatibility alias.
if (args.Contains("--grouped-where", StringComparer.Ordinal)) syntaxProfile = true;
if (mode is not ("sll-ll" or "ll")) throw new ArgumentException("--mode must be sll-ll or ll");
var budgetMs = int.Parse(Option("--budget-ms") ?? "8000", System.Globalization.CultureInfo.InvariantCulture);
if (budgetMs < 100 || budgetMs > 120000) throw new ArgumentOutOfRangeException("--budget-ms");
var warmRuns = int.Parse(Option("--warm-runs") ?? "5", System.Globalization.CultureInfo.InvariantCulture);
if (warmRuns < 0 || warmRuns > 20) throw new ArgumentOutOfRangeException("--warm-runs");
// Keep the old 22 s hard deadline by default, including all warm repetitions.
var hardLimitMs = checked((budgetMs * 2 + 6000) * (syntaxProfile ? 3 : 1));
var files = new List<FileResult>();
var failures = new List<string>();
var timer = Stopwatch.StartNew();

FileResult Check(string path, string text)
{
    Console.WriteLine("Parsing " + path);
    var original = new DslSource(path, text);
    var originalParse = DslParser.ParseLegacy(original);
    GroupedWhereExperiment.Verified migration;
    DslSource source;
    try
    {
        if (originalParse.Diagnostics.Count != 0)
            throw new InvalidOperationException("Original source failed legacy parsing.");
        var grouped = GroupedWhereExperiment.Group(original, originalParse.Document);
        source = new DslSource(path, grouped.Text);
        var migrated = DslParser.ParseLegacy(source);
        var comparison = AstComparison.Compare(originalParse.Document, migrated.Document, groupedWhereMigration: true);
        if (migrated.Diagnostics.Count != 0 || !comparison.Equal)
            throw new InvalidOperationException("WHERE migration changed AST: " + JsonSerializer.Serialize(comparison));
        var verified = GroupedWhereExperiment.Group(source, migrated.Document);
        if (verified.Queries != grouped.Queries || verified.Edits.Length != 0)
            throw new InvalidOperationException("WHERE migration incomplete or not idempotent.");
        migration = new(text.Length, grouped.Queries, grouped.AlreadyGrouped, grouped.Edits, comparison);
        if (path == "<fixture:query-migration-branches-and-raw-text>" &&
            (migration.Queries != 3 || migration.AlreadyGrouped != 1 || migration.Edits.Length != 2))
            throw new InvalidOperationException("Expected 3 comprehension queries, 1 already grouped and 2 edits.");
    }
    catch (Exception ex)
    {
        return new FileResult(path, text.Length, originalParse.Document.WorldId,
            originalParse.Document.Declarations.Count, 0, originalParse.Diagnostics.ToArray())
        { Failure = "WHERE migration failed: " + ex, LegacyStatements = CountLegacyStatements(originalParse.Document) };
    }
    // Both timed parsers receive exactly the same transformed source.
    // The transformation and its checks are never timed.
    var legacyTimer = Stopwatch.StartNew();
    var legacy = DslParser.ParseLegacy(source);
    legacyTimer.Stop();
    var legacyDeclarations = legacy.Document.Declarations.Select(d => d.Span.Start).ToArray();
    var result = new FileResult(path, source.Text.Length, legacy.Document.WorldId, legacyDeclarations.Length,
        legacyTimer.Elapsed.TotalMilliseconds, legacy.Diagnostics.ToArray())
    {
        LegacyStatements = CountLegacyStatements(legacy.Document),
        WhereMigration = migration
    };
    var antlrTimer = Stopwatch.StartNew();

    void CheckAntlr(AntlrFrontend.ParseResult p)
    {
        if (p.LexerDiagnostics.Count != 0 || p.SyntaxDiagnostics.Count != 0 ||
            !string.Equals(p.Tree.word()?.GetText(), legacy.Document.WorldId, StringComparison.Ordinal) ||
            !p.Tree.declaration().Select(d => d.Start.StartIndex).SequenceEqual(legacyDeclarations) ||
            CountAntlrStatements(p.Tree) != result.LegacyStatements)
            throw new InvalidOperationException("Warm ANTLR run disagreed with the valid baseline: " + path);
    }
    void CheckLegacy(DslDocument document, IReadOnlyList<DslDiagnostic> diagnostics)
    {
        if (diagnostics.Count != 0 || document.WorldId != legacy.Document.WorldId ||
            !document.Declarations.Select(d => d.Span.Start).SequenceEqual(legacyDeclarations) ||
            CountLegacyStatements(document) != result.LegacyStatements)
            throw new InvalidOperationException("Warm legacy run disagreed with the baseline: " + path);
    }
    TimingSample RunLegacy()
    {
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        var p = DslParser.ParseLegacy(source);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        CheckLegacy(p.Document, p.Diagnostics);
        if (!AstComparison.Compare(legacy.Document, p.Document, 1).Equal)
            throw new InvalidOperationException("Warm legacy AST mismatch: " + path);
        return new TimingSample(elapsed, bytes, null);
    }
    TimingSample RunAntlr(bool? llOnly = null)
    {
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        var p = AntlrFrontend.Parse(source, attemptBudget: TimeSpan.FromMilliseconds(budgetMs),
            llOnly: llOnly ?? (mode == "ll"), profile: false, buildAst: true);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        CheckAntlr(p);
        var ast = p.Ast ?? throw new InvalidOperationException("ANTLR produced no AST");
        var comparison = AstComparison.Compare(legacy.Document, ast, 1);
        if (!comparison.Equal)
            throw new InvalidOperationException("Warm AST mismatch: " + JsonSerializer.Serialize(comparison));
        return new TimingSample(elapsed, bytes, p.LexAndAdaptMs, p.LexerMs, p.AstBuildMs, p.PredictionMode);
    }
    try
    {
        var parsed = AntlrFrontend.Parse(source, attemptBudget: TimeSpan.FromMilliseconds(budgetMs), llOnly: mode == "ll", buildAst: true);
        antlrTimer.Stop();
        result.PredictionMode = parsed.PredictionMode;
        result.LexAndAdaptMs = parsed.LexAndAdaptMs;
        result.LexerMs = parsed.LexerMs;
        result.FramedTokenEquivalence = AntlrFrontend.VerifyFramedTokens(source) == parsed.TokenCount;
        result.Attempts = parsed.Attempts.ToArray();
        var starts = parsed.Tree.declaration().Select(d => d.Start.StartIndex).ToArray();
        result.AntlrMs = antlrTimer.Elapsed.TotalMilliseconds;
        result.TokenCount = parsed.TokenCount;
        result.OriginalTokenCount = parsed.OriginalTokenCount;
        result.RawPayloadCount = parsed.RawPayloadCount;
        result.AntlrStatements = CountAntlrStatements(parsed.Tree);
        result.AntlrDeclarations = starts.Length;
        result.AntlrWorld = parsed.Tree.word()?.GetText();
        result.LexerDiagnostics = parsed.LexerDiagnostics.ToArray();
        result.AntlrDiagnostics = parsed.SyntaxDiagnostics.ToArray();
        result.SameDeclarationOffsets = legacyDeclarations.SequenceEqual(starts);
        result.FirstDifferentDeclaration = Enumerable.Range(0, Math.Max(legacyDeclarations.Length, starts.Length))
            .Where(i => i >= legacyDeclarations.Length || i >= starts.Length || legacyDeclarations[i] != starts[i])
            .Select(i => new DeclarationDifference(i, i < legacyDeclarations.Length ? legacyDeclarations[i] : null,
                i < starts.Length ? starts[i] : null)).FirstOrDefault();
        result.Passed = legacy.Diagnostics.Count == 0 && parsed.LexerDiagnostics.Count == 0 &&
            parsed.SyntaxDiagnostics.Count == 0 && result.SameDeclarationOffsets && result.FramedTokenEquivalence &&
            result.LegacyStatements == result.AntlrStatements &&
            string.Equals(result.AntlrWorld, legacy.Document.WorldId, StringComparison.Ordinal);
        result.AstBuildMs = parsed.AstBuildMs;
        if (parsed.Ast != null)
        {
            result.Ast = AstComparison.Compare(legacy.Document, parsed.Ast);
            result.Passed &= result.Ast.Equal;
            Console.WriteLine($"AST differences={result.Ast.DifferenceCount} spanDifferences={result.Ast.SpanDifferenceCount} visitorMs={result.AstBuildMs:0.0}");
            foreach (var difference in result.Ast.Examples.Take(5))
                Console.WriteLine($"  {difference.Path}: legacy={difference.Legacy} antlr={difference.Antlr}");
        }
        else result.Passed = false;
        // Parse the unmodified fixture directly (not via migration) to
        // prove grouping is required, including a partially grouped WHERE.
        if (path is "<fixture:query-simple>" or "<fixture:query-call>" or
            "<fixture:query-compound>" or "<fixture:query-migration-branches-and-raw-text>")
        {
            var rejected = AntlrFrontend.Parse(original, attemptBudget: TimeSpan.FromMilliseconds(budgetMs),
                llOnly: true, profile: false, buildAst: false);
            result.UngroupedRejected = rejected.SyntaxDiagnostics.Count > 0;
            result.UngroupedDiagnostics = rejected.SyntaxDiagnostics.ToArray();
            if (result.UngroupedRejected != true)
            {
                result.Passed = false;
                result.Failure = "New grammar unexpectedly accepted ungrouped WHERE.";
            }
        }
    }
    catch (Exception ex)
    {
        result.Passed = false;
        result.Failure = ex.ToString();
        result.TimedOut = ex is TimeoutException;
        result.AntlrMs = antlrTimer.Elapsed.TotalMilliseconds;
        Console.Error.WriteLine(result.Failure);
    }
    Console.WriteLine($"{(result.Passed ? "PASS" : "FAIL")} declarations={result.LegacyDeclarations}/{result.AntlrDeclarations} " +
        $"statements={result.LegacyStatements}/{result.AntlrStatements} legacy={result.LegacyMs:0.0}ms antlr={result.AntlrMs:0.0}ms errors={result.LegacyDiagnostics.Length}/{result.AntlrDiagnostics.Length}");
    foreach (var issue in result.AntlrDiagnostics.Take(8))
        Console.WriteLine($"  {issue.Line}:{issue.Column} {issue.Message}");
    // Run timings only for sources that passed the independent profiled
    // correctness check. New lexer, framer, parser and tree on each run;
    // ANTLR's normal static prediction caches and JIT may stay warm.
    if (result.Passed && warmRuns > 0)
    {
        try
        {
            for (int i = 0; i < 2; i++)
            {
                _ = RunLegacy();
                _ = RunAntlr();
            }
            var legacySamples = new List<TimingSample>();
            var antlrSamples = new List<TimingSample>();
            for (int i = 0; i < warmRuns; i++)
            {
                if (i % 2 == 0)
                {
                    legacySamples.Add(RunLegacy());
                    antlrSamples.Add(RunAntlr());
                }
                else
                {
                    antlrSamples.Add(RunAntlr());
                    legacySamples.Add(RunLegacy());
                }
            }
            result.Warm = new WarmComparison(
                legacySamples.ToArray(), antlrSamples.ToArray(),
                Median(legacySamples.Select(x => x.Ms)), Median(antlrSamples.Select(x => x.Ms)),
                Median(legacySamples.Select(x => (double)x.AllocatedBytes)),
                Median(antlrSamples.Select(x => (double)x.AllocatedBytes)),
                Median(antlrSamples.Select(x => x.LexAndAdaptMs!.Value)),
                Median(antlrSamples.Select(x => x.AstBuildMs!.Value)));
            Console.WriteLine($"AST VISITOR median={result.Warm.AntlrAstBuildMedianMs:0.0}ms");
            Console.WriteLine($"WARM PASS runs={warmRuns} legacyMedian={result.Warm.LegacyMedianMs:0.0}ms antlrMedian={result.Warm.AntlrMedianMs:0.0}ms " +
                $"lexAdaptMedian={result.Warm.AntlrLexAndAdaptMedianMs:0.0}ms ratio={result.Warm.AntlrMedianMs / result.Warm.LegacyMedianMs:0.00}x " +
                $"allocBytes={result.Warm.LegacyMedianAllocatedBytes:0}/{result.Warm.AntlrMedianAllocatedBytes:0}");
        }
        catch (Exception ex)
        {
            result.Passed = false;
            result.TimedOut = ex is TimeoutException;
            result.Failure = "Warm comparison failed: " + ex;
            Console.Error.WriteLine(result.Failure);
        }
    }
    // Keep decision instrumentation out of the timings. Both variants run
    // in the same worker, with the full AST and independent strict checks.
    if (result.Passed && syntaxProfile)
    {
        try
        {
            for (int i = 0; i < 2; i++)
            {
                _ = RunAntlr(false);
                _ = RunAntlr(true);
            }
            var sll = new List<TimingSample>();
            var ll = new List<TimingSample>();
            for (int i = 0; i < 5; i++)
            {
                if (i % 2 == 0) { sll.Add(RunAntlr(false)); ll.Add(RunAntlr(true)); }
                else { ll.Add(RunAntlr(true)); sll.Add(RunAntlr(false)); }
            }
            ModeProfile Profile(bool llOnly, List<TimingSample> samples)
            {
                var parsed = AntlrFrontend.Parse(source, attemptBudget: TimeSpan.FromMilliseconds(budgetMs),
                    llOnly: llOnly, profile: true, buildAst: true, detailedProfile: true);
                CheckAntlr(parsed);
                if (parsed.Ast == null || !AstComparison.Compare(legacy.Document, parsed.Ast, 1).Equal)
                    throw new InvalidOperationException("Profiled AST mismatch: " + path);
                return new(llOnly ? "ll" : "sll-ll", parsed.PredictionMode, samples.ToArray(),
                    Median(samples.Select(x => x.Ms)), Median(samples.Select(x => (double)x.AllocatedBytes)),
                    parsed.Attempts.ToArray());
            }
            result.SyntaxProfiles = new[] { Profile(false, sll), Profile(true, ll) };
            Console.WriteLine($"SYNTAX PROFILE SLL/LL={result.SyntaxProfiles[0].MedianMs:0.00}ms LL={result.SyntaxProfiles[1].MedianMs:0.00}ms");
        }
        catch (Exception ex)
        {
            // Preserve the main correctness and performance results.
            result.SyntaxProfileFailure = ex.ToString();
            Console.Error.WriteLine(result.SyntaxProfileFailure);
        }
    }
    return result;
}

static double Median(IEnumerable<double> values)
{
    var a = values.OrderBy(x => x).ToArray();
    return a.Length % 2 == 0 ? (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2 : a[a.Length / 2];
}

// The parent launches one child per source. A cancellation check cannot
// guarantee escape from a very expensive internal ATN closure; a hard
// subprocess deadline guarantees that later files and the report survive.
if (Option("--worker") is { } workerInput)
{
    var workerName = Option("--name") ?? workerInput;
    var workerResult = Option("--worker-result") ?? throw new ArgumentException("Missing worker result path");
    var result = Check(workerName, File.ReadAllText(workerInput));
    File.WriteAllText(workerResult, JsonSerializer.Serialize(result));
    return result.Passed ? 0 : 1;
}

FileResult CheckIsolated(string path, string content)
{
    Console.WriteLine("=== " + path + " ===");
    string temp = Path.Combine(Path.GetTempPath(), "segusum-antlr-worker-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(temp);
    var log = new List<string>();
    var gate = new object();
    var workerTimer = Stopwatch.StartNew();
    FileResult Failed(string failure, bool timedOut)
    {
        // Obtain the baseline even when the child was forcibly stopped.
        var baselineTimer = Stopwatch.StartNew();
        var baseline = DslParser.ParseLegacy(new DslSource(path, content));
        return new FileResult(path, content.Length, baseline.Document.WorldId,
            baseline.Document.Declarations.Count, baselineTimer.Elapsed.TotalMilliseconds, baseline.Diagnostics.ToArray())
        {
            Failure = failure, TimedOut = timedOut, AntlrMs = workerTimer.Elapsed.TotalMilliseconds,
            LegacyStatements = CountLegacyStatements(baseline.Document)
        };
    }
    try
    {
        var input = Path.Combine(temp, "source.seg");
        var output = Path.Combine(temp, "result.json");
        File.WriteAllText(input, content);
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true
        };
        // No optional legacy profiling output during timed runs. This does
        // not alter the user's environment or the legacy internal counters.
        psi.Environment.Remove("SEGUSUM_DSL_PROFILE");
        foreach (var arg in new[] { typeof(AntlrFrontend).Assembly.Location, "--worker", input,
            "--name", path, "--worker-result", output, "--mode", mode, "--budget-ms", budgetMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--warm-runs", warmRuns.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            psi.ArgumentList.Add(arg);
        if (syntaxProfile) psi.ArgumentList.Add("--syntax-profile");
        using var child = new Process { StartInfo = psi };
        void Log(string? line)
        {
            if (line == null) return;
            lock (gate) log.Add(line);
            Console.WriteLine(line);
        }
        child.OutputDataReceived += (_, e) => Log(e.Data);
        child.ErrorDataReceived += (_, e) => Log(e.Data);
        if (!child.Start()) throw new InvalidOperationException("Could not start parser worker");
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        FileResult result;
        if (!child.WaitForExit(hardLimitMs))
        {
            Console.WriteLine($"TIMEOUT: hard worker deadline {hardLimitMs} ms reached");
            try { child.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (child.HasExited) { }
            child.WaitForExit();
            result = Failed($"Worker exceeded hard deadline {hardLimitMs} ms; inspect workerLog for the last decision.", true);
        }
        else
        {
            // Drain the asynchronously captured output after the process exit.
            child.WaitForExit();
            result = File.Exists(output)
                ? JsonSerializer.Deserialize<FileResult>(File.ReadAllText(output)) ?? Failed("Empty worker result", false)
                : Failed("Worker exited without a result: exitCode=" + child.ExitCode, false);
        }
        result.WorkerElapsedMs = workerTimer.Elapsed.TotalMilliseconds;
        lock (gate) result.WorkerLog = log.ToArray();
        return result;
    }
    finally { Directory.Delete(temp, recursive: true); }
}

try
{
    // Characterization fixtures use the existing grammar; they are not
    // proposals to change the language. All are expected to parse cleanly
    // through both frontends. AST equivalence is deliberately not asserted.
    var fixtures = new Dictionary<string, string>
    {
        ["calls-and-precedence"] = """
            world game
            def example ret bool:
                var a = foo (bar x) y
                var b = foo bar x y
                var c = foo flag: true value: (bar x)
                ret not a == b
                    and c
            end
            """,
        ["nested-cycle-chain"] = """
            world game
            def example:
                var cyc = new-cycle
                add cyc a once
                    when it.notSeenRecently 10
                    nar: Primo.
                add cyc b important forever
                    when true
                    if false:
                        nar: No.
                    else:
                        speaker: Sì!
                    end
                end
                next cyc
            end
            """,
        ["handler-clauses-and-raw-text"] = """
            world game
            combine a with b:
                phrase "Combina"
                exp "Spiegazione"
                possible-when true
                speaker: Ecco: una frase; con (parentesi) e "virgolette".
                speaker: Ciao! insta: aspect
                nar: Il testo contiene end, if e var; non sono istruzioni.
                nar-img "image.png" size Large show-in-text: Ecco l'immagine.
            end
            """,
        ["logical-line-framing"] = """
            world game

            def example ret bool:
                var a = true

                // comment between continued condition lines
                    and false
                var b = [
                    a,
                    true
                ]
                if a
                    or false:
                    speaker: end; if, add (test): [raw text]!
                else:
                    nar: Another line with unmatched ( and semicolons;
                end
                ret a
            end
            """,
        ["explicit-cycle-boundaries"] = """
            world game
            def example:
                var cyc = new-cycle
                add cyc a
                    nar: Uno.
                end
                add cyc b
                    when true
                    nar: Due.
                add cyc c
                    nar: Tre.
                end
                next cyc
                ret
            end
            """,
        ["named-argument-versus-block-colon"] = """
            world game
            def example:
                if objectiveIsCurrent someObjective:
                    helper flag: true
                elif actor.isIn room:
                    helper other flag: false
                else:
                    for item in objectsFor actor:
                        if test flag: true:
                            nar: Unambiguous.
                        end
                    end
                end
            end
            """,
        ["ast-spans-and-values"] = """
            world game
            state counter: int = 0
            var cycle = new-cycle
            add cycle hello once
                when true
                nar:   Hello there. // comment
                speaker:   "hello" insta: (getAspect actor)
            end
            def example things: List<LogicObj> ret bool:
                var a: int = 1 + 2 * 3
                a++
                actor.flag = true
                actor.action flag: false
                for item in things:
                    item.use
                end
                ret not (a == 2) or false
            end
            next cycle
            """,
        ["query-and-types"] = """
            world game
            def example things: List<LogicObj> flag: bool ret bool:
                var selected = [from things x where x.isHere select x]
                var values: List<LogicObj> = [a, b]
                var test = exists [from things x where x.isHere]
                ret if flag then test else false
            end
            """
    };
    {
        // Original fixtures also exercise the migration. Ungrouped cases
        // must independently be rejected by the new grammar (see Check).
        foreach (var (name, expression) in new[]
        {
            ("query-simple", "[from things x where x.isHere select x]"),
            ("query-simple-grouped", "[from things x where (x.isHere) select x]"),
            ("query-call", "[from things x where actor.hasObject x select x]"),
            ("query-call-grouped", "[from things x where (actor.hasObject x) select x]"),
            ("query-compound", "[from things x where x.isHere and actor.hasObject x select x]"),
            ("query-compound-grouped", "[from things x where (x.isHere and actor.hasObject x) select x]")
        })
            fixtures[name] = "world game\ndef example things: List<LogicObj>:\n    var result = " + expression + "\nend\n";
    }
    fixtures["query-migration-branches-and-raw-text"] = """
            world game
            def example things: List<LogicObj>:
                if true:
                    var selected = [from things x where (x.isHere) and actor.hasObject x select x]
                    var already = [from things x where (x.isHere) select x]
                    var check = exists [from things x where actor.hasObject x]
                    speaker: [from things x where fake select x]
                else:
                    var other = [from things x where actor.hasObject x select x]
                end
            end
            """;
    fixtures["query-selector-and-exists"] = """
        world game
        def example things: List<LogicObj>:
            var selected = [from things x where (actor.hasObject x) select helper x]
            var nested = [from things x where (exists [from things y where actor.hasObject y]) select x]
            var check = exists [from things x where actor.hasObject x]
            var contextual = helper select
        end
        """;
    foreach (var fixture in fixtures)
        files.Add(CheckIsolated("<fixture:" + fixture.Key + ">", fixture.Value));

    if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Litgir project directory not found: " + root);
    var paths = Directory.EnumerateFiles(root, "*.seg", SearchOption.AllDirectories)
        .Where(p => !Path.GetRelativePath(root, p).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => new[] { "bin", "obj", ".git", "node_modules" }.Contains(part, StringComparer.OrdinalIgnoreCase)))
        .OrderBy(p => p, StringComparer.Ordinal).ToArray();
    if (paths.Length == 0) throw new InvalidOperationException("No .seg sources in " + root);
    var fileFilter = Option("--file");
    if (fileFilter != null)
    {
        paths = paths.Where(path => string.Equals(Path.GetFileName(path), fileFilter, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (paths.Length == 0) throw new InvalidOperationException("No matching .seg file: " + fileFilter);
    }
    foreach (var path in paths)
        files.Add(CheckIsolated(path, File.ReadAllText(path)));
}
catch (Exception ex)
{
    failures.Add(ex.ToString());
    Console.Error.WriteLine(ex);
}
var passed = files.Any(x => !x.Path.StartsWith("<fixture:", StringComparison.Ordinal)) &&
    files.All(x => x.Passed) && failures.Count == 0;
var realFiles = files.Where(x => !x.Path.StartsWith("<fixture:", StringComparison.Ordinal)).ToArray();
var warmRealFiles = realFiles.Where(x => x.Passed && x.Warm != null && x.Ast?.Equal == true).ToArray();
bool warmComplete = warmRuns > 0 && realFiles.Length > 0 &&
    warmRealFiles.Length == realFiles.Length && failures.Count == 0;
var profileFiles = realFiles.Where(x => x.SyntaxProfiles.Length == 2).ToArray();
var profileComplete = syntaxProfile && files.Count > 0 && realFiles.Length > 0 &&
    files.All(x => x.Passed && x.SyntaxProfiles.Length == 2) && failures.Count == 0;
var rankedDecisions = new[] { "sll-ll", "ll" }.Select(requestedMode => new
{
    requestedMode,
    measuredFiles = profileFiles.Length,
    sumOfMediansMs = profileFiles.Sum(f => f.SyntaxProfiles.Single(m => m.RequestedMode == requestedMode).MedianMs),
    decisions = profileFiles.SelectMany(f => f.SyntaxProfiles.Single(m => m.RequestedMode == requestedMode).Attempts)
        .SelectMany(a => a.HotDecisions.Select(d => new { a.Mode, Decision = d }))
        .GroupBy(x => new { x.Mode, x.Decision.Decision, x.Decision.Rule })
        .Select(g => new
        {
            attemptMode = g.Key.Mode, decision = g.Key.Decision, rule = g.Key.Rule,
            calls = g.Sum(x => x.Decision.Calls), totalMs = g.Sum(x => x.Decision.TotalMs),
            meanMs = g.Sum(x => x.Decision.TotalMs) / g.Sum(x => x.Decision.Calls),
            maxMs = g.Max(x => x.Decision.MaxMs),
            fullContextAttempts = g.Sum(x => x.Decision.FullContextAttempts),
            ambiguities = g.Sum(x => x.Decision.Ambiguities),
            contextSensitivities = g.Sum(x => x.Decision.ContextSensitivities)
        }).OrderByDescending(d => d.totalMs).ToArray()
}).ToArray();
var migratedFiles = realFiles.Where(f => f.WhereMigration != null).ToArray();
var report = new
{
    root, segusumCommit = Git(Environment.CurrentDirectory), litgirCommit = Git(root),
    phase = "tranche-8e-required-grouped-where", mode, budgetMs, hardLimitMs, warmRuns,
    syntaxProfile = syntaxProfile ? new
    {
        complete = profileComplete, measuredRealFiles = profileFiles.Length,
        unprofiledRunsPerMode = 5, profiledRunsPerMode = 1,
        note = "Decision timings are instrumented diagnostic samples, not end-to-end benchmark timings. LL full-context events differ from whole-file SLL bail/fallback.",
        rankedDecisions
    } : null,
    groupedWhereMigration = new
    {
        complete = migratedFiles.Length == realFiles.Length && realFiles.Length > 0 && passed,
        measuredRealFiles = migratedFiles.Length,
        queries = migratedFiles.Sum(f => f.WhereMigration!.Queries),
        alreadyGrouped = migratedFiles.Sum(f => f.WhereMigration!.AlreadyGrouped),
        edits = migratedFiles.Sum(f => f.WhereMigration!.Edits.Length),
        ungroupedRejectionTests = files.Count(f => f.UngroupedRejected == true),
        note = "Insertion-only migration in memory; both parsers benchmark identical grouped source."
    },
    isolatedColdWorkers = true, warmRepeatsInSameWorker = true, antlrWarmPredictionProfiling = false,
    warmupRunsPerParser = 2, antlrBuildsAst = true, legacyBuildsAst = true,
    strictAstComparison = true,
    totalMs = timer.Elapsed.TotalMilliseconds,
    warmCorpus = new
    {
        complete = warmComplete,
        realFiles = realFiles.Length,
        measuredFiles = warmRealFiles.Length,
        // A sum of per-file medians, not a single corpus parse latency.
        legacySumOfMediansMs = warmComplete ? (double?)warmRealFiles.Sum(x => x.Warm!.LegacyMedianMs) : null,
        antlrSumOfMediansMs = warmComplete ? (double?)warmRealFiles.Sum(x => x.Warm!.AntlrMedianMs) : null,
        antlrLexAndAdaptSumOfMediansMs = warmComplete ? (double?)warmRealFiles.Sum(x => x.Warm!.AntlrLexAndAdaptMedianMs) : null,
        antlrAstBuildSumOfMediansMs = warmComplete ? (double?)warmRealFiles.Sum(x => x.Warm!.AntlrAstBuildMedianMs) : null,
        antlrFallbackRuns = warmRealFiles.Sum(f => f.Warm!.AntlrSamples.Count(s => s.PredictionMode == "LL-fallback")),
        antlrAllocationBytes = warmComplete ? (double?)warmRealFiles.Sum(x => x.Warm!.AntlrMedianAllocatedBytes) : null,
        legacyAllocationBytes = warmComplete ? (double?)warmRealFiles.Sum(x => x.Warm!.LegacyMedianAllocatedBytes) : null,
        ratio = warmComplete ? (double?)(warmRealFiles.Sum(x => x.Warm!.AntlrMedianMs) /
            warmRealFiles.Sum(x => x.Warm!.LegacyMedianMs)) : null
    },
    files, failures, passed,
    summary = new { checkedFiles = files.Count, passedFiles = files.Count(x => x.Passed),
        failedFiles = files.Count(x => !x.Passed), legacyDeclarations = files.Sum(x => x.LegacyDeclarations),
        antlrDeclarations = files.Sum(x => x.AntlrDeclarations),
        legacyStatements = files.Sum(x => x.LegacyStatements), antlrStatements = files.Sum(x => x.AntlrStatements),
        astEquivalentFiles = files.Count(x => x.Ast?.Equal == true),
        astDifferenceCount = files.Sum(x => x.Ast?.DifferenceCount ?? 0),
        astSpanDifferenceCount = files.Sum(x => x.Ast?.SpanDifferenceCount ?? 0),
        legacyMs = files.Sum(x => x.LegacyMs),
        antlrMs = files.Sum(x => x.AntlrMs) }
};
File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
}));
if (warmComplete)
    Console.WriteLine($"WARM CORPUS: sum of per-file medians legacy={warmRealFiles.Sum(x => x.Warm!.LegacyMedianMs):0.0}ms antlr={warmRealFiles.Sum(x => x.Warm!.AntlrMedianMs):0.0}ms");
else if (warmRuns > 0)
    Console.WriteLine($"WARM CORPUS incomplete: {warmRealFiles.Length}/{realFiles.Length} valid measured files");
Console.WriteLine($"ANTLR grammar smoke: {(passed ? "PASS" : "FAIL")} ({files.Count(x => x.Passed)}/{files.Count})");
Console.WriteLine("ANTLR grammar report: " + reportPath);
return passed && (!syntaxProfile || profileComplete) ? 0 : 1;

static int CountLegacyStatements(DslDocument doc)
{
    static int Body(IReadOnlyList<DslStatement> statements) => statements.Sum(statement => 1 + (statement switch
    {
        IfStatement i => i.Branches.Sum(branch => Body(branch.Body)) + (i.ElseBody == null ? 0 : Body(i.ElseBody)),
        ForStatement f => Body(f.Body),
        AddCycleElementStatement a => Body(a.Body),
        NamedCutsceneStatement n => Body(n.Body),
        _ => 0
    }));
    return doc.Declarations.Sum(d => d switch
    {
        FunctionDeclaration f => Body(f.Body),
        HandlerDeclaration h => Body(h.Body),
        BeforeRoomChangeDeclaration b => Body(b.Body),
        AfterActionExecutedDeclaration a => Body(a.Body),
        BeforeActionExecutedDeclaration b => Body(b.Body),
        StartGameDeclaration s => Body(s.Body),
        CycleElementDeclaration c => Body(c.Body),
        _ => 0
    });
}

static int CountAntlrStatements(IParseTree tree) => AntlrStatementOffsets(tree).Length;

static int[] AntlrStatementOffsets(IParseTree tree)
{
    var offsets = new List<int>();
    var pending = new Stack<IParseTree>();
    pending.Push(tree);
    while (pending.Count != 0)
    {
        var node = pending.Pop();
        if (node is ParserRuleContext context && AntlrFrontend.IsCountedStatement(context))
            offsets.Add(context.Start.StartIndex);
        for (int i = node.ChildCount - 1; i >= 0; i--) pending.Push(node.GetChild(i));
    }
    return offsets.ToArray();
}

static string? Git(string cwd)
{
    if (!Directory.Exists(cwd)) return null;
    try
    {
        using var p = Process.Start(new ProcessStartInfo("git", "rev-parse HEAD")
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        });
        if (p == null) return null;
        var text = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return p.ExitCode == 0 ? text.Trim() : null;
    }
    catch { return null; }
}

sealed record TimingSample(double Ms, long AllocatedBytes, double? LexAndAdaptMs, double? LexerMs = null, double? AstBuildMs = null, string? PredictionMode = null);
sealed record WarmComparison(TimingSample[] LegacySamples, TimingSample[] AntlrSamples,
    double LegacyMedianMs, double AntlrMedianMs, double LegacyMedianAllocatedBytes,
    double AntlrMedianAllocatedBytes, double AntlrLexAndAdaptMedianMs, double AntlrAstBuildMedianMs);
sealed record ModeProfile(string RequestedMode, string ActualMode, TimingSample[] Samples,
    double MedianMs, double MedianAllocatedBytes, AntlrFrontend.AttemptMetrics[] Attempts);
sealed record DeclarationDifference(int Index, int? LegacyOffset, int? AntlrOffset);
sealed record FileResult(string Path, int Characters, string? LegacyWorld, int LegacyDeclarations,
    double LegacyMs, DslDiagnostic[] LegacyDiagnostics)
{
    public string? AntlrWorld { get; set; }
    public int AntlrDeclarations { get; set; }
    public double AntlrMs { get; set; }
    public int TokenCount { get; set; }
    public int OriginalTokenCount { get; set; }
    public int RawPayloadCount { get; set; }
    public int LegacyStatements { get; set; }
    public int AntlrStatements { get; set; }
    public DslDiagnostic[] LexerDiagnostics { get; set; } = Array.Empty<DslDiagnostic>();
    public AntlrFrontend.SyntaxIssue[] AntlrDiagnostics { get; set; } = Array.Empty<AntlrFrontend.SyntaxIssue>();
    public bool SameDeclarationOffsets { get; set; }
    public DeclarationDifference? FirstDifferentDeclaration { get; set; }
    public string? Failure { get; set; }
    public bool Passed { get; set; }
    public bool TimedOut { get; set; }
    public WarmComparison? Warm { get; set; }
    public AstComparison.Result? Ast { get; set; }
    public double AstBuildMs { get; set; }
    public string? PredictionMode { get; set; }
    public double LexAndAdaptMs { get; set; }
    public double LexerMs { get; set; }
    public bool FramedTokenEquivalence { get; set; }
    public double WorkerElapsedMs { get; set; }
    public AntlrFrontend.AttemptMetrics[] Attempts { get; set; } = Array.Empty<AntlrFrontend.AttemptMetrics>();
    public string[] WorkerLog { get; set; } = Array.Empty<string>();
    public ModeProfile[] SyntaxProfiles { get; set; } = Array.Empty<ModeProfile>();
    public string? SyntaxProfileFailure { get; set; }
    public GroupedWhereExperiment.Verified? WhereMigration { get; set; }
    public bool? UngroupedRejected { get; set; }
    public AntlrFrontend.SyntaxIssue[] UngroupedDiagnostics { get; set; } = Array.Empty<AntlrFrontend.SyntaxIssue>();
}
