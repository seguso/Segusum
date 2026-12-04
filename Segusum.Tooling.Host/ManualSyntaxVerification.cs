using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Segusum.Scripting.Core;
using Segusum.Scripting.Semantics;
using Segusum.Scripting.Tooling;

namespace Segusum.Scripting.Tooling;

// Read-only comparison against the committed pre-migration corpus.
// The two grammars see different source spellings of the same program.
// No migration, binder or comparison is part of the timed interval.
internal static class ManualSyntaxVerification
{
    private sealed record SourcePair(DslSource Original, DslSource Current, DslDocument Legacy,
        ManualResult Explicit);
    private sealed record Sample(double Ms, long AllocatedBytes, string? PredictionMode = null,
        double? LexAndFrameMs = null, double? ParseMs = null, double? AstMs = null);
    private sealed record Timing(Sample[] Legacy, Sample[] Explicit, double LegacyMedianMs,
        double ExplicitMedianMs, double LegacyMedianBytes, double ExplicitMedianBytes, int FallbackRuns,
        double ExplicitLexAndFrameMedianMs, double ExplicitParseMedianMs, double ExplicitAstMedianMs);
    private sealed record FileResult(string Path, int OriginalCharacters, int CurrentCharacters,
        int LegacyDeclarations, int ExplicitDeclarations, string PredictionMode, ManualAstComparison.Result Ast,
        ManualAstComparison.Result? BoundAst, Timing? Warm, string? Failure);

    private static IEnumerable<INamedTypeSymbol> Types(INamespaceSymbol ns) =>
        ns.GetTypeMembers().Concat(ns.GetNamespaceMembers().SelectMany(Types));

    private static async Task<string> Git(string cwd, params string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        using var p = Process.Start(info) ?? throw new InvalidOperationException("Cannot start git.");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        var text = await stdout;
        var error = await stderr;
        if (p.ExitCode != 0) throw new InvalidOperationException("git " + string.Join(" ", arguments) + ": " + error);
        return text;
    }

