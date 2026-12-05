using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Segusum.Scripting.Core;

namespace Segusum.Scripting.Tooling;

public sealed record ExplanationLinksMigrationOutput(IReadOnlyDictionary<string,string> SegFiles,
    string RemainingCSharp, int Groups, int Families, int Contexts, int CustomGroups,
    int ObjectExclusions, int ObjectiveExclusions, int Continuations, int CorrectExplanations,
    int GeneralExclusions, int TextInputDefaults, IReadOnlyList<MigrationDiagnostic> Diagnostics)
{
    public bool Succeeded => Diagnostics.Count == 0;
}

public static partial class CSharpToSegTranspiler
{
    private sealed class ExplanationGroupPlan(string name, string[] members, bool global)
    {
        public string Name { get; } = name;
        public string[] Members { get; } = members;
        public bool Global { get; } = global;
        public string? Intro { get; set; }
    }

    private sealed record ExplanationContextPlan(string Family, string Group, ExpressionSyntax Guard, string? Intro);
    private sealed class ExplanationEntityPlan
    {
        public string? Custom { get; set; }
        public string? Continuations { get; set; }
        public string? Correct { get; set; }
        public List<string> Exclusions { get; } = new();
        public List<ExplanationContextPlan> Contexts { get; } = new();
        public Dictionary<string,string> Texts { get; } = new(StringComparer.Ordinal);
    }

