using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Segusum.Scripting.Core;
using Segusum.Scripting.Semantics;
using Microsoft.CodeAnalysis;

namespace Segusum.Scripting.Tooling;

// Structural, runtime-type-aware comparison, outside the timed interval.
// Record Equals alone is insufficient for lists and boxed ValueTuples.
// Report multiple localized differences, including every public span.
internal static class ManualAstComparison
{
    internal sealed record Difference(string Path, string? Legacy, string? Antlr);
    internal sealed record Result(int DifferenceCount, int SpanDifferenceCount, IReadOnlyList<Difference> Examples)
    {
        public bool Equal => DifferenceCount == 0;
    }

    private static readonly Dictionary<Type, PropertyInfo[]> Properties = new();

    public static Result Compare(DslDocument legacy, DslDocument antlr, int exampleLimit = 40, bool groupedWhereMigration = false, BoundModel? explicitMigrationBaseline = null, BoundModel? explicitMigrationCurrent = null)
    {
        int count = 0, spanCount = 0;
        var examples = new List<Difference>();
        void Mismatch(string path, object? a, object? b, bool span)
        {
            count++;
            if (span) spanCount++;
            if (examples.Count < exampleLimit)
                examples.Add(new Difference(path, Describe(a), Describe(b)));
        }
        void CheckTarget(string path, IMethodSymbol? oldMethod, string oldName, BoundCall newCall)
        {
            // Compare underlying declaration identity, not display spelling
            // or extension-method reduction. Arguments are checked separately.
            IMethodSymbol? Definition(IMethodSymbol? m) => (m?.ReducedFrom ?? m)?.OriginalDefinition;
            if (oldMethod != null || newCall.Method != null)
            {
                if (!SymbolEqualityComparer.Default.Equals(Definition(oldMethod), Definition(newCall.Method)))
                    Mismatch(path + ".BoundTarget", oldMethod?.ToDisplayString(), newCall.Method?.ToDisplayString(), false);
            }
            else if (!string.Equals(oldName, newCall.TargetName, StringComparison.Ordinal))
                Mismatch(path + ".BoundTarget", oldName, newCall.TargetName, false);
        }
        void Walk(object? a, object? b, string path, bool span = false)
        {
            if (explicitMigrationBaseline != null)
            {
                // Relocated source offsets and syntactic grouping wrappers
                // are expected; operator/operand tree shape is NOT ignored.
                while (a is ParenthesizedExpression ap) a = ap.Expression;
                while (b is ParenthesizedExpression bp) b = bp.Expression;
                if (explicitMigrationCurrent != null && a is DslExpression oldExpr && b is DslExpression newExpr)
                {
                    var before = explicitMigrationBaseline;
                    var after = explicitMigrationCurrent;
                    if (before.Calls.TryGetValue(oldExpr, out var oldCall))
                    {
                        if (!after.Calls.TryGetValue(newExpr, out var newCall))
                            Mismatch(path + ".BoundCall", oldCall.TargetName, null, false);
                        else
                        {
                            CheckTarget(path, oldCall.Method, oldCall.TargetName, newCall);
                            if (!oldCall.Arguments.Select(x => x.ParameterName).SequenceEqual(newCall.Arguments.Select(x => x.ParameterName)))
                                Mismatch(path + ".BoundParameters",
                                    string.Join(",", oldCall.Arguments.Select(x => x.ParameterName)),
                                    string.Join(",", newCall.Arguments.Select(x => x.ParameterName)), false);
                        }
                    }
                    else if (before.DomainOperations.TryGetValue(oldExpr, out var domain))
                    {
                        if (!after.DomainOperations.TryGetValue(newExpr, out var newDomain) || domain.Kind != newDomain.Kind)
                            Mismatch(path + ".DomainOperation", domain.Kind, newDomain?.Kind, false);
                    }
                    else if ((oldExpr is IdentifierExpression or MemberAccessExpression) &&
                        before.Values.TryGetValue(oldExpr, out var implicitValue) &&
                        implicitValue.Kind is BoundSymbolKind.Function or BoundSymbolKind.CSharpMethod)
                    {
                        if (!after.Calls.TryGetValue(newExpr, out var newCall))
                            Mismatch(path + ".ImplicitCall", implicitValue.CSharpName, null, false);
                        else CheckTarget(path, implicitValue.Symbol as IMethodSymbol, implicitValue.CSharpName, newCall);
                    }
                }
                if (a is DslExpression expr && explicitMigrationBaseline.Values.TryGetValue(expr, out var value) &&
                    value.Kind is BoundSymbolKind.Function or BoundSymbolKind.CSharpMethod)
                {
                    if (a is IdentifierExpression identifier)
                        a = new CallExpression(identifier.Name, Array.Empty<DslArgument>(), identifier.Span) { NameSpan = identifier.Span };
                    else if (a is MemberAccessExpression member)
                        a = new CallExpression(member.MemberName, Array.Empty<DslArgument>(), member.Span)
                        { Receiver = member.Receiver, NameSpan = member.MemberSpan };
                }
            }
            if (a == null || b == null)
            { if (a != b) Mismatch(path, a, b, span); return; }
            if (a is SourceSpan sa && b is SourceSpan sb)
            { if (!groupedWhereMigration && explicitMigrationBaseline == null && sa != sb) Mismatch(path, sa, sb, true); return; }
            if (a is string || b is string || a.GetType().IsPrimitive || b.GetType().IsPrimitive || a is decimal || b is decimal)
            { if (!Equals(a, b)) Mismatch(path, a, b, span); return; }
            if (a is ITuple ta && b is ITuple tb)
            {
                if (ta.Length != tb.Length) Mismatch(path + ".Length", ta.Length, tb.Length, span);
                for (int i = 0; i < Math.Min(ta.Length, tb.Length); i++)
                    Walk(ta[i], tb[i], path + "[" + i + "]", span);
                return;
            }
            if (a is IEnumerable ea && b is IEnumerable eb)
            {
                var ia = ea.GetEnumerator(); var ib = eb.GetEnumerator();
                try
                {
                    int i = 0;
                    while (true)
                    {
                        bool ha = ia.MoveNext(), hb = ib.MoveNext();
                        if (!ha || !hb)
                        { if (ha != hb) Mismatch(path + ".Length", ha ? "more items" : i, hb ? "more items" : i, span); break; }
                        Walk(ia.Current, ib.Current, path + "[" + i++ + "]", span);
                    }
                }
                finally { (ia as IDisposable)?.Dispose(); (ib as IDisposable)?.Dispose(); }
                return;
            }
            var type = a.GetType();
            if (type != b.GetType()) { Mismatch(path + ".Type", type.Name, b.GetType().Name, span); return; }
            if (!Properties.TryGetValue(type, out var props))
            {
                props = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
                    .Where(p => p.CanRead && p.GetIndexParameters().Length == 0).ToArray();
                Properties[type] = props;
            }
            if (props.Length == 0) { if (!Equals(a, b)) Mismatch(path, a, b, span); return; }
            foreach (var prop in props)
            {
                object? left = prop.GetValue(a), right = prop.GetValue(b);
                // Only an added outer WHERE grouping is an intentional AST
                // change. Existing parentheses elsewhere remain significant.
                if (groupedWhereMigration && a is ListComprehensionExpression &&
                    prop.Name == nameof(ListComprehensionExpression.Predicate) &&
                    left is not ParenthesizedExpression && right is ParenthesizedExpression grouped)
                    right = grouped.Expression;
                Walk(left, right, path + "." + prop.Name, span || prop.Name.EndsWith("Span", StringComparison.Ordinal));
            }
        }
        Walk(legacy, antlr, "Document");
        return new Result(count, spanCount, examples);
    }

    private static string? Describe(object? value)
    {
        if (value is null) return null;
        string text = value is SourceSpan s ? $"{s.Path}:{s.Line}:{s.Column} offset={s.Start} length={s.Length}"
            : value is DslNode node ? $"{node.GetType().Name} at {node.Span.Line}:{node.Span.Column}"
            : value.ToString() ?? "";
        return text.Length <= 500 ? text : text[..500] + "...";
    }
}
