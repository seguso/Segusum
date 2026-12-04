using System.Diagnostics;
using System.Text.Json;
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
        legacyTimer.Elapsed.TotalMilliseconds, legacy.Diagnostics.ToArray());
    try
    {
        var antlrTimer = Stopwatch.StartNew();
        var parsed = AntlrFrontend.Parse(source);
        antlrTimer.Stop();
        var starts = parsed.Tree.declaration().Select(d => d.Start.StartIndex).ToArray();
        result.AntlrMs = antlrTimer.Elapsed.TotalMilliseconds;
        result.TokenCount = parsed.TokenCount;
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
            parsed.SyntaxDiagnostics.Count == 0 && result.SameDeclarationOffsets &&
            string.Equals(result.AntlrWorld, legacy.Document.WorldId, StringComparison.Ordinal);
    }
    catch (Exception ex) { result.Failure = ex.ToString(); }
    Console.WriteLine($"{(result.Passed ? "PASS" : "FAIL")} declarations={result.LegacyDeclarations}/{result.AntlrDeclarations} " +
        $"legacy={result.LegacyMs:0.0}ms antlr={result.AntlrMs:0.0}ms errors={result.LegacyDiagnostics.Length}/{result.AntlrDiagnostics.Length}");
    foreach (var issue in result.AntlrDiagnostics.Take(8))
        Console.WriteLine($"  {issue.Line}:{issue.Column} {issue.Message}");
    return result;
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
        files.Add(Check("<fixture:" + fixture.Key + ">", fixture.Value));

    if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Litgir project directory not found: " + root);
    var paths = Directory.EnumerateFiles(root, "*.seg", SearchOption.AllDirectories)
        .Where(p => !Path.GetRelativePath(root, p).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => new[] { "bin", "obj", ".git", "node_modules" }.Contains(part, StringComparer.OrdinalIgnoreCase)))
        .OrderBy(p => p, StringComparer.Ordinal).ToArray();
    if (paths.Length == 0) throw new InvalidOperationException("No .seg sources in " + root);
    foreach (var path in paths)
        files.Add(Check(path, File.ReadAllText(path)));
}
catch (Exception ex)
{
    failures.Add(ex.ToString());
    Console.Error.WriteLine(ex);
}
var passed = files.Count > 4 && files.All(x => x.Passed) && failures.Count == 0;
var report = new
{
    root, segusumCommit = Git(Environment.CurrentDirectory), litgirCommit = Git(root),
    phase = "tranche-7-grammar-only", totalMs = timer.Elapsed.TotalMilliseconds,
    files, failures, passed,
    summary = new { checkedFiles = files.Count, passedFiles = files.Count(x => x.Passed),
        failedFiles = files.Count(x => !x.Passed), legacyDeclarations = files.Sum(x => x.LegacyDeclarations),
        antlrDeclarations = files.Sum(x => x.AntlrDeclarations), legacyMs = files.Sum(x => x.LegacyMs),
        antlrMs = files.Sum(x => x.AntlrMs) }
};
File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
}));
Console.WriteLine($"ANTLR grammar smoke: {(passed ? "PASS" : "FAIL")} ({files.Count(x => x.Passed)}/{files.Count})");
Console.WriteLine("ANTLR grammar report: " + reportPath);
return passed ? 0 : 1;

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

sealed record DeclarationDifference(int Index, int? LegacyOffset, int? AntlrOffset);
sealed record FileResult(string Path, int Characters, string? LegacyWorld, int LegacyDeclarations,
    double LegacyMs, DslDiagnostic[] LegacyDiagnostics)
{
    public string? AntlrWorld { get; set; }
    public int AntlrDeclarations { get; set; }
    public double AntlrMs { get; set; }
    public int TokenCount { get; set; }
    public DslDiagnostic[] LexerDiagnostics { get; set; } = Array.Empty<DslDiagnostic>();
    public AntlrFrontend.SyntaxIssue[] AntlrDiagnostics { get; set; } = Array.Empty<AntlrFrontend.SyntaxIssue>();
    public bool SameDeclarationOffsets { get; set; }
    public DeclarationDifference? FirstDifferentDeclaration { get; set; }
    public string? Failure { get; set; }
    public bool Passed { get; set; }
}