    private sealed record ManualResult(DslDocument Document, string PredictionMode, double LexAndFrameMs, double ParseMs, double AstMs);
    private static ManualResult ParseNew(DslSource source)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        long start = Stopwatch.GetTimestamp();
        var parsed = DslParser.Parse(source, timeout.Token);
        if (parsed.Diagnostics.Count != 0)
            throw new InvalidOperationException("Manual syntax diagnostics:\n" + string.Join("\n", parsed.Diagnostics.Take(40)));
        return new(parsed.Document, "manual", 0, Stopwatch.GetElapsedTime(start).TotalMilliseconds, 0);
    }

    public static async Task<int> RunAsync(string root, string reportPath, string? projectPath,
        string? baselineRoot, string baselineRef, int warmRuns)
    {
        var failures = new List<string>();
        var files = new List<FileResult>();
        var oldDiagnostics = new List<DslDiagnostic>();
        var newDiagnostics = new List<DslDiagnostic>();
        var pairs = new List<SourcePair>();
        string? litgirCommit = null, segusumCommit = null, resolvedBaseline = null;
        int sourceCount = 0;
        GeneratedCodeVerification.Result? generatedCode = null;
        var elapsed = Stopwatch.StartNew();
        try
        {
            if (warmRuns is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(warmRuns));
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
            string repoRoot = (await Git(root, "rev-parse", "--show-toplevel")).Trim();
            litgirCommit = (await Git(root, "rev-parse", "HEAD")).Trim();
            segusumCommit = (await Git(Environment.CurrentDirectory, "rev-parse", "HEAD")).Trim();
            if (baselineRoot == null)
                resolvedBaseline = (await Git(root, "rev-parse", "--verify", baselineRef + "^{commit}")).Trim();
            else baselineRoot = Path.GetFullPath(baselineRoot);
            var paths = Directory.EnumerateFiles(root, "*.seg", SearchOption.AllDirectories)
                .Where(p => !Path.GetRelativePath(root, p).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(part => new[] { "bin", "obj", ".git", "node_modules" }.Contains(part, StringComparer.OrdinalIgnoreCase)))
                .OrderBy(p => p, StringComparer.Ordinal).ToArray();
            sourceCount = paths.Length;
            if (sourceCount == 0) throw new InvalidOperationException("No .seg sources in " + root);
            foreach (var path in paths)
            {
                try
                {
                    string oldText = baselineRoot != null
                        ? File.ReadAllText(Path.Combine(baselineRoot, Path.GetRelativePath(root, path)))
                        : await Git(repoRoot, "show", resolvedBaseline + ":" + Path.GetRelativePath(repoRoot, path).Replace('\\', '/'));
                    if (oldText.Length > 0 && oldText[0] == '\ufeff') oldText = oldText[1..];
                    var original = new DslSource(path, oldText);
                    var current = new DslSource(path, File.ReadAllText(path));
                    var legacy = DslParser.ParseLegacy(original);
                    if (legacy.Diagnostics.Count != 0)
                    {
                        oldDiagnostics.AddRange(legacy.Diagnostics);
                        throw new InvalidOperationException("Baseline legacy syntax diagnostics.");
                    }
                    var parsed = ParseNew(current);
                    pairs.Add(new(original, current, legacy.Document, parsed));
                    Console.WriteLine($"AST {path}: {parsed.PredictionMode}, declarations={legacy.Document.Declarations.Count}/{parsed.Document.Declarations.Count}");
                }
                catch (Exception ex) { failures.Add(path + ": " + ex); Console.Error.WriteLine(failures.Last()); }
            }
            if (pairs.Count != paths.Length)
                throw new InvalidOperationException("Cannot bind an incomplete corpus; fix the reported parse errors first.");
            projectPath = Path.GetFullPath(projectPath ?? Directory.EnumerateFiles(root, "*.csproj", SearchOption.TopDirectoryOnly).Single());
            Console.WriteLine("Opening semantic workspace " + projectPath);
            using var workspace = await MsBuildWorkspaceContext.OpenProjectAsync(projectPath);
            var compilation = workspace.Compilation;
            generatedCode = GeneratedCodeVerification.Compare(compilation,
                pairs.Select(p => p.Original).ToArray(), pairs.Select(p => p.Current).ToArray(), reportPath);
            Console.WriteLine($"GENERATED C# {(generatedCode.Passed ? "PASS" : "FAIL")} files={generatedCode.Files.Length}, old/new errors={generatedCode.LegacyCompilationErrors.Length}/{generatedCode.CurrentCompilationErrors.Length}");
            if (!generatedCode.Passed) failures.Add("Generated C# verification failed; see generatedCode in report.");
            var worldAttribute = compilation.GetTypeByMetadataName("Seg.SegusumWorldAttribute")
                ?? throw new InvalidOperationException("Cannot resolve SegusumWorldAttribute.");
            var worlds = Types(compilation.Assembly.GlobalNamespace)
                .SelectMany(t => t.GetAttributes().Where(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, worldAttribute))
                    .Select(a => (Type: t, Id: a.ConstructorArguments.FirstOrDefault().Value as string))).ToArray();
            foreach (var group in pairs.GroupBy(p => p.Legacy.WorldId))
            {
                var world = worlds.Where(w => w.Id == group.Key).Select(w => w.Type).Single();
                var legacyErrors = new List<DslDiagnostic>();
                var oldBinder = new DslBinder(compilation, world, legacyErrors.Add, workspace.SemanticIndexes);
                oldBinder.Bind(group.SelectMany(p => p.Legacy.Declarations).ToArray());
                oldDiagnostics.AddRange(legacyErrors);
                if (legacyErrors.Count != 0)
                {
                    failures.Add($"Original binder is not clean for world '{group.Key}'.");
                    continue;
                }
                var explicitErrors = new List<DslDiagnostic>();
                var newBinder = new DslBinder(compilation, world, explicitErrors.Add, workspace.SemanticIndexes);
                newBinder.Bind(group.SelectMany(p => p.Explicit.Document.Declarations).ToArray());
                newDiagnostics.AddRange(explicitErrors);
                Console.WriteLine($"BIND world={group.Key} diagnostics={legacyErrors.Count}/{explicitErrors.Count}");
                foreach (var pair in group)
                {
                    var ast = ManualAstComparison.Compare(pair.Legacy, pair.Explicit.Document, 40,
                        explicitMigrationBaseline: oldBinder.Model);
                    var bound = explicitErrors.Count == 0
                        ? ManualAstComparison.Compare(pair.Legacy, pair.Explicit.Document, 40,
                            explicitMigrationBaseline: oldBinder.Model, explicitMigrationCurrent: newBinder.Model)
                        : null;
                    Timing? timing = null;
                    string? failure = null;
                    try
                    {
                        if (!ast.Equal) failure = "Normalized AST mismatch.";
                        else timing = Measure(pair, warmRuns, oldBinder.Model);
                        if (bound?.Equal == false) failure = "Bound invocation mismatch.";
                    }
                    catch (Exception ex) { failure = ex.ToString(); }
                    if (failure != null) failures.Add(pair.Current.Path + ": " + failure);
                    files.Add(new(pair.Current.Path, pair.Original.Text.Length, pair.Current.Text.Length,
                        pair.Legacy.Declarations.Count, pair.Explicit.Document.Declarations.Count, pair.Explicit.PredictionMode,
                        ast, bound, timing, failure));
                    Console.WriteLine($"{(failure == null ? "AST PASS" : "FAIL")} {pair.Current.Path} differences={ast.DifferenceCount} bound={bound?.DifferenceCount} legacy={timing?.LegacyMedianMs:0.00}ms manual={timing?.ExplicitMedianMs:0.00}ms");
                    foreach (var d in ast.Examples.Take(5)) Console.WriteLine($"  {d.Path}: {d.Legacy} / {d.Antlr}");
                }
            }
        }
        catch (Exception ex) { failures.Add(ex.ToString()); Console.Error.WriteLine(ex); }
        var measured = files.Where(f => f.Warm != null).Select(f => f.Warm!).ToArray();
        bool timingsComplete = sourceCount > 0 && measured.Length == sourceCount;
        bool passed = sourceCount > 0 && files.Count == sourceCount &&
            files.All(f => f.Ast.Equal && f.BoundAst?.Equal == true && f.Failure == null) &&
            oldDiagnostics.Count == 0 && newDiagnostics.Count == 0 && failures.Count == 0;
        var report = new
        {
            phase = "tranche-10-manual-parser-consolidation",
            root, projectPath, segusumCommit, litgirCommit, baselineRoot, baselineRef = resolvedBaseline ?? baselineRef,
            passed, sourceCount, parsedFiles = pairs.Count, comparedFiles = files.Count, warmRuns,
            astEquivalentFiles = files.Count(f => f.Ast.Equal),
            boundEquivalentFiles = files.Count(f => f.BoundAst?.Equal == true),
            astDifferences = files.Sum(f => f.Ast.DifferenceCount),
            oldDiagnostics, newDiagnostics, files, failures, generatedCode,
            warmCorpus = new
            {
                complete = timingsComplete, measuredFiles = measured.Length,
                legacySumOfMediansMs = timingsComplete ? (double?)measured.Sum(x => x.LegacyMedianMs) : null,
                explicitSumOfMediansMs = timingsComplete ? (double?)measured.Sum(x => x.ExplicitMedianMs) : null,
                ratio = timingsComplete ? (double?)(measured.Sum(x => x.ExplicitMedianMs) / measured.Sum(x => x.LegacyMedianMs)) : null,
                legacyAllocatedBytes = measured.Sum(x => x.LegacyMedianBytes),
                explicitAllocatedBytes = measured.Sum(x => x.ExplicitMedianBytes),
                lexAndFrameMs = measured.Sum(x => x.ExplicitLexAndFrameMedianMs),
                parseMs = measured.Sum(x => x.ExplicitParseMedianMs),
                astMs = measured.Sum(x => x.ExplicitAstMedianMs),
                fallbackRuns = measured.Sum(x => x.FallbackRuns)
            },
            totalMs = elapsed.Elapsed.TotalMilliseconds,
            note = "Read-only. Original syntax/legacy parser vs approved new syntax/production manual parser. The manual parser reports combined lexer/parse/AST time in parseMs, not separate phases. Both build AST. Timing excludes workspace, binding and comparisons. Cross-syntax comparison ignores relocated spans and grouping wrappers, normalizes binder-confirmed implicit zero calls, and compares bound target declarations and argument parameter names. Generated C# is also checked with the actual generator in both modes and Roslyn syntax-tree comparison plus compilation diagnostics."
        };
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report,
            new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Console.WriteLine($"MANUAL AST {(passed ? "PASS" : "FAIL")} files={files.Count}/{sourceCount} old/new bind diagnostics={oldDiagnostics.Count}/{newDiagnostics.Count}");
        Console.WriteLine("Manual parser report: " + reportPath);
        return passed ? 0 : 1;
    }

    private static Timing Measure(SourcePair pair, int runs, BoundModel baseline)
    {
        Sample Legacy()
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            var parsed = DslParser.ParseLegacy(pair.Original);
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (parsed.Diagnostics.Count != 0 || !ManualAstComparison.Compare(pair.Legacy, parsed.Document, 1).Equal)
                throw new InvalidOperationException("Warm legacy AST differs.");
            return new(ms, allocated);
        }
        Sample New()
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            var parsed = ParseNew(pair.Current);
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (!ManualAstComparison.Compare(pair.Explicit.Document, parsed.Document, 1).Equal)
                throw new InvalidOperationException("Warm explicit AST differs, including spans.");
            return new(ms, allocated, parsed.PredictionMode, parsed.LexAndFrameMs, parsed.ParseMs, parsed.AstMs);
        }
        // Warm both parsers before alternating measurements.
        for (int i = 0; i < 2; i++) { _ = Legacy(); _ = New(); }
        var legacy = new List<Sample>();
        var current = new List<Sample>();
        for (int i = 0; i < runs; i++)
            if (i % 2 == 0) { legacy.Add(Legacy()); current.Add(New()); }
            else { current.Add(New()); legacy.Add(Legacy()); }
        static double Median(IEnumerable<double> values)
        {
            var a = values.OrderBy(x => x).ToArray();
            return a.Length % 2 == 0 ? (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2 : a[a.Length / 2];
        }
        return new(legacy.ToArray(), current.ToArray(), Median(legacy.Select(x => x.Ms)), Median(current.Select(x => x.Ms)),
            Median(legacy.Select(x => (double)x.AllocatedBytes)), Median(current.Select(x => (double)x.AllocatedBytes)),
            current.Count(x => x.PredictionMode == "LL-fallback"),
            Median(current.Select(x => x.LexAndFrameMs!.Value)), Median(current.Select(x => x.ParseMs!.Value)),
            Median(current.Select(x => x.AstMs!.Value)));
    }
}
