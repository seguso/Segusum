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
var root = Path.GetFullPath(Option("--root") ??
    new[] { "../Litgir/WebApiLitGir", "../litgir/WebApiLitGir" }
        .FirstOrDefault(Directory.Exists) ?? "../Litgir/WebApiLitGir");
// SLL with LL fallback is the best aggregate result so far.
var mode = Option("--mode") ?? "sll-ll";
if (mode is not ("sll-ll" or "ll")) throw new ArgumentException("--mode must be sll-ll or ll");
var budgetMs = int.Parse(Option("--budget-ms") ?? "8000", System.Globalization.CultureInfo.InvariantCulture);
if (budgetMs < 100 || budgetMs > 120000) throw new ArgumentOutOfRangeException("--budget-ms");
var warmRuns = int.Parse(Option("--warm-runs") ?? "5", System.Globalization.CultureInfo.InvariantCulture);
if (warmRuns < 0 || warmRuns > 20) throw new ArgumentOutOfRangeException("--warm-runs");
// Keep the old 22 s hard deadline by default, including all warm repetitions.
var hardLimitMs = checked(budgetMs * 2 + 6000);
var files = new List<FileResult>();
var failures = new List<string>();
var timer = Stopwatch.StartNew();

FileResult Check(string path, string text)
{
    Console.WriteLine("Parsing " + path);
    var source = new DslSource(path, text);
    var legacyTimer = Stopwatch.StartNew();
    var legacy = DslParser.Parse(source);
    legacyTimer.Stop();
    var legacyDeclarations = legacy.Document.Declarations.Select(d => d.Span.Start).ToArray();
    var result = new FileResult(path, text.Length, legacy.Document.WorldId, legacyDeclarations.Length,
        legacyTimer.Elapsed.TotalMilliseconds, legacy.Diagnostics.ToArray())
    {
        LegacyStatements = CountLegacyStatements(legacy.Document)
    };
    var antlrTimer = Stopwatch.StartNew();
    int[] treeStatementOffsets = Array.Empty<int>();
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
        var p = DslParser.Parse(source);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        CheckLegacy(p.Document, p.Diagnostics);
        return new TimingSample(elapsed, bytes, null);
    }
    TimingSample RunAntlr(bool eagerTokens = false)
    {
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        var p = AntlrFrontend.Parse(source, attemptBudget: TimeSpan.FromMilliseconds(budgetMs),
            llOnly: mode == "ll", profile: false, eagerTokens: eagerTokens);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        CheckAntlr(p);
        return new TimingSample(elapsed, bytes, p.LexAndAdaptMs, p.LexerMs);
    }
    TimingSample RunStream()
    {
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var started = Stopwatch.GetTimestamp();
        var parsed = AntlrFrontend.Parse(source, attemptBudget: TimeSpan.FromMilliseconds(budgetMs),
            llOnly: mode == "ll", profile: false, streamStructure: true);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        var structure = parsed.StreamedStructure ?? throw new InvalidOperationException("Missing streamed structure");
        if (parsed.LexerDiagnostics.Count != 0 || parsed.SyntaxDiagnostics.Count != 0 ||
            structure.World != legacy.Document.WorldId ||
            !structure.DeclarationOffsets.SequenceEqual(legacyDeclarations) ||
            !structure.StatementOffsets.SequenceEqual(treeStatementOffsets))
            throw new InvalidOperationException("Streaming listener disagreed with the valid tree baseline: " + path);
        return new TimingSample(elapsed, bytes, parsed.LexAndAdaptMs, parsed.LexerMs);
    }
    try
    {
        var parsed = AntlrFrontend.Parse(source, attemptBudget: TimeSpan.FromMilliseconds(budgetMs), llOnly: mode == "ll");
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
        treeStatementOffsets = AntlrStatementOffsets(parsed.Tree);
        result.AntlrStatements = treeStatementOffsets.Length;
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
    }
    catch (Exception ex)
    {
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
                _ = RunAntlr(eagerTokens: true);
                _ = RunStream();
            }
            var eagerSamples = new List<TimingSample>();
            var legacySamples = new List<TimingSample>();
            var antlrSamples = new List<TimingSample>();
            var streamSamples = new List<TimingSample>();
            Action[] runs = { () => legacySamples.Add(RunLegacy()), () => antlrSamples.Add(RunAntlr()),
                () => eagerSamples.Add(RunAntlr(eagerTokens: true)), () => streamSamples.Add(RunStream()) };
            for (int i = 0; i < warmRuns; i++)
            {
                // Rotate all four paths in the same worker, retaining
                // the eager/deferred materialization control from 7e.
                for (int j = 0; j < runs.Length; j++) runs[(i + j) % runs.Length]();
            }
            result.Warm = new WarmComparison(
                legacySamples.ToArray(), antlrSamples.ToArray(),
                Median(legacySamples.Select(x => x.Ms)), Median(antlrSamples.Select(x => x.Ms)),
                Median(legacySamples.Select(x => (double)x.AllocatedBytes)),
                Median(antlrSamples.Select(x => (double)x.AllocatedBytes)),
                Median(antlrSamples.Select(x => x.LexAndAdaptMs!.Value)));
            result.Stream = new StreamComparison(streamSamples.ToArray(),
                Median(streamSamples.Select(x => x.Ms)),
                Median(streamSamples.Select(x => (double)x.AllocatedBytes)),
                Median(streamSamples.Select(x => x.LexAndAdaptMs!.Value)));
            Console.WriteLine($"STREAM PASS runs={warmRuns} median={result.Stream.MedianMs:0.0}ms allocBytes={result.Stream.MedianAllocatedBytes:0} treeRatio={result.Stream.MedianMs / result.Warm.AntlrMedianMs:0.00}x");
            result.TokenOptimization = new TokenOptimizationComparison(
                eagerSamples.ToArray(),
                Median(eagerSamples.Select(x => x.Ms)),
                Median(eagerSamples.Select(x => (double)x.AllocatedBytes)),
                Median(eagerSamples.Select(x => x.LexAndAdaptMs!.Value)),
                Median(eagerSamples.Select(x => x.LexerMs!.Value)),
                Median(antlrSamples.Select(x => x.LexerMs!.Value)),
                Median(eagerSamples.Select(x => x.LexAndAdaptMs!.Value - x.LexerMs!.Value)),
                Median(antlrSamples.Select(x => x.LexAndAdaptMs!.Value - x.LexerMs!.Value)));
            Console.WriteLine($"TOKEN A/B eager={result.TokenOptimization.EagerMedianMs:0.0}ms deferred={result.Warm.AntlrMedianMs:0.0}ms " +
                $"adaptOnly={result.TokenOptimization.EagerAdaptOnlyMedianMs:0.0}/{result.TokenOptimization.DeferredAdaptOnlyMedianMs:0.0}ms " +
                $"allocBytes={result.TokenOptimization.EagerMedianAllocatedBytes:0}/{result.Warm.AntlrMedianAllocatedBytes:0}");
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
        var baseline = DslParser.Parse(new DslSource(path, content));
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
                        olivia: Sì!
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
                olivia: Ecco: una frase; con (parentesi) e "virgolette".
                olivia: Ciao! insta: aspect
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
                    olivia: end; if, add (test): [raw text]!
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
var warmRealFiles = realFiles.Where(x => x.Passed && x.Warm != null && x.TokenOptimization != null && x.Stream != null).ToArray();
bool warmComplete = warmRuns > 0 && realFiles.Length > 0 &&
    warmRealFiles.Length == realFiles.Length && failures.Count == 0;