    // Only the two original configuration methods and the explicitly modelled
    // patterns are selected. Unsupported code fails, rather than disappearing.
    public static ExplanationLinksMigrationOutput MigrateExplanationLinks(
        DslSource linksSource, IReadOnlyList<DslSource> entitySources, string className = "World")
    {
        ExplanationLinksMigrationOutput Fail(string reason) => new(new Dictionary<string,string>(),
            linksSource.Text, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            new[] { new MigrationDiagnostic(MigrationUnitStatus.Unsupported, linksSource.Path, 1, reason) });
        InvalidOperationException Unsupported(SyntaxNode node, string reason) =>
            new(reason + " at C# line " + StartLine(node));
        try
        {
            var parsed = entitySources.Select(s => DslParser.Parse(s)).ToArray();
            if (parsed.Length == 0 || parsed.Any(p => p.Diagnostics.Count != 0 || p.Document.WorldId == null) ||
                parsed.Select(p => p.Document.WorldId).Distinct(StringComparer.Ordinal).Count() != 1)
                return Fail("Expected valid entity SEG documents for one world.");
            var entities = new Dictionary<string,DslDeclaration>(StringComparer.Ordinal);
            string? EntityName(DslDeclaration declaration) => declaration switch
            {
                ObjectDeclaration o => o.Name, ObjectiveDeclaration o => o.Name, TextEntityDeclaration t => t.Name, _ => null
            };
            foreach (var declaration in parsed.SelectMany(p => p.Document.Declarations))
            {
                if (DslExplanationLinkSemantics.HasLinks(declaration))
                    return Fail("Existing explanation link declarations must not be overwritten.");
                if (EntityName(declaration) is { } name && !entities.TryAdd(name, declaration))
                    return Fail("Duplicate entity declaration: " + name);
            }

            var tree = CSharpSyntaxTree.ParseText(linksSource.Text, path: linksSource.Path);
            var root = tree.GetRoot();
            if (root.ContainsDirectives || tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
                return Fail("Expected parsable C# without directives.");
            MethodDeclarationSyntax Method(string name, string returnType)
            {
                var methods = root.DescendantNodes().OfType<MethodDeclarationSyntax>()
                    .Where(m => m.Identifier.ValueText == name &&
                        m.Parent is ClassDeclarationSyntax c && c.Identifier.ValueText == className).ToArray();
                if (methods.Length != 1) throw new InvalidOperationException("Expected one " + name + " override.");
                var method = methods[0];
                if (method.Body == null || method.AttributeLists.Count != 0 || method.ParameterList.Parameters.Count != 0 ||
                    !method.Modifiers.Any(m => m.IsKind(SyntaxKind.OverrideKeyword)) || method.ReturnType.ToString() != returnType)
                    throw Unsupported(method, "Unsupported " + name + " signature");
                return method;
            }
            var globalMethod = Method("getGlobalExplanations", "Explanation[]");
            var configure = Method("configureObjectLinks", "void");

            ExpressionSyntax Ungroup(ExpressionSyntax e)
            {
                while (e is ParenthesizedExpressionSyntax p) e = p.Expression;
                return e;
            }
            string Id(ExpressionSyntax expression) => Ungroup(expression) is IdentifierNameSyntax id
                ? id.Identifier.ValueText : throw Unsupported(expression, "Expected identifier reference");
            string Member(ExpressionSyntax expression, string member) =>
                Ungroup(expression) is MemberAccessExpressionSyntax access && access.Name.Identifier.ValueText == member
                    ? Id(access.Expression) : throw Unsupported(expression, "Expected ." + member + " reference");
            string RequireEntity(string name, Func<DslDeclaration,bool> accepts, SyntaxNode source)
            {
                if (!entities.TryGetValue(name, out var entity) || !accepts(entity))
                    throw Unsupported(source, "Unknown or incompatible entity '" + name + "'");
                return name;
            }
            bool IsExplanation(DslDeclaration d) => d is TextEntityDeclaration { Keyword: "explanation" };
            string Exp(ExpressionSyntax expression) => RequireEntity(Id(expression), IsExplanation, expression);
            string ExpId(ExpressionSyntax expression) => RequireEntity(Member(expression, "expId"), IsExplanation, expression);
            string ObjectId(ExpressionSyntax expression) => RequireEntity(Id(expression), d => d is ObjectDeclaration, expression);
            string GoalId(ExpressionSyntax expression) => RequireEntity(Id(expression), d => d is ObjectiveDeclaration, expression);
            string[] ArrayItems(ExpressionSyntax expression, Func<ExpressionSyntax,string> read)
            {
                if (Ungroup(expression) is not CollectionExpressionSyntax collection ||
                    collection.Elements.Any(e => e is not ExpressionElementSyntax))
                    throw Unsupported(expression, "Expected explicit collection expression");
                var items = collection.Elements.Cast<ExpressionElementSyntax>().Select(e => read(e.Expression)).ToArray();
                if (items.Length == 0 || items.Distinct(StringComparer.Ordinal).Count() != items.Length)
                    throw Unsupported(expression, "Expected nonempty collection of distinct references");
                return items;
            }
            (string Type, string Name, ExpressionSyntax Initializer) Local(StatementSyntax statement)
            {
                if (statement is not LocalDeclarationStatementSyntax local || local.Modifiers.Count != 0 ||
                    local.Declaration.Variables.Count != 1 || local.Declaration.Variables[0].Initializer?.Value is not { } value)
                    throw Unsupported(statement, "Expected one initialized local declaration");
                return (local.Declaration.Type.ToString(), local.Declaration.Variables[0].Identifier.ValueText, value);
            }
            ExpressionSyntax[] Args(InvocationExpressionSyntax call, int count)
            {
                if (call.ArgumentList.Arguments.Count != count ||
                    call.ArgumentList.Arguments.Any(a => a.NameColon != null || a.RefKindKeyword.RawKind != 0))
                    throw Unsupported(call, "Unexpected call arity or argument modifier");
                return call.ArgumentList.Arguments.Select(a => a.Expression).ToArray();
            }
            bool IsCall(ExpressionSyntax expression, string name) =>
                expression is InvocationExpressionSyntax call && call.Expression is IdentifierNameSyntax id &&
                id.Identifier.ValueText == name && call.ArgumentList.Arguments.Count == 0;
            string Translated(ExpressionSyntax expression)
            {
                if (expression is not InvocationExpressionSyntax call || call.ArgumentList.Arguments.Count != 0 ||
                    call.Expression is not MemberAccessExpressionSyntax access || access.Name.Identifier.ValueText != "translatable" ||
                    access.Expression is not LiteralExpressionSyntax literal || !literal.IsKind(SyntaxKind.StringLiteralExpression))
                    throw Unsupported(expression, "Expected translated string literal");
                return literal.Token.ValueText;
            }
            string Quote(string value) => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, true);
            IEnumerable<ExpressionSyntax> Terms(ExpressionSyntax e, SyntaxKind op)
            {
                e = Ungroup(e);
                if (e is BinaryExpressionSyntax binary && binary.IsKind(op))
                {
                    foreach (var term in Terms(binary.Left, op)) yield return term;
                    foreach (var term in Terms(binary.Right, op)) yield return term;
                }
                else yield return e;
            }
            StatementSyntax SingleBody(StatementSyntax statement)
            {
                while (statement is BlockSyntax block && block.Statements.Count == 1) statement = block.Statements[0];
                return statement;
            }
            InvocationExpressionSyntax CallStatement(StatementSyntax statement)
            {
                if (SingleBody(statement) is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax call }) return call;
                throw Unsupported(statement, "Expected invocation statement");
            }
            void Same(SyntaxNode actual, SyntaxNode expected, string label)
            {
                if (!SyntaxFactory.AreEquivalent(actual, expected)) throw Unsupported(actual, label + " differs from supported pattern");
            }
            var globalStatements = globalMethod.Body!.Statements;
            if (globalStatements.Count != 2 || globalStatements[1] is not ReturnStatementSyntax { Expression: { } returnValue })
                return Fail("Expected global explanations getter with local collection and return.");
            var globalLocal = Local(globalStatements[0]);
            if (globalLocal.Type != "Explanation[]" || Id(returnValue) != globalLocal.Name)
                return Fail("Unexpected global explanations getter.");
            var globalMembers = ArrayItems(globalLocal.Initializer, Exp);

            var groups = new Dictionary<string,ExplanationGroupPlan>(StringComparer.Ordinal);
            var families = new Dictionary<string,string[]>(StringComparer.Ordinal);
            var registrationOrder = new List<string>();
            var familyRegistrations = new List<string>();
            var plans = new Dictionary<string,ExplanationEntityPlan>(StringComparer.Ordinal);
            var generalRules = new List<(string Explanation,string[] Exceptions)>();
            string? defaultGroup = null;
            ExplanationEntityPlan Plan(string target)
            {
                if (!plans.TryGetValue(target, out var plan)) plans.Add(target, plan = new ExplanationEntityPlan());
                return plan;
            }
            string Group(ExpressionSyntax expression)
            {
                var name = Id(expression);
                if (!groups.ContainsKey(name)) throw Unsupported(expression, "Unknown explanation group '" + name + "'");
                return name;
            }
            string Family(ExpressionSyntax expression)
            {
                var name = Id(expression);
                if (!families.ContainsKey(name)) throw Unsupported(expression, "Unknown explanation family '" + name + "'");
                return name;
            }
            var sawGeneralExclusion = false;
            foreach (var statement in configure.Body!.Statements)
            {
                if (statement is LocalDeclarationStatementSyntax)
                {
                    var local = Local(statement);
                    if (entities.ContainsKey(local.Name) || groups.ContainsKey(local.Name) || families.ContainsKey(local.Name))
                        throw Unsupported(statement, "Duplicate or colliding link group");
                    if (local.Type == "Explanation[]")
                    {
                        var isGlobal = IsCall(local.Initializer, "getGlobalExplanations");
                        groups.Add(local.Name, new ExplanationGroupPlan(local.Name,
                            isGlobal ? globalMembers : ArrayItems(local.Initializer, Exp), isGlobal));
                    }
                    else if (local.Type == "LogicObj[]") families.Add(local.Name, ArrayItems(local.Initializer, ObjectId));
                    else throw Unsupported(statement, "Unsupported local link declaration type");
                    continue;
                }
                if (statement is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax call })
                {
                    if (call.Expression is IdentifierNameSyntax method)
                    {
                        switch (method.Identifier.ValueText)
                        {
                            case "registerExplanationGroup":
                            {
                                var args = Args(call, 2);
                                var group = groups[Group(args[0])];
                                if (group.Intro != null) throw Unsupported(call, "Duplicate explanation group registration");
                                group.Intro = Translated(args[1]);
                                registrationOrder.Add(group.Name);
                                break;
                            }
                            case "registerUseWithExplanationFamily":
                            {
                                var name = Family(Args(call, 1)[0]);
                                if (familyRegistrations.Contains(name, StringComparer.Ordinal))
                                    throw Unsupported(call, "Duplicate family registration");
                                familyRegistrations.Add(name);
                                break;
                            }
                            case "registerUseWithExplanationContext":
                            {
                                var args = Args(call, 5);
                                var target = ObjectId(args[0]);
                                if (args[1] is not ParenthesizedLambdaExpressionSyntax lambda ||
                                    lambda.ParameterList.Parameters.Count != 0 || lambda.Body is not ExpressionSyntax guard ||
                                    lambda.Modifiers.Count != 0)
                                    throw Unsupported(args[1], "Expected parameterless expression lambda");
                                var intro = args[3].IsKind(SyntaxKind.NullLiteralExpression) ? null : Translated(args[3]);
                                var family = Family(args[4]);
                                if (!familyRegistrations.Contains(family, StringComparer.Ordinal))
                                    throw Unsupported(call, "Context requires previously registered family");
                                Plan(target).Contexts.Add(new(family, Group(args[2]), guard, intro));
                                break;
                            }
                            default: throw Unsupported(call, "Unsupported configuration call");
                        }
                        continue;
                    }
                    if (call.Expression is MemberAccessExpressionSyntax access && access.Name.Identifier.ValueText == "Add")
                    {
                        var dictionary = Id(access.Expression);
                        var isObjective = dictionary == "explanationsToExcludeOfObjective";
                        if (!isObjective && dictionary != "explanationsToExcludeOfLo")
                            throw Unsupported(call, "Unsupported exclusion dictionary");
                        if (isObjective && sawGeneralExclusion)
                            throw Unsupported(call, "Specific objective exclusions must precede general rules");
                        var args = Args(call, 2);
                        var target = RequireEntity(Member(args[0], isObjective ? "serId" : "loId"),
                            d => isObjective ? d is ObjectiveDeclaration : d is ObjectDeclaration, args[0]);
                        var plan = Plan(target);
                        if (plan.Exclusions.Count != 0) throw Unsupported(call, "Duplicate explicit exclusion registration");
                        plan.Exclusions.AddRange(ArrayItems(args[1], ExpId));
                        continue;
                    }
                    throw Unsupported(call, "Unsupported configuration invocation");
                }
                if (statement is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assignment } &&
                    assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) &&
                    assignment.Left is MemberAccessExpressionSyntax property)
                {
                    var name = Id(property.Expression);
                    if (!entities.TryGetValue(name, out var entity)) throw Unsupported(property, "Unknown assignment target");
                    var plan = Plan(name);
                    switch (property.Name.Identifier.ValueText)
                    {
                        case "CustomExplanations":
                            if (entity is not (ObjectDeclaration or ObjectiveDeclaration) || plan.Custom != null)
                                throw Unsupported(assignment, "Invalid or duplicate CustomExplanations assignment");
                            plan.Custom = Group(assignment.Right); break;
                        case "CustomExplanationsIntro":
                        case "CustomExplanationsFailureTemplate":
                            var prop = property.Name.Identifier.ValueText;
                            if (entity is not (ObjectDeclaration or ObjectiveDeclaration) || plan.Texts.ContainsKey(prop))
                                throw Unsupported(assignment, "Invalid or duplicate explanation text assignment");
                            var existing = entity is ObjectDeclaration o ? o.Properties.Select(p => p.Name) :
                                ((ObjectiveDeclaration)entity).Properties.Select(p => p.Name);
                            if (existing.Contains(prop, StringComparer.Ordinal))
                                throw Unsupported(assignment, "Cannot overwrite existing static explanation text property");
                            plan.Texts.Add(prop, Translated(assignment.Right)); break;
                        case "Continuations":
                            if (entity is not TextEntityDeclaration { Keyword: "explanation-with-cont" } || plan.Continuations != null)
                                throw Unsupported(assignment, "Invalid or duplicate Continuations assignment");
                            plan.Continuations = Group(assignment.Right); break;
                        case "tiCorrectExplanation":
                            if (defaultGroup != null || entity is not TextEntityDeclaration { Keyword: "text-input" } || plan.Correct != null)
                                throw Unsupported(assignment, "Invalid, late or duplicate correct explanation assignment");
                            plan.Correct = Exp(assignment.Right); break;
                        default: throw Unsupported(assignment, "Unsupported entity link assignment");
                    }
                    continue;
                }
                if (statement is ForEachStatementSyntax loop && loop.Type.ToString() == "var" &&
                    SingleBody(loop.Statement) is IfStatementSyntax conditional && conditional.Else == null)
                {
                    var v = loop.Identifier.ValueText;
                    if (IsCall(loop.Expression, "getAllObjectives"))
                    {
                        sawGeneralExclusion = true;
                        var exceptions = new List<string>();
                        foreach (var term in Terms(conditional.Condition, SyntaxKind.LogicalAndExpression))
                        {
                            if (term is not BinaryExpressionSyntax ne || !ne.IsKind(SyntaxKind.NotEqualsExpression) || Id(ne.Left) != v)
                                throw Unsupported(term, "Expected objective inequality exception");
                            exceptions.Add(GoalId(ne.Right));
                        }
                        if (exceptions.Distinct(StringComparer.Ordinal).Count() != exceptions.Count ||
                            SingleBody(conditional.Statement) is not IfStatementSyntax contains || contains.Else == null)
                            throw Unsupported(conditional, "Expected exclusion dictionary update");
                        var append = CallStatement(contains.Statement);
                        var exp = ExpId(Args(append, 1)[0]);
                        Same(contains.Condition, SyntaxFactory.ParseExpression("explanationsToExcludeOfObjective.ContainsKey(" + v + ".serId)"), "Dictionary check");
                        Same(append, SyntaxFactory.ParseExpression("explanationsToExcludeOfObjective[" + v + ".serId].Add(" + exp + ".expId)"), "Dictionary append");
                        Same(CallStatement(contains.Else.Statement), SyntaxFactory.ParseExpression(
                            "explanationsToExcludeOfObjective.Add(" + v + ".serId, [" + exp + ".expId])"), "Dictionary insertion");
                        if (generalRules.Any(x => x.Explanation == exp)) throw Unsupported(loop, "Duplicate general exclusion");
                        generalRules.Add((exp, exceptions.ToArray()));
                        continue;
                    }
                    if (IsCall(loop.Expression, "getAllTextInputs"))
                    {
                        if (defaultGroup != null) throw Unsupported(loop, "Duplicate text-input default");
                        Same(conditional.Condition, SyntaxFactory.ParseExpression(v + ".tiCorrectExplanation != null"), "Text-input default guard");
                        if (SingleBody(conditional.Statement) is not ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax set })
                            throw Unsupported(conditional, "Expected text-input default assignment");
                        defaultGroup = Group(set.Right);
                        Same(set, SyntaxFactory.ParseExpression(v + ".tiVisibleExplanations = " + defaultGroup), "Text-input default assignment");
                        continue;
                    }
                }
                throw Unsupported(statement, "Unsupported configuration statement");
            }
            if (groups.Values.Count(g => g.Global) != 1 ||
                !groups.Values.Where(g => g.Intro != null).Select(g => g.Name).SequenceEqual(registrationOrder, StringComparer.Ordinal) ||
                !families.Keys.SequenceEqual(familyRegistrations, StringComparer.Ordinal))
                return Fail("Group/family registration count or order differs from declaration order.");
            if (plans.Values.Any(p => p.Texts.Count != 0 && p.Custom == null))
                return Fail("Explanation text assignments require an accompanying custom group.");

            var globals = new StringBuilder().Append("world ").AppendLine(parsed[0].Document.WorldId).AppendLine();
            foreach (var group in groups.Values)
            {
                globals.Append("exp-group ").Append(group.Name).AppendLine(":");
                if (group.Global) globals.AppendLine("    global = true");
                if (group.Intro != null) globals.Append("    intro = ").AppendLine(Quote(group.Intro));
                foreach (var member in group.Members) globals.Append("    ").AppendLine(member);
                globals.AppendLine("end").AppendLine();
            }
            foreach (var family in families)
            {
                globals.Append("exp-family ").Append(family.Key).AppendLine(":");
                foreach (var member in family.Value) globals.Append("    ").AppendLine(member);
                globals.AppendLine("end").AppendLine();
            }
            foreach (var rule in generalRules)
            {
                globals.Append("exclude-exp-from-objectives ").Append(rule.Explanation).AppendLine(":");
                foreach (var exception in rule.Exceptions) globals.Append("    except ").AppendLine(exception);
                globals.AppendLine("end").AppendLine();
            }
            if (defaultGroup != null) globals.Append("default-text-input-exp-group ").AppendLine(defaultGroup);
            var globalsText = globals.ToString();
            var parsedGlobals = DslParser.Parse(new DslSource("ExplanationGroups.seg", globalsText));
            if (parsedGlobals.Diagnostics.Count != 0) return Fail("Explanation groups failed to parse: " +
                string.Join("; ", parsedGlobals.Diagnostics.Take(5).Select(d => d.Message)));
            string? Literal(DslExpression? value) => value == null ? null :
                DslRoomSemantics.TryGetString(value, out var literal) ? DslLiteralSemantics.Decode(literal) :
                    throw new InvalidOperationException("Expected string in round-trip declaration.");
            bool NamesEqual(IEnumerable<IdentifierExpression> actual, IEnumerable<string> expected) =>
                actual.Select(x => x.Name).SequenceEqual(expected, StringComparer.Ordinal);
            var actualGroups = parsedGlobals.Document.Declarations.OfType<ExpGroupDeclaration>().ToArray();
            var actualFamilies = parsedGlobals.Document.Declarations.OfType<ExpFamilyDeclaration>().ToArray();
            var actualRules = parsedGlobals.Document.Declarations.OfType<ExpObjectiveExclusionDeclaration>().ToArray();
            var actualDefault = parsedGlobals.Document.Declarations.OfType<DefaultTextInputExpGroupDeclaration>().SingleOrDefault();
            if (actualGroups.Length != groups.Count || actualFamilies.Length != families.Count ||
                actualRules.Length != generalRules.Count || actualDefault?.Group.Name != defaultGroup)
                return Fail("Global explanation link count changed.");
            foreach (var (group, actual) in groups.Values.Zip(actualGroups, (g,a) => (g,a)))
                if (group.Name != actual.Name || group.Global != actual.Global || group.Intro != Literal(actual.Intro) ||
                    !NamesEqual(actual.Members, group.Members)) return Fail("Group round-trip mismatch: " + group.Name);
            foreach (var (family, actual) in families.Zip(actualFamilies, (g,a) => (g,a)))
                if (family.Key != actual.Name || !NamesEqual(actual.Members, family.Value)) return Fail("Family round-trip mismatch: " + family.Key);
            foreach (var (rule, actual) in generalRules.Zip(actualRules, (g,a) => (g,a)))
                if (rule.Explanation != actual.Explanation.Name || !NamesEqual(actual.Exceptions, rule.Exceptions))
                    return Fail("General exclusion round-trip mismatch.");

            var files = new Dictionary<string,string>(StringComparer.Ordinal) { ["ExplanationGroups.seg"] = globalsText };
            for (var i = 0; i < entitySources.Count; i++)
            {
                var source = entitySources[i];
                var before = parsed[i].Document.Declarations;
                var text = new StringBuilder(source.Text);
                var newline = source.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                foreach (var declaration in before.Where(d => EntityName(d) is { } name && plans.ContainsKey(name))
                    .OrderByDescending(d => d switch { ObjectDeclaration o => o.EndSpan.Start, ObjectiveDeclaration o => o.EndSpan.Start,
                        TextEntityDeclaration t => t.EndSpan.Start, _ => 0 }))
                {
                    var name = EntityName(declaration)!;
                    var plan = plans[name];
                    var end = declaration switch { ObjectDeclaration o => o.EndSpan, ObjectiveDeclaration o => o.EndSpan,
                        TextEntityDeclaration t => t.EndSpan, _ => throw new InvalidOperationException("Unexpected entity") };
                    var lineStart = source.Text.LastIndexOf('\n', Math.Max(0, end.Start - 1)) + 1;
                    if (source.Text.Substring(lineStart, end.Start - lineStart).Trim().Length != 0)
                        return Fail("Expected entity end on its own line.");
                    var block = new StringBuilder().AppendLine();
                    if (plan.Custom != null) block.Append("    CustomExplanations = ").AppendLine(plan.Custom);
                    foreach (var prop in plan.Texts) block.Append("    ").Append(prop.Key).Append(" = ").AppendLine(Quote(prop.Value));
                    foreach (var excluded in plan.Exclusions) block.Append("    exclude-exp ").AppendLine(excluded);
                    if (plan.Continuations != null) block.Append("    Continuations = ").AppendLine(plan.Continuations);
                    if (plan.Correct != null) block.Append("    tiCorrectExplanation = ").AppendLine(plan.Correct);
                    foreach (var context in plan.Contexts)
                    {
                        block.Append("    exp-context ").Append(context.Family).AppendLine(":");
                        block.AppendLine(FormatCondition(context.Guard, "        when ", "            ", ""));
                        block.Append("        group = ").AppendLine(context.Group);
                        if (context.Intro != null) block.Append("        intro = ").AppendLine(Quote(context.Intro));
                        block.AppendLine("    end");
                    }
                    text.Insert(lineStart, block.ToString().Replace("\r\n", "\n").Replace("\n", newline));
                }
                var output = text.ToString();
                var roundTrip = DslParser.Parse(new DslSource(source.Path, output));
                if (roundTrip.Diagnostics.Count != 0 || roundTrip.Document.Declarations.Count != before.Count)
                    return Fail("Migrated SEG failed to parse: " + source.Path + " " +
                        string.Join("; ", roundTrip.Diagnostics.Take(5).Select(d => d.Message)));
                for (var j = 0; j < before.Count; j++)
                {
                    var original = before[j];
                    var actual = roundTrip.Document.Declarations[j];
                    var name = EntityName(original);
                    if (name == null || !plans.TryGetValue(name, out var plan))
                    {
                        if (SegDocumentMerger.Canonical(original) != SegDocumentMerger.Canonical(actual))
                            return Fail("Unrelated SEG declaration changed.");
                        continue;
                    }
                    bool TextMatches(IEnumerable<(string Name,DslExpression Value)> properties)
                    {
                        var added = properties.Where(p => plan.Texts.ContainsKey(p.Name)).ToArray();
                        return added.Length == plan.Texts.Count && added.All(p => Literal(p.Value) == plan.Texts[p.Name]);
                    }
                    DslDeclaration stripped;
                    switch (actual)
                    {
                        case ObjectDeclaration o:
                            if (o.CustomExplanations?.Name != plan.Custom || !NamesEqual(o.ExcludedExplanations, plan.Exclusions) ||
                                o.ExplanationContexts.Count != plan.Contexts.Count || !TextMatches(o.Properties.Select(p => (p.Name,p.Value))))
                                return Fail("Object link mismatch: " + name);
                            for (var k = 0; k < plan.Contexts.Count; k++)
                            {
                                var a = o.ExplanationContexts[k]; var e = plan.Contexts[k];
                                if (a.Family.Name != e.Family || a.Group?.Name != e.Group || Literal(a.Intro) != e.Intro ||
                                    a.Condition == null || !MigrationVerifier.CompareAspectCondition(e.Guard, a.Condition))
                                    return Fail("Object context mismatch: " + name);
                            }
                            stripped = o with { CustomExplanations = null, ExcludedExplanations = Array.Empty<IdentifierExpression>(),
                                ExplanationContexts = Array.Empty<ExpContextBlock>(), Properties = o.Properties.Where(p => !plan.Texts.ContainsKey(p.Name)).ToArray() };
                            break;
                        case ObjectiveDeclaration o:
                            if (o.CustomExplanations?.Name != plan.Custom || !NamesEqual(o.ExcludedExplanations, plan.Exclusions) ||
                                !TextMatches(o.Properties.Select(p => (p.Name,p.Value))))
                                return Fail("Objective link mismatch: " + name);
                            stripped = o with { CustomExplanations = null, ExcludedExplanations = Array.Empty<IdentifierExpression>(),
                                Properties = o.Properties.Where(p => !plan.Texts.ContainsKey(p.Name)).ToArray() };
                            break;
                        case TextEntityDeclaration t:
                            if (t.Continuations?.Name != plan.Continuations || t.CorrectExplanation?.Name != plan.Correct)
                                return Fail("Text entity link mismatch: " + name);
                            stripped = t with { Continuations = null, CorrectExplanation = null };
                            break;
                        default: return Fail("Unexpected migrated entity type.");
                    }
                    if (SegDocumentMerger.Canonical(original) != SegDocumentMerger.Canonical(stripped))
                        return Fail("Existing entity metadata changed: " + name);
                }
                files.Add(Path.GetFileName(source.Path), output);
            }
            // Keep historical comments byte-for-byte (apart from line endings)
            // in the original file. They may describe an entire configuration
            // phase or disabled rules, and need not be reassigned to an entity.
            var removed = new[] { globalMethod, configure };
            var residual = new StringBuilder(linksSource.Text);
            bool Comment(SyntaxTrivia t) => IsComment(t) || t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) ||
                t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia);
            foreach (var method in removed.OrderByDescending(m => m.SpanStart))
            {
                var detached = new StringBuilder();
                foreach (var trivia in method.DescendantTrivia(descendIntoTrivia: false).Where(t =>
                    Comment(t) && t.SpanStart >= method.SpanStart && t.Span.End <= method.Span.End))
                {
                    detached.Append(trivia.ToFullString());
                    if (!trivia.ToFullString().EndsWith("\n", StringComparison.Ordinal)) detached.AppendLine();
                }
                residual.Remove(method.SpanStart, method.Span.Length).Insert(method.SpanStart, detached.ToString());
            }
            var residualTree = CSharpSyntaxTree.ParseText(residual.ToString(), path: linksSource.Path);
            var withoutMethods = root.RemoveNodes(removed, SyntaxRemoveOptions.KeepNoTrivia);
            if (residualTree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) ||
                withoutMethods == null || !SyntaxFactory.AreEquivalent(withoutMethods, residualTree.GetRoot()))
                return Fail("Residual C# member equivalence failed.");
            IEnumerable<string> Comments(SyntaxNode node) => node.DescendantTrivia(descendIntoTrivia: false).Where(Comment)
                .Select(t => t.ToFullString().Replace("\r\n", "\n")).OrderBy(x => x, StringComparer.Ordinal);
            if (!Comments(root).SequenceEqual(Comments(residualTree.GetRoot()), StringComparer.Ordinal))
                return Fail("Comment ownership audit failed.");
            return new(files, residual.ToString(), groups.Count, families.Count, plans.Values.Sum(p => p.Contexts.Count),
                plans.Values.Count(p => p.Custom != null),
                plans.Where(x => entities[x.Key] is ObjectDeclaration).Sum(x => x.Value.Exclusions.Count),
                plans.Where(x => entities[x.Key] is ObjectiveDeclaration).Sum(x => x.Value.Exclusions.Count),
                plans.Values.Count(p => p.Continuations != null), plans.Values.Count(p => p.Correct != null),
                generalRules.Count, defaultGroup == null ? 0 : 1, Array.Empty<MigrationDiagnostic>());
        }
        catch (InvalidOperationException ex) { return Fail(ex.Message); }
    }
}
