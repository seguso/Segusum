using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Segusum.Scripting.Core;

namespace Segusum.Scripting.Antlr;

// Benchmark-only migration. Use the existing AST to identify actual query
// clauses; never search/replace keywords in dialogue, comments or strings.
internal static class GroupedWhereExperiment
{
    internal sealed record Edit(int Line, int Column, int OpenOffset, int CloseOffset);
    internal sealed record Migration(string Text, int Queries, int AlreadyGrouped, Edit[] Edits);
    internal sealed record Verified(int OriginalCharacters, int Queries, int AlreadyGrouped, Edit[] Edits,
        AstComparison.Result MigrationAst);

    private static IEnumerable<ListComprehensionExpression> Queries(object? node)
    {
        if (node == null || node is string || node is SourceSpan) yield break;
        if (node is ListComprehensionExpression query) yield return query;
        if (node is IEnumerable items)
        {
            foreach (var item in items)
                foreach (var child in Queries(item)) yield return child;
            yield break;
        }
        // IF branches contain tuples of condition and body.
        if (node is ITuple tuple)
        {
            for (int i = 0; i < tuple.Length; i++)
                foreach (var child in Queries(tuple[i])) yield return child;
            yield break;
        }
        // Only recurse into DSL AST records and their arguments.
        if (node is not (DslNode or DslDocument or DslArgument)) yield break;
        foreach (var property in node.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
        {
            if (!property.CanRead || property.GetIndexParameters().Length != 0) continue;
            foreach (var child in Queries(property.GetValue(node))) yield return child;
        }
    }

    internal static Migration Group(DslSource source, DslDocument ast)
    {
        var diagnostics = new List<DslDiagnostic>();
        var tokens = DslLexer.Lex(source, diagnostics)
            .Where(t => t.Kind != DslTokenKind.NewLine && t.Kind != DslTokenKind.Semicolon).ToArray();
        if (diagnostics.Count != 0) throw new InvalidOperationException("Cannot migrate invalid lexer input.");
        var indices = tokens.Select((t, i) => (t.Span.Start, Index: i))
            .GroupBy(t => t.Start).ToDictionary(g => g.Key, g => g.First().Index);
        int Index(SourceSpan span) => indices.TryGetValue(span.Start, out int index) ? index :
            throw new InvalidOperationException("No token at AST offset " + span.Start);
        var edits = new List<Edit>();
        int total = 0, grouped = 0;
        foreach (var query in Queries(ast))
        {
            total++;
            if (query.Predicate is ParenthesizedExpression) { grouped++; continue; }
            int item = Index(query.ItemSpan);
            int selector = Index(query.Selector.Span);
            int where = item + 1, select = selector - 1;
            if (where >= tokens.Length || select <= where + 1 ||
                tokens[where].Text != "where" || tokens[select].Text != "select")
                throw new InvalidOperationException("Cannot locate query delimiters at " + query.Span.Start);
            var first = tokens[where + 1].Span;
            var last = tokens[select - 1].Span;
            if (first.Start != query.Predicate.Span.Start)
                throw new InvalidOperationException("Predicate start does not match the query clause at " + query.Span.Start);
            edits.Add(new(first.Line, first.Column, first.Start, last.Start + last.Length));
        }
        // Insertion-only, descending offsets: preserve the entire original
        // source, including whitespace and comments, and support nesting.
        var text = new StringBuilder(source.Text);
        foreach (var edit in edits.SelectMany(e => new[] { (Offset: e.OpenOffset, Text: "("), (Offset: e.CloseOffset, Text: ")") })
                     .OrderByDescending(e => e.Offset))
            text.Insert(edit.Offset, edit.Text);
        return new(text.ToString(), total, grouped, edits.OrderBy(e => e.OpenOffset).ToArray());
    }

}
