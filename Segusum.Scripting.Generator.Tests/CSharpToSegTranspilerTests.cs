using System;
using System.IO;
using System.Linq;
using Segusum.Scripting.Core;
using Segusum.Scripting.Tooling;

namespace Segusum.Scripting.Generator.Tests;

public sealed class CSharpToSegTranspilerTests
{
    [Fact]
    public void WorldStatePreviewMovesOnlySafePrivateStateAndStartState()
    {
        const string csharp = """
            class World
            {
                private bool ready;
                int count = 2;
                DateTime timestamp = default(DateTime);
                public bool debug;
                private DateTime? nowOverrideForTests;
                public override void setStartState()
                {
                    ready = true;
                    if (count > 0) { count++; }
                }
                private void Retained() { }
            }
            """;
        var migration = CSharpToSegTranspiler.MigrateWorldState("world.cs", csharp, "game");
        Assert.True(migration.Succeeded, string.Join("; ", migration.Diagnostics.Select(d => d.Reason)));
        Assert.Equal(new[] { "ready", "count", "timestamp" }, migration.Fields);
        Assert.True(migration.StartStateMigrated);
        Assert.Contains("state ready: bool", migration.SegText);
        Assert.Contains("state count: int = 2", migration.SegText);
        Assert.Contains("state timestamp: DateTime", migration.SegText);
        Assert.Contains("start-state:", migration.SegText);
        Assert.DoesNotContain("private bool ready;", migration.RemainingCSharp);
        Assert.DoesNotContain("setStartState()", migration.RemainingCSharp);
        Assert.Contains("public bool debug;", migration.RemainingCSharp);
        Assert.Contains("nowOverrideForTests", migration.RemainingCSharp);
        Assert.Contains("Retained()", migration.RemainingCSharp);
        Assert.Empty(DslParser.Parse(new DslSource("state.seg", migration.SegText)).Diagnostics);
    }

    [Fact]
    public void ExpressionEmitterPreservesLiteralTokenAndBooleanStructure()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { if (ready && !blocked) { dial(partner, \"[[translation]] ! &&\"); } }); } }");
        Assert.Contains("partner: [[translation]] ! &&", result.Text, StringComparison.Ordinal);
        Assert.Contains("if (ready and (not blocked)):", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void HandlerInputParameterNamesAreNormalizedToCanonicalSegInput()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { useInput(i); var keep = i.chosenText; }); } } ");

