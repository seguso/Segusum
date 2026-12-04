using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Antlr4.Runtime;
using Antlr4.Runtime.Atn;
using Antlr4.Runtime.Tree;
using Microsoft.CodeAnalysis;
using Segusum.Scripting.Antlr.Generated;
using Segusum.Scripting.Core;
using Segusum.Scripting.Semantics;
using Segusum.Scripting.Tooling;

namespace Segusum.Scripting.Antlr;

// One-time, opt-in migration. No production parser change. The existing
// AST supplies structure; the binder identifies implicit zero-arg calls.
// All file plans are prepared/validated before touching any author file.
internal static class ExplicitCallMigration
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private sealed record SourceFile(string Path, byte[] Bytes, bool Bom, DslSource Source, DslDocument Document);
    private sealed record Plan(SourceFile File, string Text, int ChangedExpressions, int NamedParameters, int ImplicitCalls,
        string[] ExpectedCalls, string[] ActualCalls);
    private sealed class Errors(List<string> messages) : BaseErrorListener
    {
        public override void SyntaxError(TextWriter output, IRecognizer recognizer, IToken offendingSymbol,
            int line, int charPositionInLine, string msg, RecognitionException e) =>
            messages.Add($"{line}:{charPositionInLine + 1} {msg}");
    }

    private static IEnumerable<INamedTypeSymbol> Types(INamespaceSymbol ns) =>
        ns.GetTypeMembers().Concat(ns.GetNamespaceMembers().SelectMany(Types));

    private static string[] ParseExplicit(DslSource source)
    {
        var lexerDiagnostics = new List<DslDiagnostic>();
        var tokens = DslLexer.Lex(source, lexerDiagnostics);
        var framed = LogicalTokenFramer.Frame(source, tokens, null, CancellationToken.None, false);
        var diagnostics = lexerDiagnostics.Select(d => $"{d.Span.Line}:{d.Span.Column} {d.Message}").ToList();
        var parser = new ExplicitCallsParser(new CommonTokenStream(new ListTokenSource(framed, source.Path)));
        parser.Interpreter.PredictionMode = PredictionMode.LL;
        parser.ErrorHandler = new FramedTokenErrorStrategy();
        parser.RemoveErrorListeners();
        parser.AddErrorListener(new Errors(diagnostics));
        var tree = parser.document();
        if (diagnostics.Count != 0)
            throw new InvalidOperationException("New syntax diagnostics: " + source.Path + "\n" + string.Join("\n", diagnostics.Take(30)));
        var calls = new List<string>();
        void Add(string target, ExplicitCallsParser.CallArgumentContext[] args)
        {
            // Compare the final identifier, argument count and named labels.
            // Receivers and argument order are retained by AST-guided edits.
            calls.Add(Signature(target.Split('.').Last(), args.Select(a => a.argumentName()?.GetText())));
        }
        void Walk(IParseTree n)
        {
            switch (n)
            {
                case ExplicitCallsParser.InvocationContext c: Add(c.callTarget().GetText(), c.callArgument()); break;
                case ExplicitCallsParser.RootInvocationContext c: Add(c.rootCallTarget().GetText(), c.bareArguments().callArgument()); break;
                case ExplicitCallsParser.ValueInvocationContext c: Add(c.callTarget().GetText(), c.bareArguments().callArgument()); break;
            }
            for (int i = 0; i < n.ChildCount; i++) Walk(n.GetChild(i));
        }
        Walk(tree);
        return calls.OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }
    private static string Signature(string name, IEnumerable<string?> args) =>
        name + "(" + string.Join(",", args.Select(a => a ?? "_")) + ")";

    public static async Task<int> RunAsync(string root, string reportPath, string? projectPath)
    {
        var plans = new List<Plan>();
        var failures = new List<string>();
        string? backup = null;
        string? preview = null;
        bool written = false;
        int sourceCount = 0;
        try
        {
            var paths = Directory.EnumerateFiles(root, "*.seg", SearchOption.AllDirectories)
                .Where(p => !Path.GetRelativePath(root, p).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(part => new[] { "bin", "obj", ".git", "node_modules" }.Contains(part, StringComparer.OrdinalIgnoreCase)))
                .OrderBy(p => p, StringComparer.Ordinal).ToArray();
            sourceCount = paths.Length;
            if (sourceCount == 0) throw new InvalidOperationException("No .seg sources in " + root);
            var files = new List<SourceFile>();
            foreach (var path in paths)
            {
                var bytes = File.ReadAllBytes(path);
                bool bom = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf;
                var source = new DslSource(path, Utf8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)));
                var old = DslParser.ParseLegacy(source);
                if (old.Diagnostics.Count != 0)
                    throw new InvalidOperationException("Original source does not parse with the legacy parser: " + path + "\n" +
                        string.Join("\n", old.Diagnostics.Take(20)));
                files.Add(new(path, bytes, bom, source, old.Document));
            }
            projectPath = Path.GetFullPath(projectPath ?? Directory.EnumerateFiles(root, "*.csproj", SearchOption.TopDirectoryOnly).Single());
            Console.WriteLine("Binding original ASTs using " + projectPath);
            using var workspace = await MsBuildWorkspaceContext.OpenProjectAsync(projectPath);
            var compilation = workspace.Compilation;
            var worldAttribute = compilation.GetTypeByMetadataName("Seg.SegusumWorldAttribute")
                ?? throw new InvalidOperationException("Cannot resolve SegusumWorldAttribute in the project.");
            var worlds = Types(compilation.Assembly.GlobalNamespace)
                .SelectMany(t => t.GetAttributes().Where(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, worldAttribute))
                    .Select(a => (Type: t, Id: a.ConstructorArguments.FirstOrDefault().Value as string)))
                .ToArray();
            preview = Path.Combine(Path.GetTempPath(), "segusum-explicit-call-preview-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(preview);
            foreach (var group in files.GroupBy(f => f.Document.WorldId))
            {
                var world = worlds.Where(w => w.Id == group.Key).Select(w => w.Type).Single();
                var diagnostics = new List<DslDiagnostic>();
                var binder = new DslBinder(compilation, world, diagnostics.Add, workspace.SemanticIndexes);
                binder.Bind(group.SelectMany(f => f.Document.Declarations).ToArray());
                if (diagnostics.Count != 0)
                    throw new InvalidOperationException("Original binding is not clean; no safe zero-call migration.\n" +
                        string.Join("\n", diagnostics.Take(30)));
                foreach (var file in group)
                {
                    var editor = new Rewriter(file.Source, binder.Model);
                    try
                    {
                        var text = editor.Rewrite(file.Document);
                        // Preserve the proposed text for review/diagnostics
                        // even if validation fails, but never write author .seg yet.
                        var previewFile = Path.Combine(preview, Path.GetRelativePath(root, file.Path));
                        Directory.CreateDirectory(Path.GetDirectoryName(previewFile)!);
                        File.WriteAllText(previewFile, text, new UTF8Encoding(file.Bom));
                        var actual = ParseExplicit(new DslSource(file.Path, text));
                        var expected = editor.Calls.OrderBy(x => x, StringComparer.Ordinal).ToArray();
                        if (!expected.SequenceEqual(actual))
                            throw new InvalidOperationException("Invocation signatures differ. Missing: " +
                                string.Join(", ", Difference(expected, actual).Take(20)) + "; unexpected: " +
                                string.Join(", ", Difference(actual, expected).Take(20)));
                        plans.Add(new(file, text, editor.ChangedExpressions, editor.NamedParameters, editor.ImplicitCalls, expected, actual));
                        Console.WriteLine($"VALID {file.Path} expressions={editor.ChangedExpressions} named={editor.NamedParameters} zero={editor.ImplicitCalls}");
                    }
                    catch (Exception ex) { failures.Add(file.Path + ": " + ex); Console.Error.WriteLine(failures.Last()); }
                }
            }
            if (failures.Count != 0 || plans.Count != files.Count)
                throw new InvalidOperationException("Preflight failed. No source files have been written.");
            var changed = plans.Where(p => p.Text != p.File.Source.Text).ToArray();
            // Recheck the disk snapshot before creating backups or replacing.
            foreach (var file in files)
                if (!File.ReadAllBytes(file.Path).SequenceEqual(file.Bytes))
                    throw new InvalidOperationException("Source changed during migration: " + file.Path);
            if (changed.Length != 0)
            {
                backup = Path.Combine(Path.GetTempPath(), "segusum-before-explicit-calls-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(backup);
                foreach (var plan in changed)
                {
                    var target = Path.Combine(backup, Path.GetRelativePath(root, plan.File.Path));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.WriteAllBytes(target, plan.File.Bytes);
                }
                var replaced = new List<Plan>();
                var staged = new List<(Plan Plan, string Temp)>();
                try
                {
                    foreach (var plan in changed)
                    {
                        var temp = plan.File.Path + ".migration-" + Guid.NewGuid().ToString("N") + ".tmp";
                        staged.Add((plan, temp));
                        byte[] payload = Utf8.GetBytes(plan.Text);
                        if (plan.File.Bom) payload = new byte[] { 0xef, 0xbb, 0xbf }.Concat(payload).ToArray();
                        File.WriteAllBytes(temp, payload);
                    }
                    foreach (var entry in staged)
                    {
                        if (!File.ReadAllBytes(entry.Plan.File.Path).SequenceEqual(entry.Plan.File.Bytes))
                            throw new InvalidOperationException("Source changed before replacement: " + entry.Plan.File.Path);
                        File.Move(entry.Temp, entry.Plan.File.Path, true);
                        replaced.Add(entry.Plan);
                    }
                }
                catch
                {
                    foreach (var plan in replaced)
                    {
                        try { File.WriteAllBytes(plan.File.Path, plan.File.Bytes); }
                        catch (Exception ex) { failures.Add("Rollback failed for " + plan.File.Path + ": " + ex); }
                    }
                    throw;
                }
                finally
                {
                    foreach (var entry in staged)
                        if (File.Exists(entry.Temp)) File.Delete(entry.Temp);
                }
            }
            written = true;
        }
        catch (Exception ex) { failures.Add(ex.ToString()); Console.Error.WriteLine(ex); }
        var report = new
        {
            phase = "tranche-8f4-one-time-explicit-call-migration", root, projectPath,
            passed = written && failures.Count == 0, written, backup, preview, sourceCount,
            validatedFiles = plans.Count,
            changedFiles = plans.Count(p => p.Text != p.File.Source.Text),
            namedParameters = plans.Sum(p => p.NamedParameters),
            implicitCalls = plans.Sum(p => p.ImplicitCalls),
            files = plans.Select(p => new { path = p.File.Path, p.ChangedExpressions, p.NamedParameters, p.ImplicitCalls,
                changed = p.Text != p.File.Source.Text, originalCharacters = p.File.Source.Text.Length,
                newCharacters = p.Text.Length, invocations = p.ActualCalls.Length }),
            failures,
            note = "Legacy AST + binder; syntax and invocation-signature validation, not yet full new-AST/semantic equivalence."
        };
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report,
            new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Console.WriteLine("Migration report: " + reportPath);
        if (backup != null) Console.WriteLine("Original source backup: " + backup);
        if (preview != null) Console.WriteLine("Proposed source preview: " + preview);
        return written && failures.Count == 0 ? 0 : 1;
    }

    private static IEnumerable<string> Difference(IEnumerable<string> a, IEnumerable<string> b)
    {
        var counts = b.GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        foreach (var x in a)
            if (counts.TryGetValue(x, out int n) && n > 0) counts[x] = n - 1;
            else yield return x;
    }

    private enum Context { Root, Argument, Expression, Delimited, Receiver }
    private readonly record struct Range(int Start, int End);
    private readonly record struct Edit(Range Range, string Text);

    private sealed class Rewriter
    {
        private readonly DslSource source;
        private readonly BoundModel model;
        private readonly DslToken[] tokens;
        private readonly Dictionary<int, int> indices;
        private readonly Dictionary<DslExpression, Range> ranges = new(ReferenceEqualityComparer.Instance);
        private readonly List<Edit> edits = new();
        public List<string> Calls { get; } = new();
        public int ChangedExpressions { get; private set; }
        public int NamedParameters { get; private set; }
        public int ImplicitCalls { get; private set; }

        public Rewriter(DslSource source, BoundModel model)
        {
            this.source = source; this.model = model;
            var diagnostics = new List<DslDiagnostic>();
            tokens = DslLexer.Lex(source, diagnostics)
                .Where(t => t.Kind != DslTokenKind.NewLine && t.Kind != DslTokenKind.Semicolon).ToArray();
            if (diagnostics.Count != 0) throw new InvalidOperationException("Lexer diagnostics during migration.");
            indices = tokens.Select((t, i) => (t.Span.Start, Index: i)).GroupBy(x => x.Start)
                .ToDictionary(g => g.Key, g => g.First().Index);
        }

        private int Index(int offset) => indices.TryGetValue(offset, out int index) ? index :
            throw new InvalidOperationException("No original token at offset " + offset);
        private static int End(DslToken t) => t.Span.Start + t.Span.Length;
        private int After(int offset)
        {
            int lo = 0, hi = tokens.Length;
            while (lo < hi) { int mid = lo + (hi - lo) / 2; if (tokens[mid].Span.Start < offset) lo = mid + 1; else hi = mid; }
            return lo;
        }
        private int CloseAfter(int offset, string delimiter, bool allowComma = false)
        {
            int i = After(offset);
            if (allowComma && i < tokens.Length && tokens[i].Text == ",") i++;
            if (i >= tokens.Length || tokens[i].Text != delimiter)
                throw new InvalidOperationException($"Expected original '{delimiter}' after {offset}.");
            return End(tokens[i]);
        }
        private static bool Domain(CallExpression c) => c.Name is "not-seen-recently" or "was-seen-at-least-once";
        private bool Implicit(DslExpression e) =>
            (e is IdentifierExpression or MemberAccessExpression) &&
            model.Values.TryGetValue(e, out var value) &&
            value.Kind is BoundSymbolKind.Function or BoundSymbolKind.CSharpMethod;
        private Range Bounds(DslExpression e)
        {
            if (ranges.TryGetValue(e, out var result)) return result;
            int start = e.Span.Start;
            int end = e switch
            {
                IdentifierExpression or ThisExpression or LiteralExpression => End(tokens[Index(start)]),
                FunctionReferenceExpression => End(tokens[Index(start) + 1]),
                MemberAccessExpression m => m.MemberSpan.Start + m.MemberSpan.Length,
                ParenthesizedExpression p => CloseAfter(Bounds(p.Expression).End, ")"),
                UnaryExpression u => Bounds(u.Operand).End,
                BinaryExpression b => Bounds(b.Right).End,
                ConditionalExpression c => Bounds(c.WhenFalse).End,
                ListExpression l => CloseAfter(l.Elements.Count == 0 ? End(tokens[Index(start)]) : Bounds(l.Elements[^1]).End, "]", true),
                ExistsExpression x => CloseAfter(Bounds(x.Predicate).End, "]"),
                ListComprehensionExpression q => CloseAfter(Bounds(q.Selector).End, "]"),
                CallExpression c when c.Name == "was-seen-at-least-once" => End(tokens[After(Bounds(c.Arguments[0].Expression).End)]),
                CallExpression c when c.Arguments.Count != 0 => Bounds(c.Arguments[^1].Expression).End,
                CallExpression c => c.NameSpan.Start + c.NameSpan.Length,
                _ => throw new InvalidOperationException("Unsupported expression " + e.GetType().Name)
            };
            if (end <= start || end > source.Text.Length)
                throw new InvalidOperationException("Invalid expression range at " + e.Span);
            result = new(start, end);
            ranges[e] = result;
            return result;
        }

        private string Slice(Range r) => source.Text.Substring(r.Start, r.End - r.Start);
        private string Replace(Range r, IEnumerable<Edit> replacements)
        {
            var result = new StringBuilder();
            int pos = r.Start;
            foreach (var edit in replacements.OrderBy(e => e.Range.Start).ThenBy(e => e.Range.End))
            {
                if (edit.Range.Start < pos || edit.Range.End > r.End)
                    throw new InvalidOperationException("Overlapping AST edits at " + edit.Range.Start);
                result.Append(source.Text, pos, edit.Range.Start - pos).Append(edit.Text);
                pos = edit.Range.End;
            }
            return result.Append(source.Text, pos, r.End - pos).ToString();
        }

        private string Render(DslExpression e, Context context)
        {
            var r = Bounds(e);
            var children = new List<Edit>();
            void Child(DslExpression child, Context role) => children.Add(new(Bounds(child), Render(child, role)));
            string Wrap(string value) => "(" + value + ")";
            switch (e)
            {
                case ParenthesizedExpression p:
                {
                    // In the new language (name) is a call, not redundant
                    // grouping. Only remove existing grouping of a plain
                    // identifier/member value; retain comments and whitespace.
                    bool plain = (p.Expression is IdentifierExpression or MemberAccessExpression) && !Implicit(p.Expression);
                    Child(p.Expression, Context.Delimited);
                    string original = Replace(r, children);
                    if (plain)
                        return original.Substring(1, original.Length - 2);
                    // The existing pair serves as the call/group delimiter.
                    return original;
                }
                case CallExpression c when Domain(c):
                    foreach (var arg in c.Arguments) Child(arg.Expression, Context.Argument);
                    return context is Context.Argument or Context.Receiver ? Wrap(Replace(r, children)) : Replace(r, children);
                case CallExpression c:
                    Calls.Add(Signature(c.Name, c.Arguments.Select(a => a.Name)));
                    if (c.Receiver != null) Child(c.Receiver, Context.Receiver);
                    foreach (var arg in c.Arguments)
                    {
                        if (arg.Name != null)
                        {
                            int index = Index(arg.Span.Start);
                            if (tokens[index].Text != arg.Name || tokens[index + 1].Text != ":")
                                throw new InvalidOperationException("Named argument delimiter mismatch at " + arg.Span);
                            var colon = tokens[index + 1];
                            int valueStart = Bounds(arg.Expression).Start;
                            // Canonical name=value if the surrounding trivia
                            // is horizontal whitespace only; keep comments.
                            int nameEnd = End(tokens[index]);
                            var between = source.Text.Substring(nameEnd, valueStart - nameEnd);
                            bool simple = between.All(ch => ch is ' ' or '\t' or ':');
                            children.Add(new(simple ? new Range(nameEnd, valueStart) :
                                new Range(colon.Span.Start, End(colon)), "="));
                            NamedParameters++;
                        }
                        Child(arg.Expression, Context.Argument);
                    }
                    return CallText(Replace(r, children), c.Arguments.Count, context);
                case MemberAccessExpression m:
                    Child(m.Receiver, Context.Receiver);
                    if (Implicit(m))
                    {
                        Calls.Add(Signature(m.MemberName, Array.Empty<string?>())); ImplicitCalls++;
                        return CallText(Replace(r, children), 0, context);
                    }
                    break;
                case IdentifierExpression i when Implicit(i):
                    Calls.Add(Signature(i.Name, Array.Empty<string?>())); ImplicitCalls++;
                    return CallText(Slice(r), 0, context);
                case BinaryExpression b:
                    Child(b.Left, Context.Expression); Child(b.Right, Context.Expression);
                    break;
                case UnaryExpression u: Child(u.Operand, Context.Expression); break;
                case ConditionalExpression c:
                    Child(c.Condition, Context.Argument); Child(c.WhenTrue, Context.Argument); Child(c.WhenFalse, Context.Argument);
                    break;
                case ListExpression l:
                    foreach (var item in l.Elements) Child(item, Context.Expression);
                    break;
                case ExistsExpression x:
                    Child(x.Collection, Context.Argument); Child(x.Predicate, Context.Argument);
                    break;
                case ListComprehensionExpression q:
                    Child(q.Collection, Context.Argument);
                    // WHERE itself supplies one pair of delimiters. Use
                    // root syntax inside them, including explicit zero ().
                    if (q.Predicate is ParenthesizedExpression grouped)
                    {
                        var pr = Bounds(grouped);
                        var predicateText = Replace(pr, new[] { new Edit(Bounds(grouped.Expression), Render(grouped.Expression, Context.Root)) });
                        children.Add(new(pr, predicateText));
                    }
                    else children.Add(new(Bounds(q.Predicate), Wrap(Render(q.Predicate, Context.Root))));
                    Child(q.Selector, Context.Argument);
                    break;
            }
            var value = Replace(r, children);
            return (e is BinaryExpression or UnaryExpression or ConditionalExpression or ExistsExpression) &&
                context is Context.Argument or Context.Receiver ? Wrap(value) : value;
        }

        private static string CallText(string value, int arity, Context context) =>
            context switch
            {
                Context.Root => arity == 0 ? value + " ()" : value,
                Context.Delimited => value,
                _ => "(" + value + ")"
            };

        private void EditExpression(DslExpression expression, Context context)
        {
            var r = Bounds(expression);
            string text = Render(expression, context);
            if (text == Slice(r)) return;
            edits.Add(new(r, text)); ChangedExpressions++;
        }

        private void Walk(object? node)
        {
            if (node == null || node is string || node is SourceSpan) return;
            switch (node)
            {
                case DslExpression expression:
                    EditExpression(expression, Context.Argument); return;
                case StateDeclaration s: EditExpression(s.Initializer, Context.Root); return;
                case VariableDeclaration v: EditExpression(v.Initializer, Context.Root); return;
                case AssignmentStatement a:
                    if (a.Receiver != null) EditExpression(a.Receiver, Context.Receiver);
                    EditExpression(a.Value, Context.Root);
                    return;
                case CallStatement c:
                    if (c.Expression is not CallExpression && !Implicit(c.Expression))
                        throw new InvalidOperationException("Standalone expression is not a bound call: " + c.Span);
                    EditExpression(c.Expression, Context.Root); return;
                case DialogueStatement d:
                    if (d.Insta != null) EditExpression(d.Insta, Context.Argument);
                    return;
                case NarStatement or NarRoomStatement or NarImgStatement:
                    return; // raw narrative and simple image metadata
                case NamedCutsceneStatement n:
                    EditExpression(n.Title, Context.Argument);
                    foreach (var arg in n.Arguments) EditExpression(arg, Context.Argument);
                    Walk(n.Body); return;
                case ITuple tuple:
                    for (int i = 0; i < tuple.Length; i++) Walk(tuple[i]);
                    return;
                case IEnumerable sequence:
                    foreach (var item in sequence) Walk(item);
                    return;
            }
            if (node is not (DslNode or DslDocument)) return;
            foreach (var prop in node.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
                if (prop.CanRead && prop.GetIndexParameters().Length == 0) Walk(prop.GetValue(node));
        }

        public string Rewrite(DslDocument document)
        {
            Walk(document);
            return Replace(new(0, source.Text.Length), edits);
        }
    }
}