var report = new
{
    root, segusumCommit = Git(Environment.CurrentDirectory), litgirCommit = Git(root),
    phase = "tranche-8a-streaming-structure-probe", mode, budgetMs, hardLimitMs, warmRuns,
    isolatedColdWorkers = true, warmRepeatsInSameWorker = true, antlrWarmPredictionProfiling = false,
    warmupRunsPerParser = 2, antlrBuildsAst = false, legacyBuildsAst = true,
    streamBuildsParseTree = false, streamBuildsAst = false,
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
        eagerAntlrSumOfMediansMs = warmComplete ? (double?)warmRealFiles.Sum(x => x.TokenOptimization!.EagerMedianMs) : null,
        eagerAntlrAllocationBytes = warmComplete ? (double?)warmRealFiles.Sum(x => x.TokenOptimization!.EagerMedianAllocatedBytes) : null,
        deferredAntlrAllocationBytes = warmComplete ? (double?)warmRealFiles.Sum(x => x.Warm!.AntlrMedianAllocatedBytes) : null,
        legacyAllocationBytes = warmComplete ? (double?)warmRealFiles.Sum(x => x.Warm!.LegacyMedianAllocatedBytes) : null,
        eagerAdaptOnlySumOfMediansMs = warmComplete ? (double?)warmRealFiles.Sum(x => x.TokenOptimization!.EagerAdaptOnlyMedianMs) : null,
        deferredAdaptOnlySumOfMediansMs = warmComplete ? (double?)warmRealFiles.Sum(x => x.TokenOptimization!.DeferredAdaptOnlyMedianMs) : null,
        streamSumOfMediansMs = warmComplete ? (double?)warmRealFiles.Sum(x => x.Stream!.MedianMs) : null,
        streamSumOfMedianAllocatedBytes = warmComplete ? (double?)warmRealFiles.Sum(x => x.Stream!.MedianAllocatedBytes) : null,
        ratio = warmComplete ? (double?)(warmRealFiles.Sum(x => x.Warm!.AntlrMedianMs) /
            warmRealFiles.Sum(x => x.Warm!.LegacyMedianMs)) : null
    },
    files, failures, passed,
    summary = new { checkedFiles = files.Count, passedFiles = files.Count(x => x.Passed),
        failedFiles = files.Count(x => !x.Passed), legacyDeclarations = files.Sum(x => x.LegacyDeclarations),
        antlrDeclarations = files.Sum(x => x.AntlrDeclarations),
        legacyStatements = files.Sum(x => x.LegacyStatements), antlrStatements = files.Sum(x => x.AntlrStatements),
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
return passed ? 0 : 1;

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

sealed record TimingSample(double Ms, long AllocatedBytes, double? LexAndAdaptMs, double? LexerMs = null);
sealed record TokenOptimizationComparison(TimingSample[] EagerSamples, double EagerMedianMs,
    double EagerMedianAllocatedBytes, double EagerLexAndAdaptMedianMs,
    double EagerLexerMedianMs, double DeferredLexerMedianMs,
    double EagerAdaptOnlyMedianMs, double DeferredAdaptOnlyMedianMs);
sealed record WarmComparison(TimingSample[] LegacySamples, TimingSample[] AntlrSamples,
    double LegacyMedianMs, double AntlrMedianMs, double LegacyMedianAllocatedBytes,
    double AntlrMedianAllocatedBytes, double AntlrLexAndAdaptMedianMs);
sealed record StreamComparison(TimingSample[] Samples, double MedianMs, double MedianAllocatedBytes, double LexAndAdaptMedianMs);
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
    public StreamComparison? Stream { get; set; }
    public string? PredictionMode { get; set; }
    public double LexAndAdaptMs { get; set; }
    public double LexerMs { get; set; }
    public bool FramedTokenEquivalence { get; set; }
    public TokenOptimizationComparison? TokenOptimization { get; set; }
    public double WorkerElapsedMs { get; set; }
    public AntlrFrontend.AttemptMetrics[] Attempts { get; set; } = Array.Empty<AntlrFrontend.AttemptMetrics>();
    public string[] WorkerLog { get; set; } = Array.Empty<string>();
}