        Assert.Contains("useInput e", result.Text, StringComparison.Ordinal);
        Assert.Contains("var keep = e.chosenText", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("useInput i", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void MakesNoSenseIsEmittedAsOrdinaryHandlerInputPropertyAssignment()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: e => { e.makesNoSenseAtThisTime = true; }); } } ");

        Assert.Contains("e.makesNoSenseAtThisTime = true", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("makes-no-sense", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void AnyPredicateUsesExistingExistsQuerySyntax()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { if (values.Any(x => x.notSeenRecently(30))) { foo(); } }); } }");
        Assert.Contains("exists [from values x where (x.notSeenRecently 30)]", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void ExplicitSyntaxEmissionParsesWithProductionParser()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: e => { refresh(); var r = getRoom(); changeRoom(getRoom()); if (ready && check(r)) { foo(flag: true, value: getRoom()); } }); } }";
        var result = CSharpToSegTranspiler.Transpile("explicit.cs", source);
        Assert.Contains("refresh ()", result.Text, StringComparison.Ordinal);
        Assert.Contains("var r = getRoom ()", result.Text, StringComparison.Ordinal);
        Assert.Contains("changeRoom (getRoom)", result.Text, StringComparison.Ordinal);
        Assert.Contains("if (ready and (check r)):", result.Text, StringComparison.Ordinal);
        Assert.Contains("foo flag=true value=(getRoom)", result.Text, StringComparison.Ordinal);
        Assert.Empty(DslParser.Parse(new DslSource("explicit.seg", result.Text)).Diagnostics);
    }

    [Fact]
    public void NestedCallArgumentsAreParenthesizedForMlApplication()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { outer(inner(a)); outer(inner(a), b); }); } }");
        Assert.Contains("outer (inner a)", result.Text, StringComparison.Ordinal);
        Assert.Contains("outer (inner a) b", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void VerbatimStringArgumentsBecomeValidSegStringsWithoutChangingContent()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { narImg(\"...\", @\"img/sample-instrument.png\"); }); } }");
        Assert.Contains("narImg \"...\" \"img/sample-instrument.png\"", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("@\"img/sample-instrument.png\"", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeNarrationCallsKeepAllArgumentsOnTheNormalCallPath()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addRoomChangedHandler(roomA, i => { narRoom(\"...\", roomWorkshop, false, alsoShowGraphicsInTextMode: true); narImg(\"...\", \"img/a.png\", alsoShowGraphicsInTextMode: true); }); } }");
        Assert.Contains("narRoom \"...\" roomWorkshop false alsoShowGraphicsInTextMode=true", result.Text, StringComparison.Ordinal);
        Assert.Contains("narImg \"...\" \"img/a.png\" alsoShowGraphicsInTextMode=true", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void UninitializedPrimitiveLocalsUseSafeSegDefaults()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: e => { bool ready; int count; string text; foo(ready, count, text); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Contains("var ready: bool = false", result.Text, StringComparison.Ordinal);
        Assert.Contains("var count: int = 0", result.Text, StringComparison.Ordinal);
        Assert.Contains("var text: string = null", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("var ready: bool = null", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("var count: int = null", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void CombineExplanationDoesNotBecomePhrase()
    {
        const string source = "class W { void M() { addHandlerCombine(a, b, explanation: ex, fullSentenceUntransl: \"use a on b\".translatable(), handler: e => { foo(); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Contains("phrase \"use a on b\"", result.Text, StringComparison.Ordinal);
        Assert.Contains("exp ex", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("phrase ex", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void NarTextUsesColonSyntaxAndNarrativeLayout()
    {
        const string source = "class W { void M() { addRoomChangedHandler(roomA, i => { foo(); narText(\"Un'ora dopo...\"); narRoom(\"La stanza\", roomA, false); narImg(\"Testo\", \"img/a.png\", alsoShowGraphicsInTextMode: true); bar(); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        var text = result.Text.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("nar: Un'ora dopo...", text, StringComparison.Ordinal);
        Assert.Contains("narRoom \"La stanza\" roomA false", text, StringComparison.Ordinal);
        Assert.Contains("narImg \"Testo\" \"img/a.png\" alsoShowGraphicsInTextMode=true", text, StringComparison.Ordinal);
        AssertNarrativeHasOneBlankLineAround(text, "nar: Un'ora dopo...");
        AssertNarrativeHasOneBlankLineAround(text, "narRoom \"La stanza\"");
        AssertNarrativeHasOneBlankLineAround(text, "narImg \"Testo\"");
        Assert.Empty(DslParser.Parse(new DslSource("generated.seg", text)).Diagnostics);
    }

    [Fact]
    public void TopLevelDeclarationsHaveExactlyOneBlankLineBetweenThem()
    {
        const string source = """
            class W
            {
                void M()
                {
                    addHandlerUseHere(a, handler: e => { Helper(); });
                    addHandlerCombine(a, b, "combine", handler: e => { foo(); });
                    addHandlerUseFor(c, d, "use-for", handler: e => { bar(); });
                    addHandlerPickUp(e, handler: i => { baz(); });
                }

                private void Helper()
                {
                    qux();
                }
            }
            """;

        var first = CSharpToSegTranspiler.Transpile("x.cs", source);
        var second = CSharpToSegTranspiler.Transpile("x.cs", source);
        var text = first.Text.Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Contains("end\n\ncombine a with b:", text, StringComparison.Ordinal);
        Assert.Contains("end\n\nuse c for d:", text, StringComparison.Ordinal);
        Assert.Contains("end\n\npickup e:", text, StringComparison.Ordinal);
        Assert.Contains("end\n\ndef Helper:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\n\n\n", text, StringComparison.Ordinal);
        Assert.Equal(text, second.Text.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Empty(DslParser.Parse(new DslSource("generated.seg", text)).Diagnostics);
    }

    [Fact]
    public void ConsecutiveAddBlocksMayOmitIntermediateEnd()
    {
        const string source = "world game\nroom-changed roomA:\n    var cyc = new-cycle\n    add cyc cidA\n        when true\n        foo ()\n    add cyc cidB\n        when true\n        bar ()\n    add cyc cidC\n        when true\n        baz ()\n    end\nend\n";
        var parsed = DslParser.Parse(new DslSource("adds.seg", source));
        Assert.Empty(parsed.Diagnostics);
        var room = Assert.IsType<HandlerDeclaration>(parsed.Document.Declarations.Single());
        Assert.Equal(4, room.Body.Count);
        Assert.Equal(3, room.Body.OfType<AddCycleElementStatement>().Count());
    }

    [Fact]
    public void LongReturnExpressionWrapsAtLogicalAstNodes()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { Check(); }); } private bool Check() { return a || b && c && d && e; } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        var text = result.Text.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("ret (a or b and c and d and e)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TopLevelDefinitionsHaveExactlyOneBlankLineBetweenThem()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { Foo(); Bar(); }); } private bool Foo() { return true; } private bool Bar() { return false; } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        var text = result.Text.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("end\n\ndef Bar", text, StringComparison.Ordinal);
        Assert.DoesNotContain("end\n\n\ndef", text, StringComparison.Ordinal);
    }

    private static void AssertNarrativeHasOneBlankLineAround(string text, string marker)
    {
        var line = text.Split('\n').ToList();
        var index = line.FindIndex(x => x.Contains(marker, StringComparison.Ordinal));
        Assert.True(index > 0 && line[index - 1].Length == 0, text);
        Assert.True(index + 1 < line.Count && line[index + 1].Length == 0, text);
        Assert.True(index < 2 || line[index - 2].Length != 0, text);
        Assert.True(index + 2 >= line.Count || line[index + 2].Length != 0, text);
    }

    [Fact]
    public void ConditionalExpressionIsEmittedAsSegExpression()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { var protag = partner.isInCurParty() ? partner : player; protag = ifReady ? partner : player; foo(partner.isInCurParty() ? partner : player); }); } }");
        Assert.Contains("var protag = if (partner.isInCurParty) then partner else player", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void ExistingCycleFluentChainIsEmittedInSourceOrder()
    {
        const string source = "class W { void M() { addRoomChangedHandler(roomA, e => { cyc.addToCycle(fix2, x => x.notSeenRecently(2), x => { if (ready) { dial(partner, \"[[translation]]\"); } }).addToCycle(fix3, x => x.notSeenRecently(3), x => { timestamp = DateTime.Now; }); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true);
        Assert.True(result.Text.IndexOf("add cyc fix2", StringComparison.Ordinal) < result.Text.IndexOf("add cyc fix3", StringComparison.Ordinal), result.Text);
        Assert.Contains("[[translation]]", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("Unsupported C# call: addToCycle", StringComparison.Ordinal));
    }

    [Fact]
    public void ExistingCycleFluentChainAssignedBackToCycleIsFlattened()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addRoomChangedHandler(roomA, e => { cyc = cyc.addToCycle(fix2, x => true, x => { foo(); }).addToCycle(fix3, x => true, x => { bar(); }); }); } }");
        Assert.Contains("add cyc fix2", result.Text, StringComparison.Ordinal);
        Assert.Contains("add cyc fix3", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("Unsupported C# call: addToCycle", StringComparison.Ordinal));
    }

    [Fact]
    public void ConsecutiveExistingCycleAddsOmitIntermediateEnd()
    {
        const string source = "class W { void M() { addRoomChangedHandler(roomA, e => { cyc.addToCycle(cidA, x => true, x => { foo(); }); cyc.addToCycle(cidB, x => true, x => { bar(); }); cyc.addToCycle(cidC, x => true, x => { baz(); }); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Contains("add cyc cidA", result.Text, StringComparison.Ordinal);
        Assert.Contains("add cyc cidB", result.Text, StringComparison.Ordinal);
        Assert.Contains("add cyc cidC", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("foo\n    end\n    add cyc cidB", result.Text.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void RandomNextModuloUsesExistingRandomExpression()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addRoomChangedHandler(roomA, e => { if (rand.Next() % 2 == 0) { foo(); } }); } }");
        Assert.Contains("if ((random 2) == 0):", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void LocalFunctionIsLiftedToTopLevelDef()
    {
        const string source = "class W { void beforeRoomChangeManual() { double timeUntilSampleEvent() { return 5; } if (timeUntilSampleEvent() > 0) { foo(); } } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true, "beforeRoomChangeManual");
        Assert.Contains("def timeUntilSampleEvent ret double:", result.Text, StringComparison.Ordinal);
        Assert.Contains("if ((timeUntilSampleEvent) > 0):", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("LocalFunctionStatement", StringComparison.Ordinal));
    }

    [Fact]
    public void LocalFunctionCapturesBecomeExplicitDefParameters()
    {
        const string source = "class W { void beforeRoomChangeManual() { int delay = 5; int helper() { return delay; } if (helper() > 0) { foo(); } } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true, "beforeRoomChangeManual");
        Assert.Contains("def helper delay: int ret int:", result.Text, StringComparison.Ordinal);
        Assert.Contains("if ((helper delay) > 0):", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("LocalFunctionStatement", StringComparison.Ordinal));
    }

    [Fact]
    public void AfterActionExecutedRemainsPartialUntilItHasASemanticVerifier()
    {
        const string source = "class W { void afterActionExecutedCSharp() { dial(partner, \"Test\"); } }";
        var result = CSharpToSegTranspiler.Transpile("after-action.cs", source, true);

        var unit = Assert.Single(result.Units, x => x.Id == "afterActionExecutedCSharp");
        Assert.Equal(MigrationUnitStatus.Partial, unit.Status);
        Assert.Contains(unit.Diagnostics, x => x.Reason == "special handler round-trip is not yet certifiable");
    }

    [Fact]
    public void BeforeRoomChangeUsesItsRealSemanticVerifier()
    {
        const string source = "class W { void beforeRoomChangeManual(Room from, Room to, WalkPath segment, WalkPath path, BeforeRoomChangeInput e) { dial(partner, \"Test\"); } }";
        var result = CSharpToSegTranspiler.Transpile("before-room.cs", source, true, "beforeRoomChangeManual");

        var unit = Assert.Single(result.Units, x => x.Id == "beforeRoomChangeManual");
        Assert.Equal(MigrationUnitStatus.Translated, unit.Status);
        Assert.DoesNotContain(unit.Diagnostics, x => x.Reason.Contains("special handler round-trip", StringComparison.Ordinal));
    }

    [Fact]
    public void GeneralModuloExpressionIsEmittedWithNumericPrecedence()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addRoomChangedHandler(roomA, e => { var ra = rand.Next() % 3; if (ra % 2 == 0) { foo(); } }); } }");
        var normalized = result.Text.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("var ra = (rand.Next) % 3", normalized, StringComparison.Ordinal);
        Assert.Contains("if (ra % 2 == 0):", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void DialogueFormattingRemovesOnlyDialogueQuotes()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { dial(player, \"Oh, certo![[right, right.]]\"); }); } }");
        Assert.Contains("player: Oh, certo![[right, right.]]", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("player: \"", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void LongConditionsAreFormattedStructurallyWithParenthesesPreserved()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addRoomChangedHandler(roomA, input => { if (a && (b || c) && d && e) { foo(); } }); } }");
        var normalized = result.Text.Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("if (a\n        and (b or c)\n        and d\n        and e):", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("generated SEG is not parsable", StringComparison.Ordinal));
    }

    [Fact]
    public void ThisExpressionIsEmittedAsCurrentInstance()
    {
        const string source = "class W { void M() { addRoomChangedHandler(roomA, e => { if (!CycleMemory.wouldSaySomethingNewAndImportant(cyc2, this, cidSampleAnnouncement)) { foo(); } }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Contains("CycleMemory.wouldSaySomethingNewAndImportant cyc2 this cidSampleAnnouncement", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("ThisExpression", StringComparison.Ordinal));
    }

    [Fact]
    public void LayoutUsesFourSpaceIndentationAndOneBlankLineBeforeEveryDialogue()
    {
        const string source = "class W { void M() { addRoomChangedHandler(roomA, e => { if (a && b && c) { foo(); dial(player, \"Uno\"); dial(partner, \"Due\"); dial(player, \"Tre\"); } }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        var lines = result.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        foreach (var line in lines.Where(x => x.Trim().Length != 0))
            Assert.Equal(0, line.TakeWhile(char.IsWhiteSpace).Count() % 4);
        var dialogueIndexes = lines.Select((line, index) => (line, index)).Where(x => x.line.Contains(": Uno", StringComparison.Ordinal) || x.line.Contains(": Due", StringComparison.Ordinal) || x.line.Contains(": Tre", StringComparison.Ordinal)).Select(x => x.index).ToArray();
        Assert.Equal(3, dialogueIndexes.Length);
        foreach (var index in dialogueIndexes)
        {
            Assert.True(index > 0 && lines[index - 1].Length == 0, result.Text);
            Assert.True(index < 2 || lines[index - 2].Length != 0, result.Text);
            Assert.True(index + 1 < lines.Length && lines[index + 1].Length == 0, result.Text);
            Assert.True(index + 2 >= lines.Length || lines[index + 2].Length != 0, result.Text);
        }
    }

    [Fact]
    public void StructuralContinuationIndentationIsAlwaysFourSpaces()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, isPossibleNow: () => first && second && third, handler: e => { var cyc = startCycle(fx5, Importance.Important, Repeat.OnlyOnce, x => first && second && third, x => { using (namedCutScene(ncs, roomA)) { if (first && second && third) { dial(player, \"Ciao\"); } } }); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true);
        foreach (var line in result.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Where(x => x.Trim().Length != 0))
            Assert.Equal(0, line.TakeWhile(char.IsWhiteSpace).Count() % 4);
    }

    [Fact]
    public void ConditionHeadersHaveExactlyOneBlankLineBeforeTheirBodies()
    {
        const string source = "class W { void M() { addRoomChangedHandler(roomA, e => { var cyc = startCycle(fx5, x => first && second && third, x => { if (first && second && third) { foo(); } }); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        var normalized = result.Text.Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.Contains("when (first\n            and second\n            and third)\n\n", normalized, StringComparison.Ordinal);
        Assert.Contains("if (first\n            and second\n            and third):\n\n", normalized, StringComparison.Ordinal);
        Assert.DoesNotContain("\n\n\n", normalized, StringComparison.Ordinal);
    }

    [Fact]
    public void ShortConditionsRemainSingleLine()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addRoomChangedHandler(roomA, e => { if (ready && !blocked) { foo(); } }); } }");
        Assert.Contains("if (ready and (not blocked)):", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void CollectionExpressionUsesExistingListLiteralSyntax()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { var xs = [one, two, 3]; foo(xs); }); } }");
        Assert.Contains("var xs = [one, two, 3]", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void ExplicitArrayCreationUsesExistingListLiteralSyntax()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { foo(new Foo[] { a, b, c }); }); } }");
        Assert.Contains("foo [a, b, c]", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void ImplicitArrayCreationUsesExistingListLiteralSyntax()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { var xs = new[] { a, b, c }; foo(xs); }); } }");
        Assert.Contains("var xs = [a, b, c]", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void ForeachBecomesGenericForCollectionLoop()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { foreach (var obj in objects) { obj.putInRoom(room); } }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true);
        Assert.Contains("for obj in objects:", result.Text, StringComparison.Ordinal);
        Assert.Contains("obj.putInRoom room", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void EmptyListCreationUsesEmptySegListLiteral()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { var result = new List<string>(); result.Add(\"x\"); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true);
        Assert.Contains("var result: List<string> = []", result.Text, StringComparison.Ordinal);
        Assert.Contains("result.Add \"x\"", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void DistinctToArrayKeepsDistinctAndDropsOnlyMaterialization()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { var result = new[] { a, b, a }.Distinct().ToArray(); foo(result); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true);
        Assert.Contains("[a, b, a].Distinct", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("ToArray", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void GenericCollectionReturnAndHelperCallAreTranslated()
    {
        const string source = "using System.Collections.Generic; class W { private List<string> splitAndTrim(string value) { return new List<string>(); } private List<string> foo(string value) { return splitAndTrim(value); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true);
        Assert.Contains("def foo value: string ret List<string>", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void GenericCollectionHelperWithForeachIsTranslated()
    {
        const string source = "using System.Collections.Generic; class W { private List<string> splitAndTrim(string text) { var result = new List<string>(); foreach (var part in text.Split(' ')) result.Add(part.Trim()); return result; } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true);
        Assert.Contains("for part in (text.Split", result.Text, StringComparison.Ordinal);
        Assert.Contains("result.Add", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void EmptyListAndForeachAccumulatorAreTranslated()
    {
        const string source = "using System.Collections.Generic; class W { private List<string> foo(IEnumerable<string> objects) { var result = new List<string>(); foreach (var item in objects) result.Add(item); return result; } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true);
        Assert.Contains("var result: List<string> = []", result.Text, StringComparison.Ordinal);
        Assert.Contains("for item in objects:", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void StringSplitCanDriveCollectionLoop()
    {
        const string source = "class W { private void foo(string text) { foreach (var item in text.Split(' ')) useItem(item); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true);
        Assert.Contains("for item in (text.Split", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void StringSplitMemberCallIsTranslated()
    {
        const string source = "class W { private void foo(string text) { var parts = text.Split(' '); use(parts); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true);
        Assert.Contains("var parts = text.Split", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void EmptyListUsesDeclaredCollectionContext()
    {
        const string source = "using System.Collections.Generic; class W { private List<string> Foo() { List<string> result = new List<string>(); return result; } }";
        var result = CSharpToSegTranspiler.Transpile("empty-context.cs", source, true);
        Assert.Contains("var result: List<string> = []", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void EmptyListInitializerTypeIsNotDiscardedForVar()
    {
        const string source = "using System.Collections.Generic; class W { private void Foo() { var result = new List<string>(); use(result); } }";
        var result = CSharpToSegTranspiler.Transpile("empty-no-context.cs", source, true);
        Assert.DoesNotContain("List<object>", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("Empty collection literal requires a contextual element type", StringComparison.Ordinal));
    }

    [Fact]
    public void ArrayCreationPreservesNestedExpressionsAndWorksAsNamedCutsceneArgument()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { using (namedCutScene(ncs, roomA, new Mentionable[] { foo(x), this, \"[[translation]]\" })) { bar(); } }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true);
        Assert.Contains("named-cutscene ncs", result.Text, StringComparison.Ordinal);
        Assert.Contains("[(foo x), this, \"[[translation]]\"]", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("ArrayCreationExpression", StringComparison.Ordinal));
    }

    [Fact]
    public void NamedCutsceneTitleIsResolvedAcrossSiblingSourceFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), "segusum-c2seg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "worldObjects.cs"), "class W { NamedCutSceneId ncs = new NamedCutSceneId { titleUntranslated = translatable(\"A title\") }; }");
            var sourcePath = Path.Combine(directory, "handlers.cs");
            var result = CSharpToSegTranspiler.Transpile(sourcePath, "class W { void M() { addHandlerUseHere(a, handler: i => { using (namedCutScene(ncs, roomA)) { dial(partner, \"A\"); } }); } }");
            Assert.Contains("named-cutscene ncs \"A title\" roomA", result.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("title cannot be resolved", StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void NamedCutsceneTitleUsesTitleUntranslatedInsteadOfSerId()
    {
        var directory = Path.Combine(Path.GetTempPath(), "segusum-c2seg-title-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "worldObjects.cs"), "class W { NamedCutSceneId ncs = new NamedCutSceneId { serId = \"ncsId\", titleUntranslated = \"Correct title\".translatable() }; }");
            var sourcePath = Path.Combine(directory, "handlers.cs");
            var result = CSharpToSegTranspiler.Transpile(sourcePath, "class W { void M() { addHandlerUseHere(a, handler: i => { using (namedCutScene(ncs, roomA)) { dial(partner, \"A\"); } }); } }", true);
            Assert.Contains("named-cutscene ncs \"Correct title\" roomA", result.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("named-cutscene ncs \"ncsId\"", result.Text, StringComparison.Ordinal);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void NamedCutsceneTitleSupportsTargetTypedPropertyInitializerAcrossContextRoot()
    {
        var directory = Path.Combine(Path.GetTempPath(), "segusum-c2seg-property-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "worldObjects.cs"),
                "class W { public NamedCutSceneId Ncs { get; set; } = new() { titleUntranslated = \"Property title[[p]]\".translatable() }; }");
            var sourcePath = Path.Combine(directory, "handlers.cs");
            var result = CSharpToSegTranspiler.Transpile(sourcePath,
                "class W { void M() { addHandlerUseHere(a, handler: i => { using (namedCutScene(Ncs, roomA)) { dial(partner, \"A\"); } }); } }",
                true, null, "game", directory);
            Assert.Contains("named-cutscene Ncs \"Property title[[p]]\" roomA", result.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("title cannot be resolved", StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void NamedCutsceneTitleReportsUnresolvedStaticValueWithoutInventingTitle()
    {
        var directory = Path.Combine(Path.GetTempPath(), "segusum-c2seg-unresolved-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "worldObjects.cs"),
                "class W { NamedCutSceneId ncs = new() { titleUntranslated = GetTitle() }; }");
            var result = CSharpToSegTranspiler.Transpile(Path.Combine(directory, "handlers.cs"),
                "class W { void M() { addHandlerUseHere(a, handler: i => { using (namedCutScene(ncs, roomA)) { dial(partner, \"A\"); } }); } }",
                true, null, "game", directory);
            Assert.Contains(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported && x.Reason.Contains("has no resolvable title", StringComparison.Ordinal));
            Assert.Contains("C2SEG-MANUAL", result.Text, StringComparison.Ordinal);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void NamedCutsceneContextIndexScansManyFilesOnceWithoutChangingResolution()
    {
        var directory = Path.Combine(Path.GetTempPath(), "segusum-c2seg-context-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            for (var i = 0; i < 100; i++)
                File.WriteAllText(Path.Combine(directory, $"unrelated{i}.cs"), $"class Unrelated{i} {{ int Value => {i}; }}");
            File.WriteAllText(Path.Combine(directory, "objects.cs"),
                "partial class W { NamedCutSceneId ncs = new NamedCutSceneId { titleUntranslated = \"Indexed title\".translatable() }; }");
            var result = CSharpToSegTranspiler.Transpile(Path.Combine(directory, "handlers.cs"),
                "partial class W { void M() { addHandlerUseHere(a, handler: i => { using (namedCutScene(ncs, roomA)) { dial(partner, \"A\"); } }); } }",
                true, null, "game", directory);
            Assert.Contains("named-cutscene ncs \"Indexed title\" roomA", result.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("title cannot be resolved", StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void NamedCutsceneContextFlowsThroughCycleBodies()
    {
        var directory = Path.Combine(Path.GetTempPath(), "segusum-c2seg-cycle-context-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "objects.cs"),
                "partial class W { NamedCutSceneId ncs = new() { titleUntranslated = \"Cycle title\".translatable() }; }");
            var source = "partial class W { void M() { addHandlerUseHere(a, handler: i => { var cyc = startCycle(cid, x => true, x => { using (namedCutScene(ncs, roomA)) { dial(partner, \"A\"); } }); }); } }";
            var result = CSharpToSegTranspiler.Transpile(Path.Combine(directory, "handlers.cs"), source, true, null, "game", directory);
            Assert.Contains("named-cutscene ncs \"Cycle title\" roomA", result.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("title cannot be resolved", StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void NamedCutsceneContextFlowsThroughAssignedAddToCycle()
    {
        var directory = Path.Combine(Path.GetTempPath(), "segusum-c2seg-assigned-cycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "objects.cs"),
                "partial class W { NamedCutSceneId ncs = new() { titleUntranslated = \"Assigned cycle title\".translatable() }; }");
            var source = "partial class W { void M() { addHandlerUseHere(a, handler: i => { var cyc = startCycle(cid, x => true, x => { }); cyc = cyc.addToCycle(cid2, x => true, x => { using (namedCutScene(ncs, roomA)) { dial(partner, \"A\"); } }); }); } }";
            var result = CSharpToSegTranspiler.Transpile(Path.Combine(directory, "handlers.cs"), source, true, null, "game", directory);
            Assert.Contains("named-cutscene ncs \"Assigned cycle title\" roomA", result.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("title cannot be resolved", StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void NamedCutsceneIndexSeparatesTopDirectoryAndContextRootScopes()
    {
        var directory = Path.Combine(Path.GetTempPath(), "segusum-c2seg-cache-scope-" + Guid.NewGuid().ToString("N"));
        var nested = Path.Combine(directory, "nested");
        Directory.CreateDirectory(nested);
        try
        {
            File.WriteAllText(Path.Combine(nested, "objects.cs"),
                "class W { NamedCutSceneId nestedNcs = new() { titleUntranslated = \"Nested title\".translatable() }; }");
            var sourcePath = Path.Combine(directory, "handlers.cs");
            const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { using (namedCutScene(nestedNcs, roomA)) { dial(partner, \"A\"); } }); } }";

            var topOnly = CSharpToSegTranspiler.Transpile(sourcePath, source, true);
            Assert.Contains(topOnly.Diagnostics, x => x.Reason.Contains("title cannot be resolved", StringComparison.Ordinal));

            var withContext = CSharpToSegTranspiler.Transpile(sourcePath, source, true, null, "game", directory);
            Assert.Contains("named-cutscene nestedNcs \"Nested title\" roomA", withContext.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(withContext.Diagnostics, x => x.Reason.Contains("title cannot be resolved", StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void NamedCutsceneTitleCanBeResolvedFromSegContext()
    {
        var directory = Path.Combine(Path.GetTempPath(), "segusum-c2seg-seg-context-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "objects.seg"), "world game\ndef existing:\n    named-cutscene ncsFromSeg \"SEG title[[x]]\" roomA:\n    end\nend\n");
            var result = CSharpToSegTranspiler.Transpile(Path.Combine(directory, "handlers.cs"),
                "class W { void M() { addHandlerUseHere(a, handler: i => { using (namedCutScene(ncsFromSeg, roomA)) { dial(partner, \"A\"); } }); } }",
                true, null, "game", directory);
            Assert.Contains("named-cutscene ncsFromSeg \"SEG title[[x]]\" roomA", result.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("title cannot be resolved", StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void NamedCutsceneTitleSameInCSharpAndSegContextIsAccepted()
    {
        var directory = Path.Combine(Path.GetTempPath(), "segusum-c2seg-seg-same-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "objects.cs"), "class W { NamedCutSceneId ncs = new() { titleUntranslated = \"Same title\".translatable() }; }");
            File.WriteAllText(Path.Combine(directory, "objects.seg"), "world game\ndef existing:\n    named-cutscene ncs \"Same title\" roomA:\n    end\nend\n");
            var result = CSharpToSegTranspiler.Transpile(Path.Combine(directory, "handlers.cs"),
                "class W { void M() { addHandlerUseHere(a, handler: i => { using (namedCutScene(ncs, roomA)) { dial(partner, \"A\"); } }); } }",
                true, null, "game", directory);
            Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("title conflict", StringComparison.Ordinal));
            Assert.Contains("named-cutscene ncs \"Same title\" roomA", result.Text, StringComparison.Ordinal);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void NamedCutsceneDeclarationWithoutResolvableTitleIsDiagnostic()
    {
        var directory = Path.Combine(Path.GetTempPath(), "segusum-c2seg-missing-title-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "objects.cs"), "class W { NamedCutSceneId ncs = new() { serId = \"ncs\" }; }");
            var result = CSharpToSegTranspiler.Transpile(Path.Combine(directory, "handlers.cs"),
                "class W { void M() { addHandlerUseHere(a, handler: i => { using (namedCutScene(ncs, roomA)) { dial(partner, \"A\"); } }); } }",
                true, null, "game", directory);
            Assert.Contains(result.Diagnostics, x => x.Reason.Contains("has no resolvable title", StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void NamedCutsceneTitleConflictBetweenCSharpAndSegIsDiagnostic()
    {
        var directory = Path.Combine(Path.GetTempPath(), "segusum-c2seg-seg-conflict-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "objects.cs"), "class W { NamedCutSceneId ncs = new() { titleUntranslated = \"CSharp title\".translatable() }; }");
            File.WriteAllText(Path.Combine(directory, "objects.seg"), "world game\ndef existing:\n    named-cutscene ncs \"SEG title\" roomA:\n    end\nend\n");
            var result = CSharpToSegTranspiler.Transpile(Path.Combine(directory, "handlers.cs"),
                "class W { void M() { addHandlerUseHere(a, handler: i => { using (namedCutScene(ncs, roomA)) { dial(partner, \"A\"); } }); } }",
                true, null, "game", directory);
            Assert.Contains(result.Diagnostics, x => x.Reason.Contains("title conflict", StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void NewCycleExpressionEmitsExistingSegCycleLiteral()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { var cyc = new Cycle(); execNextInCycle(cyc); }); } }", true);
        Assert.Contains("var cyc = new-cycle", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Text, "C2SEG-MANUAL", StringComparison.Ordinal);
    }

    [Fact]
    public void LinqWhereToListEmitsGeneralSegListComprehension()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { var xs = values.Where(x => x != blocked).ToList(); use(xs); }); } }", true);
        Assert.Contains("[from values x where (x != blocked) select x]", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("Unsupported C# call: Where", StringComparison.Ordinal));
    }

    [Fact]
    public void BareLinqWhereEmitsAListComprehension()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { var filtered = values.Where(x => x.ready); }); } }";
        var result = CSharpToSegTranspiler.Transpile("where.cs", source, emitPartial: true);

        Assert.Contains("[from values x where (x.ready) select x]", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Unsupported C# call: Where", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("C2SEG-MANUAL-BEGIN", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void HistoricalCollectionBuilderChainEmitsExistingCollectionLiteral()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { var values = first.and(second).and(third); use(values); }); } }";
        var result = CSharpToSegTranspiler.Transpile("collection-builder.cs", source, emitPartial: true);

        Assert.Contains("var values = [first, second, third]", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("C2SEG-MANUAL-BEGIN", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void AfterActionExecutedLifecycleIsSemanticallyCertified()
    {
        const string source = "class W { void after_action_executed(CutScene cs, ActionContext actionContext) { if (actionContext.IsMove) { dial(partner, \"Test\"); } } }";
        var result = CSharpToSegTranspiler.Transpile("after-action.cs", source, true);

        var unit = Assert.Single(result.Units, x => x.Id == "after_action_executed");
        Assert.True(unit.Status == MigrationUnitStatus.Translated,
            $"{unit.Status}: {string.Join(" | ", unit.Diagnostics.Select(x => x.Reason))}");
        Assert.DoesNotContain(unit.Diagnostics, x => x.Reason.Contains("special handler round-trip", StringComparison.Ordinal));
    }

    [Fact]
    public void UnsupportedLinqIsNeverEmittedAsExecutableSeg()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { var n = values.OrderBy(x => x); }); } }");
        Assert.Contains(result.Diagnostics, x => x.Status == MigrationUnitStatus.Unsupported);
        var partial = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addHandlerUseHere(a, handler: i => { var n = values.OrderBy(x => x); }); } }", true);
        Assert.Contains("C2SEG-MANUAL", partial.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void CycleAndNamedCutsceneAreEmittedStructurally()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { var cyc = startCycle(fx5, Importance.Important, Repeat.OnlyOnce, x => x.notSeenRecently(30), x => { using (namedCutScene(ncs, roomA, objA)) { dial(partner, \"Hello\"); } }).addToCycle(fx6, x => x.notSeenRecently(20), x => { }); execNextInCycle(cyc); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Contains("add cyc fx5 important once", result.Text, StringComparison.Ordinal);
        Assert.Contains("add cyc fx6", result.Text, StringComparison.Ordinal);
        Assert.Contains("named-cutscene ncs", result.Text, StringComparison.Ordinal);
        Assert.Contains("next cyc", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void HelperParametersAndCommentsAreRetained()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { Helper(1); }); } // design note\n private bool Helper(int x) { // TODO\n return x > 0; // trailing\n } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Contains(result.Units, x => x.Id == "Helper");
        Assert.Contains("def Helper x: int ret bool:", result.Text, StringComparison.Ordinal);
        Assert.True(result.Text.Contains("design note", StringComparison.Ordinal), result.Text);
        Assert.Contains("TODO", result.Text, StringComparison.Ordinal);
        Assert.Contains("trailing", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void HelperParameterTypesAreMappedFromRoslynSyntax()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { Helper(true, 1, \"x\", DateTime.Now, cyc, character, room); }); } private void Helper(bool flag, int count, string text, DateTime when, Cycle cyc, Character character, Room room) { foo(); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true, null, "game");
        Assert.Contains("def Helper flag: bool count: int text: string when: DateTime cyc: Cycle character: Character room: Room:", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("parameter type", StringComparison.Ordinal));
    }

    [Fact]
    public void HelperReturnTypeIsPreservedInSegSignature()
    {
        const string source = "class W { void M() { addRoomChangedHandler(roomA, handler: e => { var cyc = MakeCycle(true); }); } private Cycle MakeCycle(bool flag) { return startCycle(fx5, Importance.Important, Repeat.OnlyOnce, x => true, x => { }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true, null, "game");
        Assert.Contains("def MakeCycle flag: bool ret Cycle:", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void UnsupportedHelperParameterTypeIsReportedWithoutDroppingTheType()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { Helper(default); }); } private void Helper((int, int) value) { foo(); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source, true, null, "game");
        Assert.Contains("def Helper value: (int, int):", result.Text, StringComparison.Ordinal);
        Assert.Contains(result.Diagnostics, x => x.Reason.Contains("parameter type", StringComparison.Ordinal));
    }

    [Fact]
    public void WorldIdIsExplicitAndNeverUsesMigratedPlaceholder()
    {
        var result = CSharpToSegTranspiler.Transpile("x.cs", "class W { void M() { addRoomChangedHandler(roomA, e => { foo(); }); } }", true, null, "game");
        Assert.StartsWith("world game\n", result.Text.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("world migrated", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void UnitDiagnosticsDoNotLeakFromLaterHandler()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { dial(partner, \"A\"); }); addHandlerUseHere(b, handler: i => { while (true) { } }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Equal(MigrationUnitStatus.Translated, result.Units.Single(x => x.Id == "use-here:a").Status);
        Assert.Equal(MigrationUnitStatus.Unsupported, result.Units.Single(x => x.Id == "use-here:b").Status);
    }

    [Fact]
    public void UnitDiagnosticsDoNotLeakFromEarlierHandler()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { while (true) { } }); addHandlerUseHere(b, handler: i => { dial(partner, \"B\"); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Equal(MigrationUnitStatus.Unsupported, result.Units.Single(x => x.Id == "use-here:a").Status);
        Assert.Equal(MigrationUnitStatus.Translated, result.Units.Single(x => x.Id == "use-here:b").Status);
    }

    [Fact]
    public void UnresolvedNamedCutsceneAffectsOnlyItsUnit()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { using (namedCutScene(missingId, roomA)) { dial(partner, \"A\"); } }); addHandlerUseHere(b, handler: i => { dial(partner, \"B\"); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Equal(MigrationUnitStatus.Unsupported, result.Units.Single(x => x.Id == "use-here:a").Status);
        Assert.Equal(MigrationUnitStatus.Translated, result.Units.Single(x => x.Id == "use-here:b").Status);
    }

    [Fact]
    public void DuplicateCommentsArePreservedWithCardinality()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { // same\n dial(partner, \"A\"); // same\n }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Equal(2, result.Text.Split("same", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.StartsWith("comment was not preserved:", StringComparison.Ordinal));
    }

    [Fact]
    public void HeaderAndDisabledCodeCommentsArePreserved()
    {
        const string source = "class W { void M() { // TODO disabled gameplay\n // addHandlerUseHere(old, e => { });\n addHandlerUseHere(a, handler: e => { foo(); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Contains("TODO disabled gameplay", result.Text, StringComparison.Ordinal);
        Assert.Contains("addHandlerUseHere(old, e => { });", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.StartsWith("comment was not preserved:", StringComparison.Ordinal));
    }

    [Fact]
    public void CycleAliasRewriteDoesNotTouchStringLiteral()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { var cyc = startCycle(fx5, Importance.Important, Repeat.OnlyOnce, x => foo(x, \"x\"), x => { }); }); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Contains("foo it \"x\"", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void RegistrationContainerIsNotAHelperUnit()
    {
        const string source = "class W { protected void configureActionHandlers() { addHandlerUseHere(a, e => { Helper(); }); addHandlerUseHere(b, e => { }); } private void Helper() { foo(); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Equal(new[] { "use-here:a", "use-here:b", "Helper" }, result.Units.Select(x => x.Id));
        Assert.DoesNotContain("def configureActionHandlers", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void RoomRegistrationContainerIsNotAHelperUnit()
    {
        const string source = "class W { private void configureRoomHandlers() { addRoomChangedHandler(roomA, e => { foo(); }); } private void Helper() { bar(); } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Equal(new[] { "room-changed:roomA" }, result.Units.Select(x => x.Id));
        Assert.DoesNotContain("def configureRoomHandlers", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void HelperDependencyStatusIsLimitedToReachableHelpers()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { Good(); }); } private void Good() { Bad(); } private void Bad() { while (true) { } } private void Uncalled() { while (true) { } } }";
        var result = CSharpToSegTranspiler.Transpile("x.cs", source);
        Assert.Equal(MigrationUnitStatus.DependsOnCSharpHelper, result.Units.Single(x => x.Id == "Good").Status);
        Assert.Equal(MigrationUnitStatus.Unsupported, result.Units.Single(x => x.Id == "Bad").Status);
        Assert.DoesNotContain(result.Units, x => x.Id == "Uncalled");
    }

    [Fact]
    public void HelperDependencyStatusPropagatesThroughTheWholeChain()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { A(); Independent(); }); } private void A() { B(); } private void B() { C(); } private void C() { while (true) { } } private void Independent() { foo(); } }";
        var result = CSharpToSegTranspiler.Transpile("dependency-chain.cs", source);

        Assert.Equal(MigrationUnitStatus.DependsOnCSharpHelper, result.Units.Single(x => x.Id == "A").Status);
        Assert.Equal(MigrationUnitStatus.DependsOnCSharpHelper, result.Units.Single(x => x.Id == "B").Status);
        Assert.Equal(MigrationUnitStatus.Unsupported, result.Units.Single(x => x.Id == "C").Status);
        Assert.Equal(MigrationUnitStatus.Translated, result.Units.Single(x => x.Id == "Independent").Status);
    }

    [Fact]
    public void LocalFunctionsWithTheSameNameUseCapturesFromTheirOwnMethod()
    {
        const string source = "class W { void beforeRoomChangeManual() { int first = 1; int helper() { return first; } foo(helper()); } void afterActionExecutedCSharp() { int second = 2; int helper() { return second; } foo(helper()); } }";
        var result = CSharpToSegTranspiler.Transpile("local-functions.cs", source);

        Assert.Contains("foo (helper first)", result.Text, StringComparison.Ordinal);
        Assert.Contains("foo (helper second)", result.Text, StringComparison.Ordinal);
        Assert.Contains("def helper first: int ret int", result.Text, StringComparison.Ordinal);
        Assert.Contains("def helper second: int ret int", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReachableHelperIndexPreservesDirectAndTransitiveCallSemantics()
    {
        const string source = "class W { void M() { addHandlerUseHere(a, handler: i => { Direct(); }); } private void Direct() { Nested(); } private void Nested() { leaf(); } private void Uncalled() { never(); } }";
        var result = CSharpToSegTranspiler.Transpile("helpers.cs", source);

        Assert.Contains("def Direct", result.Text, StringComparison.Ordinal);
        Assert.Contains("def Nested", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("def Uncalled", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void StandaloneGameplayHelperFileUsesOrdinaryMethodsAsMigrationRoots()
    {
        const string source = "class W { private bool IsEven(int value) { return value % 2 == 0; } private void Use(HandlerInput e) { e.makesNoSenseAtThisTime = IsEven(2); } }";
        var result = CSharpToSegTranspiler.Transpile("helpers.cs", source, emitPartial: true, methodName: null, worldId: "game");

        Assert.Equal(new[] { MigrationUnitStatus.Translated, MigrationUnitStatus.Translated }, result.Units.Select(x => x.Status));
        Assert.Contains("def IsEven value: int ret bool", result.Text, StringComparison.Ordinal);
        Assert.Contains("def Use e: HandlerInput", result.Text, StringComparison.Ordinal);
        Assert.Contains("e.makesNoSenseAtThisTime = IsEven 2", result.Text, StringComparison.Ordinal);
        Assert.True(result.CommentsPreserved);
    }

    [Fact]
    public void StandaloneRootsIncludeAllMethodVisibilities()
    {
        const string source = "class W { public bool PublicHelper() { return true; } bool ImplicitPrivate() { return true; } private void ExplicitPrivate() { } protected int ProtectedHelper() { return 1; } internal string InternalHelper() { return \"x\"; } }";
        var result = CSharpToSegTranspiler.Transpile("visibility-roots.cs", source, emitPartial: true, methodName: null, worldId: "game");

        Assert.Equal(
            new[] { "PublicHelper", "ImplicitPrivate", "ExplicitPrivate", "ProtectedHelper", "InternalHelper" }.OrderBy(x => x, StringComparer.Ordinal),
            result.Units.Select(x => x.Id).OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void UncalledContextMethodsDoNotBecomeStandaloneRoots()
    {
        var directory = Directory.CreateTempSubdirectory("segusum-standalone-context-root-");
        try
        {
            var input = Path.Combine(directory.FullName, "input.cs");
            File.WriteAllText(Path.Combine(directory.FullName, "context.cs"), "class W { public void UncalledContextMethod() { never(); } }");
            var source = "class W { public void InputMethod() { } }";

            var result = CSharpToSegTranspiler.Transpile(input, source, emitPartial: true, methodName: null, worldId: "game", contextRoot: directory.FullName);

            Assert.Contains(result.Units, x => x.Id == "InputMethod");
            Assert.DoesNotContain(result.Units, x => x.Id == "UncalledContextMethod");
            Assert.DoesNotContain("def UncalledContextMethod", result.Text, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void FrozenInputDoesNotDuplicateAnIdenticalLiveContextSource()
    {
        var directory = Directory.CreateTempSubdirectory("segusum-frozen-context-source-");
        try
        {
            var live = "class W { private bool Helper() { return true; } }";
            var input = Path.Combine(directory.FullName, "frozen.cs");
            File.WriteAllText(input, live);
            File.WriteAllText(Path.Combine(directory.FullName, "world.cs"), live);
            var result = CSharpToSegTranspiler.Transpile(input, live, emitPartial: true, methodName: null, worldId: "game", contextRoot: directory.FullName);

            Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("ambiguous source helper call", StringComparison.Ordinal));
            Assert.Single(result.Units, x => x.Id == "Helper");
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void SemanticAfterActionExecutedOverrideBecomesLifecycleRoot()
    {
        var directory = Directory.CreateTempSubdirectory("segusum-after-action-override-");
        try
        {
            var input = Path.Combine(directory.FullName, "world.cs");
            File.WriteAllText(Path.Combine(directory.FullName, "base.cs"), "class Base { public virtual void after_action_executed(object cs, object actionContext) { } }");
            const string source = "class W : Base { public override void after_action_executed(object cs, object actionContext) { dial(partner, \"Test\"); } }";

            var result = CSharpToSegTranspiler.Transpile(input, source, emitPartial: true, methodName: null, worldId: "game", contextRoot: directory.FullName);

            var unit = Assert.Single(result.Units, x => x.Id == "after_action_executed");
            Assert.DoesNotContain(unit.Diagnostics, x => x.Reason.Contains("no SEG lifecycle mapping", StringComparison.Ordinal));
            Assert.Contains("after-action-executed:", result.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("def after_action_executed", result.Text, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void UnmappedOverrideIsReportedInsteadOfBeingSilentlyIgnored()
    {
        var directory = Directory.CreateTempSubdirectory("segusum-unmapped-lifecycle-");
        try
        {
            var input = Path.Combine(directory.FullName, "world.cs");
            File.WriteAllText(Path.Combine(directory.FullName, "base.cs"), "class Base { public virtual void beforeWalkPathResetVariables() { } }");
            const string source = "class W : Base { public override void beforeWalkPathResetVariables() { flag = true; } }";

            var result = CSharpToSegTranspiler.Transpile(input, source, emitPartial: true, methodName: null, worldId: "game", contextRoot: directory.FullName);

            var unit = Assert.Single(result.Units, x => x.Id == "beforeWalkPathResetVariables");
            Assert.Equal(MigrationUnitStatus.Unsupported, unit.Status);
            Assert.Contains(unit.Diagnostics, x => x.Reason.Contains("no SEG lifecycle mapping", StringComparison.Ordinal));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void StandaloneHelperGraphIncludesReachableMethodFromContextRoot()
    {
        var directory = Directory.CreateTempSubdirectory("segusum-helper-context-");
        try
        {
            var input = Path.Combine(directory.FullName, "helpers.cs");
            var sibling = Path.Combine(directory.FullName, "sibling.cs");
            File.WriteAllText(sibling, "class W { private void Reset() { partner.Aspect = 1; } }");
            var source = "class W { private void Use() { Reset(); } }";

            var result = CSharpToSegTranspiler.Transpile(input, source, emitPartial: true, methodName: null, worldId: "game", contextRoot: directory.FullName);

            Assert.Contains(result.Units, x => x.Id == "Use" && x.Status == MigrationUnitStatus.Translated);
            Assert.Contains(result.Units, x => x.Id == "Reset" && x.Status == MigrationUnitStatus.Translated);
            Assert.Contains("def Reset", result.Text, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void ReachableGraphUsesRoslynOverloadResolution()
    {
        const string source = "class W { private void foo(int x) { int chosen = x; } private void foo(string x) { string chosen = x; } private void bar() { foo(3); } }";
        var result = CSharpToSegTranspiler.Transpile("overloads.cs", source, emitPartial: true, methodName: "bar", worldId: "game");

        Assert.Contains(result.Units, x => x.Id == "bar");
        Assert.Contains(result.Units, x => x.Id == "foo");
        Assert.DoesNotContain("string chosen", result.Text, StringComparison.Ordinal);
        Assert.Contains("def foo x: int", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReachableGraphUsesContainingTypeAndTransitiveOverloadResolution()
    {
        const string source = "class A { private static void foo(int x) { int chosen = x; } private static void Caller() { foo(3); } } class B { private static void foo(string x) { string chosen = x; } }";
        var result = CSharpToSegTranspiler.Transpile("containing-types.cs", source, emitPartial: true, methodName: "Caller", worldId: "game");

        Assert.Contains("def Caller", result.Text, StringComparison.Ordinal);
        Assert.Contains("def foo x: int", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("string chosen", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReachableGraphDistinguishesStaticAndInstanceOverloads()
    {
        const string source = "class W { private static void foo(int x) { int staticChosen = x; } private void foo(string x) { string instanceChosen = x; } private void Caller() { foo(3); foo(\"x\"); } }";
        var result = CSharpToSegTranspiler.Transpile("static-instance.cs", source, emitPartial: true, methodName: "Caller", worldId: "game");

        Assert.Contains("def foo x: int", result.Text, StringComparison.Ordinal);
        Assert.Contains("def foo x: string", result.Text, StringComparison.Ordinal);
        Assert.Contains("staticChosen", result.Text, StringComparison.Ordinal);
        Assert.Contains("instanceChosen", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReachableGraphUsesReferencesFromContainingProject()
    {
        var directory = Directory.CreateTempSubdirectory("segusum-project-context-");
        try
        {
            var input = Path.Combine(directory.FullName, "helpers.cs");
            var project = Path.Combine(directory.FullName, "helpers.csproj");
            var segAssembly = typeof(Seg.WorldBase).Assembly.Location.Replace("\\", "\\\\", StringComparison.Ordinal);
            File.WriteAllText(project, $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include=\"helpers.cs\" /><Reference Include=\"Segusum\"><HintPath>{segAssembly}</HintPath></Reference></ItemGroup></Project>");
            const string source = "using Seg; class W { private void foo(WorldBase x) { WorldBase chosen = x; } private void foo(Character x) { Character chosen = x; } private void Caller(WorldBase value) { foo(value); } }";

            var result = CSharpToSegTranspiler.Transpile(input, source, emitPartial: true, methodName: "Caller", worldId: "game");

            Assert.Contains("def foo x: WorldBase", result.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Character chosen", result.Text, StringComparison.Ordinal);
            Assert.True(result.ProjectLoadMilliseconds >= 0);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void MissingReferenceWithOneSourceCandidateUsesConservativeFallback()
    {
        const string source = "class W { private void foo(MissingType x) { MissingType chosen = x; } private void Caller(MissingType value) { foo(value); } }";
        var result = CSharpToSegTranspiler.Transpile("missing-reference-single.cs", source, emitPartial: true, methodName: "Caller", worldId: "game");

        Assert.Contains(result.Units, x => x.Id == "foo");
        Assert.DoesNotContain(result.Diagnostics, x => x.Reason.Contains("ambiguous source helper call", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingReferenceWithAmbiguousSourceCandidatesProducesDiagnostic()
    {
        const string source = "class W { private void foo(MissingA x) { } private void foo(MissingB x) { } private void Caller(MissingValue value) { foo(value); } }";
        var result = CSharpToSegTranspiler.Transpile("missing-reference-ambiguous.cs", source, emitPartial: true, methodName: "Caller", worldId: "game");

        Assert.Contains(result.Diagnostics, x => x.Reason.Contains("ambiguous source helper call 'foo'", StringComparison.Ordinal));
    }

    [Fact]
    public void ContextMethodsAreNotStandaloneRootsAndExternalCallsAreNotDefs()
    {
        var directory = Directory.CreateTempSubdirectory("segusum-overload-context-");
        try
        {
            var input = Path.Combine(directory.FullName, "helpers.cs");
            var sibling = Path.Combine(directory.FullName, "sibling.cs");
            File.WriteAllText(sibling, "class W { private void Uncalled() { never(); } private void foo() { } }");
            var source = "class W { private void Use() { foo(); } }";

            var result = CSharpToSegTranspiler.Transpile(input, source, emitPartial: true, methodName: "Use", worldId: "game", contextRoot: directory.FullName);

            Assert.Contains("def Use", result.Text, StringComparison.Ordinal);
            Assert.Contains("def foo", result.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("def Uncalled", result.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("def never", result.Text, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void MissingRequestedMethodDoesNotBuildHelperGraphOrUnits()
    {
        const string source = "class W { void Configure() { addHandlerUseHere(a, handler: i => { Direct(); }); } private void Direct() { Nested(); } private void Nested() { leaf(); } }";

        var result = CSharpToSegTranspiler.Transpile("missing-method.cs", source, emitPartial: true, methodName: "__none__", worldId: "game");

        Assert.Empty(result.Units);
        Assert.DoesNotContain("def Direct", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("def Nested", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void RequestedMethodIncludesOnlyItsTransitiveHelpers()
    {
        const string source = "class W { void Configure() { addHandlerUseHere(a, handler: i => { Direct(); }); } private void Direct() { Nested(); } private void Nested() { leaf(); } private void Uncalled() { never(); } }";

        var result = CSharpToSegTranspiler.Transpile("single-method.cs", source, emitPartial: true, methodName: "Configure", worldId: "game");

        Assert.Contains("def Direct", result.Text, StringComparison.Ordinal);
        Assert.Contains("def Nested", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("def Uncalled", result.Text, StringComparison.Ordinal);
        Assert.Contains(result.Units, x => x.Id == "Direct");
        Assert.Contains(result.Units, x => x.Id == "Nested");
    }

    [Fact]
    public void ManyRegistrationsUseOneReachabilityIndex()
    {
        var registrations = string.Join(" ", Enumerable.Range(0, 32)
            .Select(i => $"addHandlerUseHere(a{i}, handler: i => {{ Shared(); }});"));
        var source = $"class W {{ void M() {{ {registrations} }} private void Shared() {{ leaf(); }} private void Uncalled() {{ never(); }} }}";

        var result = CSharpToSegTranspiler.Transpile("many-registrations.cs", source);

        Assert.Contains("def Shared", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("def Uncalled", result.Text, StringComparison.Ordinal);
        Assert.Equal(32, result.Units.Count(x => x.Id.StartsWith("use-here:", StringComparison.Ordinal)));
    }

    [Fact]
    public void CommentInventoryPreservesLineAndBlockCommentsWithCardinality()
    {
        const string source = "class W { /* design note */ void M() { // before\n addHandlerUseHere(a, handler: i => { /* inside */ foo(); // trailing\n }); } }";
        var result = CSharpToSegTranspiler.Transpile("comments.cs", source, emitPartial: true);

        Assert.True(result.CommentsPreserved);
        Assert.Equal(result.SourceComments.Count, result.GeneratedComments.Count);
        Assert.Equal(3, result.SourceComments.Count);
        Assert.Equal(4, result.AllSourceComments.Count);
    }

    [Fact]
    public void BeforeActionExecutedMapsToLifecycleAndPreservesCancelContext()
    {
        const string source = "class W { public override void beforeActionExecuted(LogicObj lo, Objective obj, Room ro, out bool cancel) { if (lo != null) { cancel = true; } else { cancel = false; } } }";
        var result = CSharpToSegTranspiler.Transpile("before-action.cs", source);

        Assert.Contains("before-action-executed:", result.Text, StringComparison.Ordinal);
        Assert.Contains("cancel = true", result.Text, StringComparison.Ordinal);
        Assert.Contains("cancel = false", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Units, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void StartGameMapsToLifecycleAndKeepsNamedCutsceneHelperAsDef()
    {
        const string source = "class W { NamedCutSceneId ncs = new NamedCutSceneId { titleUntranslated = \"Intro\" }; public override void startGameCutScene() { using (namedCutScene(ncs, roomA, guide)) { sampleIntro(); } } private void sampleIntro() { narText(\"intro\"); } }";
        var result = CSharpToSegTranspiler.Transpile("start-game.cs", source);

        Assert.Contains("start-game:", result.Text, StringComparison.Ordinal);
        Assert.Contains("named-cutscene ncs", result.Text, StringComparison.Ordinal);
        Assert.Contains("def sampleIntro", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Units, x => x.Status == MigrationUnitStatus.Unsupported);
    }

    [Fact]
    public void CountPredicateUsesComprehensionWithoutEmittingLambdaSyntax()
    {
        const string source = "class W { private int CountThings() { var things = sampleCoin.and(sampleRibbon).and(sampleButton); return things.Count(o => player.hasObject(o)); } }";
        var result = CSharpToSegTranspiler.Transpile("count.cs", source);

        Assert.Contains("[from things o where (player.hasObject o) select o].Count", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("=>", result.Text, StringComparison.Ordinal);
        Assert.True(result.IsFullyTranslated, string.Join("; ", result.Units.SelectMany(x => x.Diagnostics).Select(x => x.Reason)));
    }

    [Fact]
    public void CollectionBuilderPreservesNestedArgumentsAndOrder()
    {
        const string source = "class W { private void Build() { var items = first.and(Pick(1, 2)).and(last); } }";
        var result = CSharpToSegTranspiler.Transpile("collections.cs", source);
        Assert.Contains("[first, (Pick 1 2), last]", result.Text, StringComparison.Ordinal);
        Assert.True(result.IsFullyTranslated, string.Join("; ", result.Units.SelectMany(x => x.Diagnostics).Select(x => x.Reason)));
    }

    [Fact]
    public void SelectedMethodClosureOwnsOnlyItsRoslynTrivia()
    {
        const string source = """
            class W
            {
                // commento field A
                int a;

                // commento helper A
                private bool HelperA()
                {
                    // commento interno A
                    return true;
                }

                // commento field B
                int b;

                // commento metodo NON migrato
                private void Other()
                {
                    // commento interno Other
                }

                // commento helper B
                private bool HelperB()
                {
                    return HelperA();
                }
            }
            """;

        var result = CSharpToSegTranspiler.Transpile("ownership.cs", source, methodName: "HelperB");

        Assert.Contains("def HelperA", result.Text, StringComparison.Ordinal);
        Assert.Contains("def HelperB", result.Text, StringComparison.Ordinal);
        Assert.Contains("// commento helper A", result.SourceComments);
        Assert.Contains("// commento interno A", result.SourceComments);
        Assert.Contains("// commento helper B", result.SourceComments);
        Assert.DoesNotContain("// commento field A", result.SourceComments);
        Assert.DoesNotContain("// commento field B", result.SourceComments);
        Assert.DoesNotContain("// commento metodo NON migrato", result.SourceComments);
        Assert.DoesNotContain("// commento interno Other", result.SourceComments);
        Assert.DoesNotContain("commento field A", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("commento field B", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("commento interno Other", result.Text, StringComparison.Ordinal);
        Assert.Equal(result.SourceComments, result.GeneratedComments);
        Assert.NotEqual(result.SourceComments.Count, result.AllSourceComments.Count);
    }

    [Fact]
    public void InterMemberCommentBelongsToFollowingSelectedMethod()
    {
        const string source = """
            class W
            {
                private bool A()
                {
                    return true;
                }

                // commento che descrive B
                private bool B()
                {
                    return true;
                }
            }
            """;

        var onlyB = CSharpToSegTranspiler.Transpile("between.cs", source, methodName: "B");
        Assert.Contains("commento che descrive B", onlyB.Text, StringComparison.Ordinal);

        var onlyA = CSharpToSegTranspiler.Transpile("between.cs", source, methodName: "A");
        Assert.DoesNotContain("commento che descrive B", onlyA.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectedMethodKeepsInlineDisabledAndBlockCommentsButNotRemoteCommentedCode()
    {
        const string source = """
            class W
            {
                private bool A()
                {
                    /* block rationale */
                    //foo();
                    return true; // inline A
                }

                // void OldMethod()
                // {
                //     ...
                // }
                private bool B()
                {
                    return true;
                }
            }
            """;

        var result = CSharpToSegTranspiler.Transpile("disabled.cs", source, methodName: "A");
        Assert.Contains("block rationale", result.Text, StringComparison.Ordinal);
        Assert.Contains("//foo();", result.Text, StringComparison.Ordinal);
        Assert.Contains("inline A", result.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("OldMethod", result.Text, StringComparison.Ordinal);
    }
}
