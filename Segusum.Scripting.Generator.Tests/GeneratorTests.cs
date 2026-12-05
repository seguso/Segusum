using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.IO;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Segusum.Scripting.Core;
using Segusum.Scripting.Generator;
using Segusum.Scripting.Semantics;
using Segusum.Scripting.Tooling;

namespace Segusum.Scripting.Generator.Tests;

public sealed class GeneratorTests
{
    private const string AspectRoomFixture = """
        world game
        room northRoom:
            roomId = "north"
            nameForMap = "North"
            whatToSayWhenEnteringRoom = "North"
        end
        room southRoom:
            roomId = "south"
            nameForMap = "South"
            whatToSayWhenEnteringRoom = "South"
        end
        """;

    [Fact]
    public void RoomAspects_GenerateGuardedDispatchAndExplicitFallback()
    {
        var source = AspectRoomFixture.Replace("\r\n", "\n").Replace("    whatToSayWhenEnteringRoom = \"North\"\nend",
            "    whatToSayWhenEnteringRoom = \"North\"\n    prepare-room when ready:\n        count = 1\n    end\nend")
            + "\ndefault-prepare-room:\n    count = 2\nend\nprepare-dialog:\n    count = 3\nend\n";
        Assert.Contains("prepare-room when ready:", source);
        var result = Run(source, "private bool ready; private int count;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var methods = CSharpSyntaxTree.ParseText(Generated(result)).GetRoot()
            .DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().ToArray();
        var roomMethod = Assert.Single(methods, m => m.Identifier.ValueText == "prepareRoom");
        var dialogMethod = Assert.Single(methods, m => m.Identifier.ValueText == "prepareDialog");
        var dispatch = Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.IfStatementSyntax>(Assert.Single(roomMethod.Body!.Statements));
        Assert.True(SyntaxFactory.AreEquivalent(
            SyntaxFactory.ParseExpression("__segRoomTarget == this.northRoom && (ready)"), dispatch.Condition));
        var matched = Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.BlockSyntax>(dispatch.Statement);
        var fallback = Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.BlockSyntax>(dispatch.Else!.Statement);
        AssertAssignment(matched, 1);
        AssertAssignment(fallback, 2);
        AssertAssignment(dialogMethod.Body!, 3);

        static void AssertAssignment(Microsoft.CodeAnalysis.CSharp.Syntax.BlockSyntax body, int expected)
        {
            var statement = Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionStatementSyntax>(Assert.Single(body.Statements));
            Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression("count = " + expected), statement.Expression),
                "Unexpected assignment: " + statement.Expression);
        }
    }

    [Fact]
    public void RoomAspects_RejectDuplicateBlocksAndInvalidGuards()
    {
        var invalid = AspectRoomFixture.Replace("\r\n", "\n").Replace("    whatToSayWhenEnteringRoom = \"North\"\nend",
            "    whatToSayWhenEnteringRoom = \"North\"\n    prepare-room when 42:\n    end\nend");
        Assert.Contains("prepare-room when 42:", invalid);
        Assert.Contains(Run(invalid).Diagnostics, d => d.GetMessage().Contains("prepare-room when must be bool", StringComparison.Ordinal));
        var duplicate = invalid.Replace("    prepare-room when 42:\n    end", "    prepare-room:\n    end\n    prepare-room:\n    end");
        Assert.Contains(Run(duplicate).Diagnostics, d => d.GetMessage().Contains("Duplicate prepare-room block", StringComparison.Ordinal));
        Assert.Contains(Run(AspectRoomFixture + "\ndefault-prepare-room:\nend\ndefault-prepare-room:\nend").Diagnostics,
            d => d.GetMessage().Contains("Duplicate default-prepare-room", StringComparison.Ordinal));
        Assert.Contains(Run(AspectRoomFixture + "\nprepare-dialog:\nend",
            "public override void prepareDialog() { }").Diagnostics,
            d => d.GetMessage().Contains("Dialog preparation already has a C# override", StringComparison.Ordinal));
        Assert.Contains(Run(AspectRoomFixture + "\ndefault-prepare-room:\nend",
            "public override void prepareRoom(Room target) { }").Diagnostics,
            d => d.GetMessage().Contains("Room preparation already has a C# override", StringComparison.Ordinal));
    }

    [Fact]
    public void RoomAspects_MigrateExistingRoomsAndPreserveComments()
    {
        const string input = """
            partial class World
            {
                public override void prepareRoom(Room to)
                {
                    // dispatch note
                    if (to == southRoom)
                    {
                        count = 4;
                    }
                    else if (to == northRoom && !ready)
                    {
                        if (ready)
                        {
                            count = 1; // branch note
                        }
                        else
                        {
                            count = 2;
                        }
                    }
                    else
                    {
                        count = 3;
                    }
                }
                public override void prepareDialog()
                {
                    count = 5;
                }
            }
            """;
        var rooms = new DslSource("rooms.seg", AspectRoomFixture);
        var migrated = CSharpToSegTranspiler.MigrateRoomAspects("aspects.cs", input, rooms);
        var legacy = input.Replace("prepareRoom", "beforeRoomChangeManualAndAutoSetRoomAspects").Replace("prepareDialog", "beforeExecuteDialogSetAspects");
        var legacyMigration = CSharpToSegTranspiler.MigrateRoomAspects("aspects.cs", legacy, rooms);
        Assert.True(legacyMigration.Succeeded, string.Join("; ", legacyMigration.Diagnostics.Select(d => d.Reason)));
        Assert.Equal(migrated.SegText, legacyMigration.SegText);
        Assert.Contains("prepare-room when", migrated.SegText);
        Assert.Contains("default-prepare-room:", migrated.SegText);
        Assert.Contains("prepare-dialog:", migrated.SegText);
        Assert.True(migrated.Succeeded, string.Join("; ", migrated.Diagnostics.Select(d => d.Reason)));
        Assert.Equal(2, migrated.Rooms.Count);
        Assert.Equal(2, migrated.Comments);
        Assert.Contains("// dispatch note", migrated.SegText);
        Assert.Contains("// branch note", migrated.SegText);
        Assert.Equal(migrated.SegText, CSharpToSegTranspiler.MigrateRoomAspects("aspects.cs", input, rooms).SegText);
        AssertGeneratedCompilationSucceeds(Run(migrated.SegText, "private bool ready; private int count;"));
        var parsed = DslParser.Parse(new DslSource("rooms.seg", migrated.SegText));
        Assert.Empty(parsed.Diagnostics);
        Assert.Equal(new[] { "northRoom", "southRoom" }, parsed.Document.Declarations.OfType<RoomDeclaration>().Select(r => r.Name));
        Assert.False(CSharpToSegTranspiler.MigrateRoomAspects("aspects.cs", input.Replace("to == northRoom", "to == southRoom"), rooms).Succeeded);
        Assert.False(CSharpToSegTranspiler.MigrateRoomAspects("aspects.cs", input.Replace("to == northRoom && !ready", "!ready && to == northRoom"), rooms).Succeeded);
    }

    [Fact]
    public void RoomBehaviors_GenerateTypedOverridesAndNestedRegistration()
    {
        const string input = """
            world game
            room hall:
                roomId = "hall"
                nameForMap = "Hall"
                whatToSayWhenEnteringRoom = "Enter hall."
                dynamic-name:
                    if ready:
                        ret "Bright hall"
                    else:
                        ret "Dark hall"
                    end
                end
                prepare-room:
                    count = 2
                end
                room-cycle:
                    ret (makeCycle fresh=false)
                end
                room-changed:
                    var cyc = new-cycle
                    add cyc cidHall
                        nar: Entry narrative.
                    end
                    next cyc
                end
            end
            """;
        var result = Run(input, "private bool ready; private int count; private Cycle makeCycle(bool fresh) => new Cycle();");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var root = CSharpSyntaxTree.ParseText(Generated(result)).GetRoot();
        var methods = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().ToArray();
        foreach (var name in new[] { "dynamicRoomName", "getRoomCycle" })
        {
            var method = Assert.Single(methods, m => m.Identifier.ValueText == name);
            Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement("return null;"), method.Body!.Statements.Last()));
        }
        var registration = Assert.Single(root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>(),
            call => call.Expression.ToString() == "addRoomChangedHandler");
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression("this.hall"), registration.ArgumentList.Arguments[0].Expression));
        Assert.Contains("cidHall", Generated(result));
        var parsed = DslParser.Parse(new DslSource("hall.seg", input));
        var room = Assert.Single(parsed.Document.Declarations.OfType<RoomDeclaration>());
        Assert.Equal(new[] { "Bright hall", "Dark hall" },
            DslRoomSemantics.DynamicNameLiterals(room.DynamicName!.Body).Select(DslLiteralSemantics.Decode));
        var directory = Path.Combine(Path.GetTempPath(), "seg-room-behaviors-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "hall.seg"), input);
            var strings = new Segusum.Translator.Core.DslSourceStringExtractor().Extract(directory).Select(x => x.Value).ToArray();
            Assert.Contains("Bright hall", strings);
            Assert.Contains("Dark hall", strings);
            Assert.Contains("Entry narrative.", strings);
            Assert.DoesNotContain("hall", strings);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void RoomBehaviors_RejectDuplicatesWrongTypesMissingReturnsAndCSharpOverrides()
    {
        string Room(string blocks) => "world game\nroom hall:\n    roomId = \"hall\"\n    nameForMap = \"Hall\"\n    whatToSayWhenEnteringRoom = \"Enter hall.\"\n" + blocks + "\nend\n";
        Assert.Contains(Run(Room("    dynamic-name:\n        ret 1\n    end")).Diagnostics, d => d.GetMessage().Contains("return type mismatch"));
        Assert.Contains(Run(Room("    room-cycle:\n        ret 1\n    end")).Diagnostics, d => d.GetMessage().Contains("return type mismatch"));
        Assert.Contains(Run(Room("    dynamic-name:\n    end")).Diagnostics, d => d.GetMessage().Contains("Every path"));
        Assert.Contains(Run(Room("    dynamic-name:\n        ret \"One\"\n    end\n    dynamic-name:\n        ret \"Two\"\n    end")).Diagnostics,
            d => d.GetMessage().Contains("Duplicate dynamic-name"));
        Assert.Contains(Run(Room("    room-changed:\n    end") + "room-changed hall:\nend\n").Diagnostics,
            d => d.GetMessage().Contains("Duplicate room-changed"));
        Assert.Contains(Run(Room("    room-cycle:\n        ret null\n    end"), "public override Cycle getRoomCycle(Room r) => null!;").Diagnostics,
            d => d.GetMessage().Contains("getRoomCycle already has a C# override"));
    }

    [Fact]
    public void RoomBehaviors_MigrateDispatchAndRelocateHandlersWithoutChangingBodies()
    {
        var rooms = new DslSource("rooms.seg", AspectRoomFixture);
        var handlers = new DslSource("handlers.seg", """
            world game
            // handler rationale
            room-changed northRoom:
                nar: Welcome.
            end
            // unrelated handler rationale
            pickup thing:
                nar: Picked up.
            end
            // helper rationale
            def makeCycle fresh: bool ret Cycle:
                var cyc = new-cycle
                ret cyc
            end
            """);
        var names = new DslSource("names.cs", """
            partial class World
            {
                public override string dynamicRoomName(Room room)
                {
                    if (room == northRoom)
                    {
                        // name rationale
                        return "Northern room".translatable();
                    }
                    else { return null; }
                }
                private int unchanged = 1;
            }
            """);
        var cycles = new DslSource("cycles.cs", """
            partial class World
            {
                public override Cycle getRoomCycle(Room room)
                {
                    var sh = new SwitchHelper();
                    if (sh.equals(room, northRoom))
                    {
                        Cycle cyc = makeCycle(fresh: false);
                        return cyc;
                    }
                    else { return null; }
                }
            }
            """);
        var migrated = CSharpToSegTranspiler.MigrateRoomBehaviors(rooms, handlers, names, cycles);
        Assert.True(migrated.Succeeded, string.Join("; ", migrated.Diagnostics.Select(d => d.Reason)));
        Assert.Equal(3, migrated.SegFiles.Count);
        Assert.Equal(2, migrated.Rooms);
        Assert.Equal(1, migrated.Names);
        Assert.Equal(1, migrated.Cycles);
        Assert.Equal(1, migrated.Handlers);
        Assert.Equal(1, migrated.Helpers);
        Assert.Contains("private int unchanged = 1;", migrated.RemainingNamesCSharp);
        Assert.DoesNotContain("dynamicRoomName", migrated.RemainingNamesCSharp);
        Assert.DoesNotContain("getRoomCycle", migrated.RemainingCyclesCSharp);
        var combined = string.Join("\n", migrated.SegFiles.Select(s => s.Substring(s.IndexOf('\n') + 1)));
        Assert.Contains("// handler rationale", combined);
        Assert.Contains("// helper rationale", combined);
        Assert.Contains("// name rationale", combined);
        Assert.Contains("ret (makeCycle fresh=false)", combined);
        Assert.Contains("// unrelated handler rationale", combined);
        Assert.Contains("pickup thing:", combined);
        AssertGeneratedCompilationSucceeds(Run(combined, "private LogicObj thing = null!;"));
        Assert.Equal(migrated.SegFiles, CSharpToSegTranspiler.MigrateRoomBehaviors(rooms, handlers, names, cycles).SegFiles);
    }

    [Fact]
    public void InvariantConditions_ResolveVirtualOverridesWithoutLosingInheritedOverloads()
    {
        const string world = """
            public abstract class Parent : WorldBase
            {
                protected Parent() : base("en") {}
                protected virtual void repair() {}
                protected void repair(int value) {}
                public virtual bool check() => false;
                public bool check(int value) => true;
            }
            [SegusumWorld("game")]
            public abstract partial class World : Parent
            {
                protected World() : base() {}
                protected override void repair() {}
                public override bool check() => true;
                private World self => this;
                protected override void configureActionHandlers() {}
            }
            """;
        const string input = """
            world game
            invariant-conditions:
                repair ()
                repair 1
                if (self.check):
                    repair ()
                end
                if (self.check 1):
                    repair ()
                end
            end
            """;
        var result = RunWithWorld(input, world);
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void InvariantConditions_GenerateExistingOverrideAndRejectCollisions()
    {
        const string input = """
            world game
            invariant-conditions:
                repair ()
                if ready:
                    mark-happened-once timestamp
                    count = 2
                end
            end
            """;
        const string members = "private bool ready; private DateTime timestamp; private int count; private void repair() {}";
        var result = Run(input, members);
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var root = CSharpSyntaxTree.ParseText(Generated(result)).GetRoot();
        var method = Assert.Single(root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>(),
            m => m.Identifier.ValueText == "invariantConditions");
        Assert.True(method.Modifiers.Any(m => m.IsKind(SyntaxKind.OverrideKeyword)));
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement("repair();"), method.Body!.Statements[0]));
        var conditional = Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.IfStatementSyntax>(method.Body.Statements[1]);
        var body = Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.BlockSyntax>(conditional.Statement);
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement("setIfNeverHappened(ref timestamp);"), body.Statements[0]));
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement("count = 2;"), body.Statements[1]));
        Assert.Contains(Run(input + "\ninvariant-conditions:\nend", members).Diagnostics,
            d => d.GetMessage().Contains("Duplicate invariant-conditions"));
        Assert.Contains(Run(input, members + " public override void invariantConditions() {}").Diagnostics,
            d => d.GetMessage().Contains("invariant-conditions collides"));
    }

    [Fact]
    public void InvariantConditions_MigrateHelperNestedRulesQualifiedRefAndComments()
    {
        const string source = """
            using Seg;
            namespace Demo
            {
                partial class World
                {
                    // helper rationale
                    public bool allowed()
                    {
                        return ready && /* keep guard rationale */ !blocked;
                    }
                    // lifecycle rationale
                    public override void invariantConditions()
                    {
                        repair(); // repair before other rules
                        if (allowed())
                        {
                            // nested rule
                            if (count > 1)
                                Seg.Utils.setIfNeverHappened(ref timestamp);
                            else
                                count = 3;
                        }
                        else if (blocked)
                        {
                            count = 4;
                        }
                        // historical disabled code /* another commented-out fragment */
                    }
                }
            }
            """;
        var migrated = CSharpToSegTranspiler.MigrateInvariantConditions("rules.cs", source, "game");
        Assert.True(migrated.Succeeded, string.Join("; ", migrated.Diagnostics.Select(d => d.Reason)));
        Assert.Equal(1, migrated.Helpers);
        Assert.Equal(6, migrated.Comments);
        Assert.Contains("def allowed ret bool:", migrated.SegText);
        Assert.Contains("mark-happened-once timestamp", migrated.SegText);
        Assert.Contains("// historical disabled code", migrated.SegText);
        Assert.Equal(migrated.SegText, CSharpToSegTranspiler.MigrateInvariantConditions("rules.cs", source, "game").SegText);
        var result = Run(migrated.SegText,
            "private bool ready, blocked; private DateTime timestamp; private int count; private void repair() {}");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        Assert.False(CSharpToSegTranspiler.MigrateInvariantConditions("rules.cs",
            source.Replace("repair();", "while (ready) repair();"), "game").Succeeded);
    }

    private const string ExampleObjective = "objective sampleGoal:\n    serId = \"legacy-id\"\n    nameReadable = \"Find a key\"\n    CustomExplanationsIntro = \"What will happen?\"\n    CustomExplanationsFailureTemplate = \"{1} for {2}\"\n    ContainedSubject = \"the key\"\nend\n";

    [Fact]
    public void ObjectiveDeclarations_GeneratePrivateFieldsAndBindReferences()
    {
        var source = "world game\n" + ExampleObjective + "def sample ret Objective:\n    ret sampleGoal\nend\n";
        var result = Run(source, "public Objective FromCSharp() => sampleGoal;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var field = Assert.IsAssignableFrom<IFieldSymbol>(Assert.Single(result.Compilation.GetTypeByMetadataName("Demo.World")!.GetMembers("sampleGoal")));
        Assert.Equal(Accessibility.Private, field.DeclaredAccessibility);
        Assert.False(field.IsStatic);
        Assert.Equal("Seg.Objective", field.Type.ToDisplayString());
        var root = CSharpSyntaxTree.ParseText(Generated(result)).GetRoot();
        var creation = Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax>(
            root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax>()
                .Single(x => x.Identifier.ValueText == "sampleGoal").Initializer!.Value);
        var assignments = creation.Initializer!.Expressions.OfType<Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax>().ToArray();
        Assert.Equal(5, assignments.Length);
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression("\"legacy-id\""), assignments[0].Right));
        foreach (var assignment in assignments.Skip(1))
        {
            var invocation = Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>(assignment.Right);
            var member = Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax>(invocation.Expression);
            Assert.Equal("translatable", member.Name.Identifier.ValueText);
        }
        var authorTree = result.Compilation.SyntaxTrees.First(t => !SegusumGeneratedSource.IsGenerated(t));
        var compilation = result.Compilation.ReplaceSyntaxTree(authorTree, authorTree.WithFilePath("World.cs"));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.World")!,
            new[] { new DslSource("test.seg", source) });
        var definition = workspace.GetDefinition("test.seg", 2, 12);
        Assert.NotNull(definition);
        Assert.Equal("objective", definition!.DslSymbol!.Kind);
        var references = workspace.FindReferences("test.seg", 2, 12);
        Assert.Contains(references, r => r.Location.Language == "CSharp");
        Assert.Contains(references, r => r.Location.Language == "Segusum");
        var rename = workspace.RenameSymbol("test.seg", 2, 12, "renamedGoal");
        Assert.True(rename.Succeeded, string.Join("; ", rename.Diagnostics.Select(d => d.Message)));
        Assert.Contains(rename.Edits, e => e.Path != "test.seg");
        Assert.DoesNotContain(rename.Edits, e => e.Path == "test.seg" && e.Span.Line == 3);
    }

    [Fact]
    public void ObjectiveDeclarations_RejectInvalidPropertiesNamesAndIds()
    {
        foreach (var (source, message) in new[]
        {
            (ExampleObjective.Replace("    serId = \"legacy-id\"\n", ""), "Missing required objective property 'serId'"),
            (ExampleObjective.Replace("    nameReadable = \"Find a key\"\n", ""), "Missing required objective property 'nameReadable'"),
            (ExampleObjective.Replace("\"legacy-id\"", "\"\""), "serId must be a non-empty"),
            (ExampleObjective.Replace("ContainedSubject =", "nameReadable ="), "Duplicate objective property"),
            (ExampleObjective.Replace("ContainedSubject =", "unknownProperty ="), "Unknown or unsupported objective property"),
            (ExampleObjective.Replace("\"Find a key\"", "42"), "requires a constant string"),
            (ExampleObjective + ExampleObjective, "Duplicate or normalized-colliding objective"),
            (ExampleObjective + ExampleObjective.Replace("sampleGoal", "otherGoal"), "Duplicate objective serId")
        })
            Assert.Contains(Run(source).Diagnostics, d => d.GetMessage().Contains(message, StringComparison.Ordinal));
        Assert.NotEmpty(Run(ExampleObjective.Replace("\"Find a key\"", "\"Find a key\".translatable ()")).Diagnostics);
        Assert.Contains(Run(ExampleObjective, "private Objective sampleGoal = new Objective();").Diagnostics,
            d => d.GetMessage().Contains("already has a C# declaration"));
        Assert.Contains(Run(ExampleObjective, "private Objective anotherGoal = new Objective { serId = \"legacy-id\" };").Diagnostics,
            d => d.GetMessage().Contains("Duplicate objective serId"));
    }

    [Fact]
    public void ObjectiveDeclarations_MigrateValuesAndCommentsAndExtractImplicitTranslations()
    {
        const string input = """
            partial class World
            {
                // A historical note.
                Objective sampleGoal = new Objective
                {
                    serId = "legacy-id",
                    nameReadable = "Find a key".translatable(), // name rationale
                    CustomExplanationsIntro = "What will happen?",
                    CustomExplanationsFailureTemplate = "{1} for {2}".translatable(),
                    ContainedSubject = "the key".translatable()
                };
                // A disabled goal.
            }
            """;
        var migration = ObjectiveDeclarationMigration.Migrate("sample.cs", input, "game");
        Assert.True(migration.Succeeded, string.Join("; ", migration.Diagnostics.Select(x => x.Reason)));
        Assert.Equal(new[] { "sampleGoal" }, migration.Objectives);
        Assert.Equal(migration.SegText, ObjectiveDeclarationMigration.Migrate("sample.cs", input, "game").SegText);
        Assert.Contains("// A historical note.", migration.SegText);
        Assert.Contains("// name rationale", migration.SegText);
        Assert.Contains("// A disabled goal.", migration.SegText);
        Assert.DoesNotContain(".translatable", migration.SegText);
        AssertGeneratedCompilationSucceeds(Run(migration.SegText));
        Assert.False(ObjectiveDeclarationMigration.Migrate("sample.cs", input.Replace("serId = \"legacy-id\",", ""), "game").Succeeded);
        var directory = Path.Combine(Path.GetTempPath(), "seg-objective-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "sample.cs"), input);
            File.WriteAllText(Path.Combine(directory, "sample.seg"), migration.SegText);
            var extractor = new Segusum.Translator.Core.SourceStringExtractor();
            var before = extractor.Extract(directory, new[] { "sample.cs" }).Select(x => x.Value).ToArray();
            var after = extractor.Extract(directory, new[] { "sample.seg" }).Select(x => x.Value).ToArray();
            Assert.Equal(4, after.Length);
            Assert.Contains("What will happen?", after);
            Assert.DoesNotContain("legacy-id", after);
            Assert.All(before, value => Assert.Contains(value, after));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void ObjectDeclarations_GenerateAndBindMixedTypes()
    {
        const string source = """
            world game
            object sampleItem:
                name = "Sample item"
                loId = "legacy-item"
                HotspotPriority = -1
                IsPickableHint = true
                CustomInvIcon = "img/sample.png"
                genderNumber = GenderNumber.It
            end
            character sampleActor:
                name = "Sample actor"
                loId = "legacy-actor"
                isMale = false
                customNarSizeForDialog = NarSize.Medium
            end
            def sample ret LogicObj:
                ret sampleActor
            end
            """;
        var result = Run(source, "public LogicObj FromCSharp() => sampleItem;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var generated = Generated(result);
        Assert.Contains("private LogicObj sampleItem", generated);
        Assert.Contains("private Character sampleActor", generated);
        Assert.Contains("HotspotPriority = -1", generated);
        Assert.Contains("name = \"Sample item\".translatable()", generated);
        Assert.DoesNotContain("loId = \"legacy-item\".translatable()", generated);
        Assert.DoesNotContain("CustomInvIcon = \"img/sample.png\".translatable()", generated);
        Assert.Contains(Run(source.Replace("legacy-actor", "legacy-item")).Diagnostics,
            d => d.GetMessage().Contains("Duplicate entity loId"));
        Assert.Contains(Run(source.Replace("HotspotPriority = -1", "HotspotPriority = true")).Diagnostics,
            d => d.GetMessage().Contains("requires a constant"));
        Assert.Contains(Run(source.Replace("genderNumber = GenderNumber.It", "genderNumber = GenderNumber.Invalid")).Diagnostics,
            d => d.GetMessage().Contains("requires a constant"));
        Assert.Contains(Run(source.Replace("IsPickableHint = true", "ManualCoords = 3")).Diagnostics,
            d => d.GetMessage().Contains("Unknown or unsupported"));
    }

    [Fact]
    public void ObjectDeclarations_MixedLanguageReferencesAndRename()
    {
        const string source = """
            world game
            character sampleActor:
                name = "Sample actor"
                loId = "stable-actor"
                isMale = false
            end
            def sample ret Character:
                ret sampleActor
            end
            """;
        var result = Run(source, "public Character FromCSharp() => sampleActor;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var authorTree = result.Compilation.SyntaxTrees.First(t => !SegusumGeneratedSource.IsGenerated(t));
        var compilation = result.Compilation.ReplaceSyntaxTree(authorTree, authorTree.WithFilePath("World.cs"));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.World")!,
            new[] { new DslSource("test.seg", source) });
        var definition = workspace.GetDefinition("test.seg", 2, 13);
        Assert.NotNull(definition);
        Assert.Equal("character", definition!.DslSymbol!.Kind);
        var references = workspace.FindReferences("test.seg", 2, 13);
        Assert.Contains(references, r => r.Location.Language == "CSharp");
        Assert.Contains(references, r => r.Location.Language == "Segusum");
        var rename = workspace.RenameSymbol("test.seg", 2, 13, "renamedActor");
        Assert.True(rename.Succeeded, string.Join("; ", rename.Diagnostics.Select(d => d.Message)));
        Assert.Contains(rename.Edits, e => e.Path != "test.seg");
        Assert.DoesNotContain(rename.Edits, e => e.Path == "test.seg" && e.Span.Line == 4);
    }

    [Fact]
    public void ObjectDeclarations_SelectiveMigrationPreservesOtherFieldsAndComments()
    {
        const string input = """
            partial class World
            {
                int untouched = 2; // residual
                // belongs to item
                /// <summary>
                /// Historical item documentation.
                /// </summary>
                LogicObj sampleItem = new LogicObj
                {
                    name = "A sample".translatable(),
                    loId = "sample-id",
                    HotspotPriority = -1, // priority
                    genderNumber = GenderNumber.It,
                    CustomInvIcon = @"img\sample.png"
                };
                /** <summary>Actor documentation.</summary> */
                Character sampleActor = new Character
                {
                    name = "Actor",
                    loId = "actor-id",
                    isMale = false
                };
                int other = 3;
            }
            """;
        var migrated = ObjectDeclarationMigration.Migrate("sample.cs", input, "game");
        Assert.True(migrated.Succeeded, string.Join("; ", migrated.Diagnostics.Select(d => d.Reason)));
        Assert.Equal(1, migrated.ObjectCount);
        Assert.Equal(1, migrated.CharacterCount);
        Assert.Contains("int untouched = 2; // residual", migrated.RemainingCSharp);
        Assert.Contains("int other = 3;", migrated.RemainingCSharp);
        Assert.DoesNotContain("sampleItem =", migrated.RemainingCSharp);
        Assert.Contains("// belongs to item", migrated.SegFiles["Objects1.seg"]);
        Assert.Contains("// priority", migrated.SegFiles["Objects1.seg"]);
        Assert.Contains("/// Historical item documentation.", migrated.SegFiles["Objects1.seg"]);
        Assert.Contains("/** <summary>Actor documentation.</summary> */", migrated.SegFiles["Characters.seg"]);
        Assert.DoesNotContain("Historical item documentation.", migrated.RemainingCSharp);
        Assert.DoesNotContain("Actor documentation.", migrated.RemainingCSharp);
        var again = ObjectDeclarationMigration.Migrate("sample.cs", input, "game");
        Assert.Equal(migrated.RemainingCSharp, again.RemainingCSharp);
        Assert.Equal(migrated.SegFiles["Objects1.seg"], again.SegFiles["Objects1.seg"]);
        AssertGeneratedCompilationSucceeds(Run(migrated.SegFiles["Objects1.seg"]));
        AssertGeneratedCompilationSucceeds(Run(migrated.SegFiles["Characters.seg"]));
        Assert.False(ObjectDeclarationMigration.Migrate("sample.cs", input.Replace("actor-id", "sample-id"), "game").Succeeded);
    }

    private const string ExampleVisuals = """
        world game
        aspect samplePose:
            serId = "shared-id"
        end
        alternate-position samplePosition:
            serId = "shared-id"
        end
        def pose ret Aspect:
            ret samplePose
        end
        def position ret AlternatePosition:
            ret samplePosition
        end
        """;

    [Fact]
    public void VisualDeclarations_GeneratePrivateFieldsAndBindStableIds()
    {
        var result = Run(ExampleVisuals, "public Aspect FromCSharp() => samplePose; public AlternatePosition PositionFromCSharp() => samplePosition;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var world = result.Compilation.GetTypeByMetadataName("Demo.World")!;
        foreach (var (name, type) in new[] { ("samplePose", "Seg.Aspect"), ("samplePosition", "Seg.AlternatePosition") })
        {
            var field = Assert.IsAssignableFrom<IFieldSymbol>(Assert.Single(world.GetMembers(name)));
            Assert.Equal(Accessibility.Private, field.DeclaredAccessibility);
            Assert.False(field.IsStatic);
            Assert.Equal(type, field.Type.ToDisplayString());
            var root = CSharpSyntaxTree.ParseText(Generated(result)).GetRoot();
            var variable = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax>()
                .Single(x => x.Identifier.ValueText == name);
            var creation = Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax>(variable.Initializer!.Value);
            var assignment = Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax>(Assert.Single(creation.Initializer!.Expressions));
            Assert.Equal("serId", assignment.Left.ToString());
            Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseExpression("\"shared-id\""), assignment.Right));
        }
    }

    [Fact]
    public void VisualDeclarations_RejectInvalidIdsPropertiesAndCollisions()
    {
        foreach (var (source, message) in new[]
        {
            (ExampleVisuals.Replace("serId = \"shared-id\"", "serId = \"\""), "serId must be a non-empty"),
            (ExampleVisuals.Replace("serId = \"shared-id\"", "other = \"shared-id\""), "Unknown or unsupported visual property"),
            (ExampleVisuals.Replace("serId = \"shared-id\"", "serId = 42"), "requires a constant string"),
            (ExampleVisuals.Replace("serId = \"shared-id\"", ""), "Missing required visual property"),
            (ExampleVisuals.Replace("serId = \"shared-id\"", "serId = \"shared-id\"\n    serId = \"second\""), "Duplicate visual property"),
            (ExampleVisuals + "\naspect secondPose:\n    serId = \"shared-id\"\nend\n", "Duplicate aspect serId"),
            (ExampleVisuals + "\nalternate-position secondPosition:\n    serId = \"shared-id\"\nend\n", "Duplicate alternate-position serId"),
            (ExampleVisuals.Replace("samplePosition", "samplePose"), "Duplicate or normalized-colliding visual")
        })
            Assert.Contains(Run(source).Diagnostics, d => d.GetMessage().Contains(message, StringComparison.Ordinal));
        Assert.Contains(Run(ExampleVisuals, "private Aspect other = new Aspect { serId = \"shared-id\" };").Diagnostics,
            d => d.GetMessage().Contains("Duplicate aspect serId"));
        Assert.Contains(Run(ExampleVisuals, "private AlternatePosition other = new AlternatePosition(\"shared-id\");").Diagnostics,
            d => d.GetMessage().Contains("Duplicate alternate-position serId"));
        Assert.Contains(Run(ExampleVisuals, "private Aspect samplePose = new Aspect();").Diagnostics,
            d => d.GetMessage().Contains("already has a C# declaration"));
    }

    [Fact]
    public void VisualDeclarations_MixedLanguageReferencesAndRename()
    {
        var result = Run(ExampleVisuals, "public Aspect FromCSharp() => samplePose; public AlternatePosition PositionFromCSharp() => samplePosition;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var authorTree = result.Compilation.SyntaxTrees.First(t => !SegusumGeneratedSource.IsGenerated(t));
        var compilation = result.Compilation.ReplaceSyntaxTree(authorTree, authorTree.WithFilePath("World.cs"));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.World")!,
            new[] { new DslSource("test.seg", ExampleVisuals) });
        foreach (var (line, column, kind, newName) in new[]
        {
            (2, 9, "aspect", "renamedPose"), (5, 21, "alternate-position", "renamedPosition")
        })
        {
            var definition = workspace.GetDefinition("test.seg", line, column);
            Assert.NotNull(definition);
            Assert.Equal(kind, definition!.DslSymbol!.Kind);
            var references = workspace.FindReferences("test.seg", line, column);
            Assert.Contains(references, r => r.Location.Language == "CSharp");
            Assert.Contains(references, r => r.Location.Language == "Segusum");
            var rename = workspace.RenameSymbol("test.seg", line, column, newName);
            Assert.True(rename.Succeeded, string.Join("; ", rename.Diagnostics.Select(d => d.Message)));
            Assert.Contains(rename.Edits, e => e.Path != "test.seg");
            Assert.DoesNotContain(rename.Edits, e => e.Path == "test.seg" && (e.Span.Line == 3 || e.Span.Line == 6));
        }
    }

    [Fact]
    public void VisualDeclarations_SelectiveMigrationPreservesOrderCommentsAndResidual()
    {
        const string input = """
            partial class World
            {
                // not part of migration
                int untouched = 2;

                /// <summary>Pose documentation.</summary>
                Aspect samplePose = new Aspect { serId = "same" }; // pose rationale
                //Aspect disabled = new Aspect { serId = "disabled" };
                AlternatePosition samplePosition = new AlternatePosition { serId = "same" };
                /** <summary>Second pose.</summary> */
                Aspect secondPose = new Aspect { serId = "second" };
                // belongs to residual
                int other = 3;
            }
            """;
        var migrated = ObjectDeclarationMigration.MigrateVisuals("sample.cs", input, "game");
        Assert.True(migrated.Succeeded, string.Join("; ", migrated.Diagnostics.Select(d => d.Reason)));
        Assert.Equal(2, migrated.AspectCount);
        Assert.Equal(1, migrated.AlternatePositionCount);
        var seg = Assert.Single(migrated.SegFiles).Value;
        Assert.Contains("/// <summary>Pose documentation.</summary>", seg);
        Assert.Contains("// pose rationale", seg);
        Assert.Contains("//Aspect disabled =", seg);
        Assert.Contains("/** <summary>Second pose.</summary> */", seg);
        Assert.DoesNotContain("not part of migration", seg);
        Assert.DoesNotContain("belongs to residual", seg);
        Assert.Contains("not part of migration", migrated.RemainingCSharp);
        Assert.Contains("belongs to residual", migrated.RemainingCSharp);
        Assert.Contains("int other = 3;", migrated.RemainingCSharp);
        Assert.DoesNotContain("samplePose =", migrated.RemainingCSharp);
        Assert.True(seg.IndexOf("aspect samplePose:", StringComparison.Ordinal) < seg.IndexOf("alternate-position samplePosition:", StringComparison.Ordinal));
        Assert.True(seg.IndexOf("alternate-position samplePosition:", StringComparison.Ordinal) < seg.IndexOf("aspect secondPose:", StringComparison.Ordinal));
        Assert.Equal(seg, ObjectDeclarationMigration.MigrateVisuals("sample.cs", input, "game").SegFiles["Aspects.seg"]);
        AssertGeneratedCompilationSucceeds(Run(seg));
        Assert.False(ObjectDeclarationMigration.MigrateVisuals("sample.cs", input.Replace("serId = \"second\"", "serId = \"same\""), "game").Succeeded);
        var root = Path.Combine(Path.GetTempPath(), "seg-visual-translations-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "Aspects.seg"), seg);
            Assert.Empty(new Segusum.Translator.Core.SourceStringExtractor().Extract(root, new[] { "Aspects.seg" }));
        }
        finally { Directory.Delete(root, true); }
    }

    private const string ExampleTextEntities = """
        world game
        explanation sampleReason:
            serId = "reason-id "
            text = "Sample reason[[annotation]]"
        end
        explanation-with-cont sampleContinuation:
            serId = "cont-id"
            text = "Sample continuation..."
        end
        text-input sampleQuestion:
            serId = "question-id"
            shortTitle = "Sample title"
            longIntro = "Sample prompt"
            preamboloExplanation = "Sample follow-up"
        end
        def reason ret Explanation:
            ret sampleReason
        end
        def continuation ret ExplanationWithCont:
            ret sampleContinuation
        end
        def question ret TextInput:
            ret sampleQuestion
        end
        """;

    [Fact]
    public void TextEntityDeclarations_GeneratePrivateFieldsAndOriginalConstructors()
    {
        var result = Run(ExampleTextEntities, "public Explanation ReasonFromCSharp() => sampleReason; public ExplanationWithCont ContinuationFromCSharp() => sampleContinuation; public TextInput QuestionFromCSharp() => sampleQuestion;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var world = result.Compilation.GetTypeByMetadataName("Demo.World")!;
        foreach (var (name, type) in new[] {
            ("sampleReason", "Seg.Explanation"), ("sampleContinuation", "Seg.ExplanationWithCont"), ("sampleQuestion", "Seg.TextInput") })
        {
            var field = Assert.IsAssignableFrom<IFieldSymbol>(Assert.Single(world.GetMembers(name)));
            Assert.Equal(Accessibility.Private, field.DeclaredAccessibility);
            Assert.False(field.IsStatic);
            Assert.Equal(type, field.Type.ToDisplayString());
        }
        var code = Generated(result);
        Assert.Contains("new Explanation(\"reason-id \", \"Sample reason[[annotation]]\".translatable())", code);
        Assert.Contains("new ExplanationWithCont(\"cont-id\", \"Sample continuation...\".translatable())", code);
        Assert.Contains("new TextInput(serId: \"question-id\", shortTitle: \"Sample title\".translatable(), longIntro: \"Sample prompt\".translatable(), preamboloExplanation: \"Sample follow-up\".translatable())", code);
        Assert.DoesNotContain("introBeforeSecondTextbox:", code);
        Assert.DoesNotContain("\"reason-id \".translatable()", code);
        var allOptions = Run(ExampleTextEntities.Replace("    preamboloExplanation =", "    introBeforeSecondTextbox = \"Second prompt\"\n    preamboloExplanation ="));
        Assert.Empty(allOptions.Diagnostics);
        AssertGeneratedCompilationSucceeds(allOptions);
        Assert.Contains("introBeforeSecondTextbox: \"Second prompt\".translatable()", Generated(allOptions));
    }

    [Fact]
    public void TextEntityDeclarations_RejectInvalidIdsPropertiesAndCollisions()
    {
        // Raw string literals preserve the checkout's physical line endings.
        // Normalize before mutations that match a complete line.
        var fixture = ExampleTextEntities.Replace("\r\n", "\n");
        foreach (var (source, message) in new[]
        {
            (fixture.Replace("serId = \"reason-id \"", "serId = \"\""), "serId must be a non-empty"),
            (fixture.Replace("text = \"Sample reason[[annotation]]\"", "extra = \"x\""), "Unknown or unsupported text entity property"),
            (fixture.Replace("text = \"Sample reason[[annotation]]\"", "text = 42"), "requires a constant string"),
            (fixture.Replace("    longIntro = \"Sample prompt\"\n", ""), "Missing required text entity property 'longIntro'"),
            (fixture.Replace("text = \"Sample reason[[annotation]]\"", "text = \"a\"\n    text = \"b\""), "Duplicate text entity property"),
            (fixture + "\nexplanation otherReason:\n    serId = \"reason-id \"\n    text = \"Another reason\"\nend\n", "Duplicate explanation serId"),
            (fixture + "\ntext-input otherQuestion:\n    serId = \"question-id\"\n    shortTitle = \"Other\"\n    longIntro = \"Prompt\"\nend\n", "Duplicate text-input serId"),
            (fixture.Replace("sampleContinuation", "sampleReason"), "Duplicate or normalized-colliding text entity")
        })
        {
            Assert.NotEqual(fixture, source);
            var diagnostics = Run(source).Diagnostics;
            Assert.True(diagnostics.Any(d => d.GetMessage().Contains(message, StringComparison.Ordinal)),
                $"Expected diagnostic: {message}. Actual: {string.Join(" | ", diagnostics.Select(d => d.GetMessage()))}");
        }
        Assert.Contains(Run(ExampleTextEntities, "private Explanation other = new(\"reason-id \", \"other\");").Diagnostics,
            d => d.GetMessage().Contains("Duplicate explanation serId"));
        Assert.Contains(Run(ExampleTextEntities, "private TextInput other = new TextInput(longIntro: \"prompt\", serId: \"question-id\", shortTitle: \"title\");").Diagnostics,
            d => d.GetMessage().Contains("Duplicate text-input serId"));
        Assert.Contains(Run(ExampleTextEntities, "private Explanation sampleReason = new Explanation(\"other\", \"Other\");").Diagnostics,
            d => d.GetMessage().Contains("already has a C# declaration"));
        var distinctWhitespace = Run(fixture + "\nexplanation otherReason:\n    serId = \"reason-id\"\n    text = \"Other\"\nend\n");
        Assert.Empty(distinctWhitespace.Diagnostics);
        AssertGeneratedCompilationSucceeds(distinctWhitespace);
    }

    [Fact]
    public void TextEntityDeclarations_MixedLanguageReferencesAndRename()
    {
        var result = Run(ExampleTextEntities, "public Explanation ReasonFromCSharp() => sampleReason; public ExplanationWithCont ContinuationFromCSharp() => sampleContinuation; public TextInput QuestionFromCSharp() => sampleQuestion;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var authorTree = result.Compilation.SyntaxTrees.First(t => !SegusumGeneratedSource.IsGenerated(t));
        var compilation = result.Compilation.ReplaceSyntaxTree(authorTree, authorTree.WithFilePath("World.cs"));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.World")!,
            new[] { new DslSource("test.seg", ExampleTextEntities) });
        var lines = ExampleTextEntities.Split('\n');
        foreach (var (kind, name, newName) in new[]
        {
            ("explanation", "sampleReason", "renamedReason"),
            ("explanation-with-cont", "sampleContinuation", "renamedContinuation"),
            ("text-input", "sampleQuestion", "renamedQuestion")
        })
        {
            var line = Array.FindIndex(lines, x => x.StartsWith(kind + " " + name + ":", StringComparison.Ordinal)) + 1;
            var column = lines[line - 1].IndexOf(name, StringComparison.Ordinal) + 1;
            var definition = workspace.GetDefinition("test.seg", line, column);
            Assert.NotNull(definition);
            Assert.Equal(kind, definition!.DslSymbol!.Kind);
            var references = workspace.FindReferences("test.seg", line, column);
            Assert.Contains(references, r => r.Location.Language == "CSharp");
            Assert.Contains(references, r => r.Location.Language == "Segusum");
            var rename = workspace.RenameSymbol("test.seg", line, column, newName);
            Assert.True(rename.Succeeded, string.Join("; ", rename.Diagnostics.Select(d => d.Message)));
            Assert.Contains(rename.Edits, e => e.Path != "test.seg");
            Assert.DoesNotContain(rename.Edits, e => e.Path == "test.seg" && lines[e.Span.Line - 1].TrimStart().StartsWith("serId", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void TextEntityDeclarations_MigrateExplicitImplicitNamedAndOptionalConstructors()
    {
        const string input = """
            partial class World
            {
                // not part of migration
                int untouched = 2;

                /// <summary>Reason documentation.</summary>
                Explanation sampleReason = new Explanation("reason-id ", "Sample reason[[annotation]]".translatable()); // rationale
                ExplanationWithCont sampleContinuation = new("cont-id", "Sample continuation...".translatable());
                TextInput sampleQuestion = new TextInput(
                    serId: "question-id",
                    shortTitle: "Sample title".translatable(),
                    // belongs to the prompt
                    longIntro: "Sample prompt".translatable(),
                    preamboloExplanation: "Sample follow-up".translatable()
                );
                // belongs to residual
                int other = 3;
            }
            """;
        var migrated = ObjectDeclarationMigration.MigrateTextEntities("sample.cs", input, "game");
        Assert.True(migrated.Succeeded, string.Join("; ", migrated.Diagnostics.Select(d => d.Reason)));
        Assert.Equal(2, migrated.ExplanationCount);
        Assert.Equal(1, migrated.TextInputCount);
        Assert.Equal(2, migrated.SegFiles.Count);
        var explanations = migrated.SegFiles["Explanations.seg"];
        var questions = migrated.SegFiles["TextInputs.seg"];
        Assert.Contains("serId = \"reason-id \"", explanations);
        Assert.Contains("Sample reason[[annotation]]", explanations);
        Assert.Contains("/// <summary>Reason documentation.</summary>", explanations);
        Assert.Contains("// rationale", explanations);
        Assert.Contains("// belongs to the prompt", questions);
        Assert.Contains("preamboloExplanation = \"Sample follow-up\"", questions);
        Assert.DoesNotContain("introBeforeSecondTextbox", questions);
        Assert.DoesNotContain("belongs to residual", explanations + questions);
        Assert.DoesNotContain("not part of migration", explanations + questions);
        Assert.Contains("// not part of migration", migrated.RemainingCSharp);
        Assert.Contains("// belongs to residual", migrated.RemainingCSharp);
        Assert.Contains("int other = 3;", migrated.RemainingCSharp);
        Assert.DoesNotContain("sampleReason =", migrated.RemainingCSharp);
        Assert.DoesNotContain("sampleQuestion =", migrated.RemainingCSharp);
        var again = ObjectDeclarationMigration.MigrateTextEntities("sample.cs", input, "game");
        Assert.Equal(migrated.RemainingCSharp, again.RemainingCSharp);
        Assert.Equal(explanations, again.SegFiles["Explanations.seg"]);
        Assert.Equal(questions, again.SegFiles["TextInputs.seg"]);
        AssertGeneratedCompilationSucceeds(Run(explanations));
        AssertGeneratedCompilationSucceeds(Run(questions));
        var invalid = ObjectDeclarationMigration.MigrateTextEntities("sample.cs",
            input.Replace("\"Sample reason[[annotation]]\".translatable()", "\"untranslated\""), "game");
        Assert.False(invalid.Succeeded);
        Assert.Empty(invalid.SegFiles);
        Assert.False(ObjectDeclarationMigration.MigrateTextEntities("sample.cs",
            input.Replace("preamboloExplanation:", "unknownParameter:"), "game").Succeeded);
        var root = Path.Combine(Path.GetTempPath(), "seg-text-entity-translations-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var file in migrated.SegFiles) File.WriteAllText(Path.Combine(root, file.Key), file.Value);
            var values = new Segusum.Translator.Core.DslSourceStringExtractor().Extract(root)
                .Select(x => x.Value).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "Sample continuation...", "Sample follow-up", "Sample prompt", "Sample reason[[annotation]]", "Sample title" }, values);
        }
        finally { Directory.Delete(root, true); }
    }

    private const string ExplicitNamedCutsceneFixture = """
        world game
        named-cutscene-id sampleScene:
            serId = "historical-scene-id"
            title = "Sample scene"
        end
        def wasSampleSeen ret bool:
            ret (namedCutSceneIsSeen sampleScene)
        end
        def playSample:
            named-cutscene sampleScene "Sample scene" curRoom:
                nar "Sample narration"
            end
        end
        def playImplicit:
            named-cutscene anotherScene "Another scene" curRoom:
                nar "Other narration"
            end
        end
        """;

    [Fact]
    public void ExplicitNamedCutsceneIds_GenerateSingleFieldAndPreserveHistoricalId()
    {
        var result = Run(ExplicitNamedCutsceneFixture, "public NamedCutSceneId GetSample() => sampleScene;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var field = Assert.Single(result.Compilation.GetTypeByMetadataName("Demo.World")!.GetMembers("sampleScene").OfType<IFieldSymbol>());
        Assert.Equal(Accessibility.Private, field.DeclaredAccessibility);
        Assert.False(field.IsStatic);
        Assert.Equal("Seg.NamedCutSceneId", field.Type.ToDisplayString());
        var generated = Generated(result);
        Assert.Contains("serId = \"historical-scene-id\", titleUntranslated = \"Sample scene\".translatable()", generated);
        Assert.Contains("public NamedCutSceneId anotherScene", generated);
        Assert.Contains("using (namedCutScene(sampleScene, curRoom))", generated);
        var tree = result.Compilation.SyntaxTrees.First(t => !SegusumGeneratedSource.IsGenerated(t));
        var compilation = result.Compilation.ReplaceSyntaxTree(tree, tree.WithFilePath("World.cs"));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.World")!,
            new[] { new DslSource("test.seg", ExplicitNamedCutsceneFixture) });
        var definition = workspace.GetDefinition("test.seg", 2, 20);
        Assert.NotNull(definition);
        Assert.Equal("named-cutscene-id", definition!.DslSymbol!.Kind);
        var rename = workspace.RenameSymbol("test.seg", 2, 20, "renamedScene");
        Assert.True(rename.Succeeded, string.Join("; ", rename.Diagnostics.Select(d => d.Message)));
        Assert.Contains(rename.Edits, e => e.Path != "test.seg");
        Assert.Contains(rename.Edits, e => e.Path == "test.seg" && e.Span.Line == 10);
        Assert.DoesNotContain(rename.Edits, e => e.Path == "test.seg" && e.Span.Line == 3);
    }

    [Fact]
    public void ExplicitNamedCutsceneIds_RequireBothPropertiesAndRejectCollisions()
    {
        var fixture = ExplicitNamedCutsceneFixture.Replace("\r\n", "\n");
        foreach (var (source, expected) in new[]
        {
            (fixture.Replace("    serId = \"historical-scene-id\"\n", ""), "Missing required named-cutscene-id property 'serId'"),
            (fixture.Replace("    title = \"Sample scene\"\n", ""), "Missing required named-cutscene-id property 'title'"),
            (fixture.Replace("serId = \"historical-scene-id\"", "serId = 42"), "require constant strings"),
            (fixture.Replace("serId = \"historical-scene-id\"", "serId = \"\""), "serId must not be empty"),
            (fixture.Replace("title = \"Sample scene\"", "title = \"Different title\""), "title differs"),
            (fixture.Replace("historical-scene-id", "anotherScene"), "Duplicate NamedCutSceneId serId"),
            (fixture + "\nnamed-cutscene-id secondScene:\n    serId = \"historical-scene-id\"\n    title = \"Second\"\nend\n", "Duplicate NamedCutSceneId serId"),
            (fixture + "\nnamed-cutscene-id sampleScene:\n    serId = \"other-id\"\n    title = \"Second\"\nend\n", "Duplicate named-cutscene-id declaration")
        })
        {
            Assert.NotEqual(fixture, source);
            var diagnostics = Run(source).Diagnostics;
            Assert.Contains(diagnostics, d => d.GetMessage().Contains(expected, StringComparison.Ordinal));
        }
        Assert.Contains(Run(fixture, "private NamedCutSceneId sampleScene = new();").Diagnostics,
            d => d.GetMessage().Contains("Invalid or colliding named-cutscene-id"));
        Assert.Contains(Run(fixture, "private NamedCutSceneId previousScene = new() { serId = \"historical-scene-id\" };").Diagnostics,
            d => d.GetMessage().Contains("Duplicate NamedCutSceneId serId"));
    }

    [Fact]
    public void ExplicitNamedCutsceneIds_MigrateOnlySelectedFieldsAndTranslatedTitles()
    {
        const string input = """
            partial class World
            {
                // named scene comment
                NamedCutSceneId sampleScene = new NamedCutSceneId
                {
                    serId = "historical-scene-id",
                    // preserve title comment
                    titleUntranslated = "Sample scene".translatable()
                };
                private int retained = 1;
                // unrelated comment
                private bool alreadySeen() { return namedCutSceneIsSeen(sampleScene); }
            }
            """;
        var migrated = ObjectDeclarationMigration.MigrateNamedCutsceneIds("Objects.cs", input, "game");
        Assert.True(migrated.Succeeded, string.Join("; ", migrated.Diagnostics.Select(d => d.Reason)));
        Assert.Equal(1, migrated.Count);
        var seg = migrated.SegFiles["NamedCutScenes.seg"];
        Assert.Contains("named-cutscene-id sampleScene:", seg);
        Assert.Contains("serId = \"historical-scene-id\"", seg);
        Assert.Contains("title = \"Sample scene\"", seg);
        Assert.Contains("// preserve title comment", seg);
        Assert.Contains("private int retained = 1;", migrated.RemainingCSharp);
        Assert.Contains("namedCutSceneIsSeen(sampleScene)", migrated.RemainingCSharp);
        Assert.Contains("// unrelated comment", migrated.RemainingCSharp);
        Assert.DoesNotContain("NamedCutSceneId sampleScene", migrated.RemainingCSharp);
        AssertGeneratedCompilationSucceeds(Run(seg, "private bool alreadySeen() => namedCutSceneIsSeen(sampleScene);"));
        Assert.False(ObjectDeclarationMigration.MigrateNamedCutsceneIds("Objects.cs", input.Replace(".translatable()", ""), "game").Succeeded);
        var again = ObjectDeclarationMigration.MigrateNamedCutsceneIds("Objects.cs", input, "game");
        Assert.Equal(seg, again.SegFiles["NamedCutScenes.seg"]);
        Assert.Equal(migrated.RemainingCSharp, again.RemainingCSharp);
        var directory = Path.Combine(Path.GetTempPath(), "seg-named-cutscene-ids-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "NamedCutScenes.seg"), seg);
            Assert.Equal("Sample scene", Assert.Single(new Segusum.Translator.Core.DslSourceStringExtractor().Extract(directory)).Value);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void PrivateHelpers_SelectiveMigrationPreservesSignaturesAndResidual()
    {
        const string functions = """
            world game
            def existing ret bool:
                ret true
            end
            """;
        const string source = """
            partial class World
            {
                private bool ready;
                // exterior note stays in C#
                private bool checkReady()
                {
                    // interior note moves with the function
                    return ready;
                }
                bool inverseReady()
                {
                    return !checkReady();
                }
                private void changeReady(bool value)
                {
                    ready = value;
                }
                public bool PublicCheck() { return checkReady(); }
                private static bool StaticCheck() { return true; }
                private void Update(ref bool value) { value = false; }
                private void Lambda() { System.Action callback = () => { }; }
                private void Loop() { while (ready) { ready = false; } }
                private bool existing() { return false; }
            }
            """;
        var input = new[] { new DslSource("Helpers.cs", source) };
        var migrated = CSharpToSegTranspiler.MigratePrivateHelpers(new DslSource("Functions.seg", functions), input);
        Assert.True(migrated.Succeeded, string.Join("; ", migrated.Diagnostics.Select(d => d.Reason)));
        Assert.Equal(new[] { "checkReady", "inverseReady", "changeReady" }, migrated.Migrated);
        Assert.Equal(6, migrated.Retained.Count);
        Assert.StartsWith(functions, migrated.SegText);
        var residual = migrated.RemainingCSharp["Helpers.cs"];
        Assert.Contains("// exterior note stays in C#", residual);
        Assert.DoesNotContain("// interior note", residual);
        Assert.Contains("// interior note moves with the function", migrated.SegText);
        Assert.Contains("public bool PublicCheck() { return checkReady(); }", residual);
        Assert.Contains("private static bool StaticCheck()", residual);
        Assert.Contains("private void Update(ref bool value)", residual);
        Assert.Contains("private void Lambda()", residual);
        Assert.Contains("private void Loop()", residual);
        Assert.Contains("private bool existing()", residual);
        Assert.DoesNotContain("private bool checkReady()", residual);
        Assert.DoesNotContain("bool inverseReady()", residual);
        Assert.DoesNotContain("private void changeReady(", residual);
        var result = Run(migrated.SegText, "private bool ready; public bool PublicCheck() => checkReady();");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var again = CSharpToSegTranspiler.MigratePrivateHelpers(new DslSource("Functions.seg", functions), input);
        Assert.Equal(migrated.SegText, again.SegText);
        Assert.Equal(residual, again.RemainingCSharp["Helpers.cs"]);
    }

    [Fact]
    public void PrivateHelpers_DoesNotRemoveOverloadsOrSpecialMethods()
    {
        const string source = """
            partial class World
            {
                private bool shared() { return true; }
                private bool shared(int value) { return value == 0; }
                private bool safe() { return true; }
                protected override void configureObjectLinks() { }
                private void ByRefCall() { Update(ref state); }
                private void UsingResource() { using (resource()) { helper(); } }
            }
            """;
        var migrated = CSharpToSegTranspiler.MigratePrivateHelpers(new DslSource("Functions.seg", "world game\n"),
            new[] { new DslSource("Helpers.cs", source) });
        Assert.True(migrated.Succeeded, string.Join("; ", migrated.Diagnostics.Select(d => d.Reason)));
        Assert.Equal("safe", Assert.Single(migrated.Migrated));
        Assert.Equal(5, migrated.Retained.Count);
        Assert.Contains("private bool shared()", migrated.RemainingCSharp["Helpers.cs"]);
        Assert.Contains("private bool shared(int value)", migrated.RemainingCSharp["Helpers.cs"]);
    }

    private const string ExplanationLinksEntities = """
        world game
        explanation sampleA:
            serId = "a-id"
            text = "Reason A"
        end
        explanation sampleB:
            serId = "b-id"
            text = "Reason B"
        end
        explanation-with-cont sampleContinuation:
            serId = "cont-id"
            text = "Continuation"
        end
        object sampleItem:
            loId = "item-id"
            name = "Item"
        end
        object sampleAction:
            loId = "action-id"
            name = "Action"
        end
        character sampleActor:
            loId = "actor-id"
            name = "Actor"
        end
        objective sampleGoal:
            serId = "goal-id"
            nameReadable = "Goal"
        end
        objective otherGoal:
            serId = "other-id"
            nameReadable = "Other goal"
        end
        text-input sampleQuestion:
            serId = "question-id"
            shortTitle = "Question"
            longIntro = "Prompt"
            exclude-exp sampleB
        end
        """;

    private const string ExplanationLinksCSharp = """
        partial class World
        {
            public override Explanation[] getGlobalExplanations()
            {
                Explanation[] globalGroup = [sampleA, sampleB];
                return globalGroup;
            }

            protected override void configureObjectLinks()
            {
                Explanation[] globalGroup = getGlobalExplanations();
                registerExplanationGroup(globalGroup, "Global prompt".translatable());
                Explanation[] localGroup = [sampleB];
                registerExplanationGroup(localGroup, "Local prompt".translatable());
                LogicObj[] actionFamily = [sampleItem, sampleAction];
                registerUseWithExplanationFamily(actionFamily);
                registerUseWithExplanationContext(sampleActor, () => ready && !blocked,
                    localGroup, "Context prompt".translatable(), actionFamily);
                Explanation[] continuationGroup = [sampleA];
                // historical link note
                explanationsToExcludeOfLo.Add(sampleItem.loId, [sampleA.expId]);
                explanationsToExcludeOfObjective.Add(sampleGoal.serId, [sampleA.expId]);
                foreach (var ob in getAllObjectives())
                {
                    if (ob != otherGoal)
                    {
                        if (explanationsToExcludeOfObjective.ContainsKey(ob.serId))
                        {
                            explanationsToExcludeOfObjective[ob.serId].Add(sampleB.expId);
                        }
                        else
                        {
                            explanationsToExcludeOfObjective.Add(ob.serId, [sampleB.expId]);
                        }
                    }
                }
                sampleItem.CustomExplanations = localGroup;
                sampleItem.CustomExplanationsIntro = "Item prompt".translatable();
                sampleItem.CustomExplanationsFailureTemplate = "{1} {2}".translatable();
                sampleGoal.CustomExplanations = localGroup;
                sampleContinuation.Continuations = continuationGroup;
                sampleQuestion.tiCorrectExplanation = sampleA;
                foreach (var ti in getAllTextInputs())
                {
                    if (ti.tiCorrectExplanation != null)
                    {
                        {
                            ti.tiVisibleExplanations = globalGroup;
                        }
                    }
                }
            }

            // unrelated member
            int preserved = 1;
        }
        """;

    private static ExplanationLinksMigrationOutput MigrateExplanationLinksFixture(string? csharp = null, string? entities = null) =>
        CSharpToSegTranspiler.MigrateExplanationLinks(new DslSource("Links.cs", csharp ?? ExplanationLinksCSharp),
            new[] { new DslSource("Entities.seg", entities ?? ExplanationLinksEntities) });

    private static string CombinedExplanationLinksFixture(ExplanationLinksMigrationOutput migration)
    {
        Assert.True(migration.Succeeded, string.Join("; ", migration.Diagnostics.Select(d => d.Reason)));
        return migration.SegFiles["Entities.seg"] + "\n" +
            string.Join("\n", migration.SegFiles["ExplanationGroups.seg"].Replace("\r\n", "\n").Split('\n').Skip(1));
    }

    [Fact]
    public void ExplanationLinks_MigrationPreservesAllKindsAndExistingRules()
    {
        var migrated = MigrateExplanationLinksFixture();
        var combined = CombinedExplanationLinksFixture(migrated);
        Assert.Equal(3, migrated.Groups);
        Assert.Equal(1, migrated.Families);
        Assert.Equal(1, migrated.Contexts);
        Assert.Equal(2, migrated.CustomGroups);
        Assert.Equal(1, migrated.ObjectExclusions);
        Assert.Equal(1, migrated.ObjectiveExclusions);
        Assert.Equal(1, migrated.Continuations);
        Assert.Equal(1, migrated.CorrectExplanations);
        Assert.Equal(1, migrated.GeneralExclusions);
        Assert.Equal(1, migrated.TextInputDefaults);
        Assert.Contains("// historical link note", migrated.RemainingCSharp);
        Assert.Contains("// unrelated member", migrated.RemainingCSharp);
        Assert.Contains("int preserved = 1;", migrated.RemainingCSharp);
        Assert.DoesNotContain("override void configureObjectLinks", migrated.RemainingCSharp);
        Assert.DoesNotContain("override Explanation[] getGlobalExplanations", migrated.RemainingCSharp);
        var parsed = DslParser.Parse(new DslSource("Combined.seg", combined));
        Assert.Empty(parsed.Diagnostics);
        var groups = parsed.Document.Declarations.OfType<ExpGroupDeclaration>().ToArray();
        Assert.Equal(new[] { "globalGroup", "localGroup", "continuationGroup" }, groups.Select(g => g.Name));
        Assert.True(groups[0].Global);
        Assert.Equal(new[] { "sampleA", "sampleB" }, groups[0].Members.Select(x => x.Name));
        Assert.Null(groups[2].Intro);
        var textInput = parsed.Document.Declarations.OfType<TextEntityDeclaration>().Single(x => x.Keyword == "text-input");
        Assert.Equal("sampleA", textInput.CorrectExplanation!.Name);
        Assert.Equal("sampleB", Assert.Single(textInput.ExcludedExplanations).Name);
        var general = Assert.Single(parsed.Document.Declarations.OfType<ExpObjectiveExclusionDeclaration>());
        Assert.Equal("sampleB", general.Explanation.Name);
        Assert.Equal("otherGoal", Assert.Single(general.Exceptions).Name);
        var again = MigrateExplanationLinksFixture();
        Assert.Equal(migrated.SegFiles["Entities.seg"], again.SegFiles["Entities.seg"]);
        Assert.Equal(migrated.SegFiles["ExplanationGroups.seg"], again.SegFiles["ExplanationGroups.seg"]);
        Assert.Equal(migrated.RemainingCSharp, again.RemainingCSharp);

        Assert.False(MigrateExplanationLinksFixture(ExplanationLinksCSharp.Replace("sampleGoal.serId", "sampleGoal.nameReadable")).Succeeded);
        Assert.False(MigrateExplanationLinksFixture(ExplanationLinksCSharp.Replace("sampleB.expId]);", "sampleA.expId]);")).Succeeded);
        Assert.False(MigrateExplanationLinksFixture(ExplanationLinksCSharp.Replace("ti.tiCorrectExplanation != null", "ti.tiCorrectExplanation == null")).Succeeded);
        Assert.False(MigrateExplanationLinksFixture(ExplanationLinksCSharp.Replace("registerUseWithExplanationFamily(actionFamily);",
            "registerUseWithExplanationFamily(actionFamily);\n                unknownConfiguration();")).Succeeded);
    }

    [Fact]
    public void ExplanationLinks_GenerateOriginalInitializationPhaseAndLiveContext()
    {
        var combined = CombinedExplanationLinksFixture(MigrateExplanationLinksFixture());
        var result = Run(combined, "private bool ready; private bool blocked;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var generated = Generated(result);
        Assert.Contains("getGlobalExplanations() => new Explanation[] { this.sampleA, this.sampleB };", generated);
        Assert.Contains("this.globalGroup = getGlobalExplanations();", generated);
        Assert.Contains("registerExplanationGroup(this.globalGroup, \"Global prompt\".translatable());", generated);
        Assert.Contains("registerExplanationGroup(this.localGroup, \"Local prompt\".translatable());", generated);
        Assert.DoesNotContain("registerExplanationGroup(this.continuationGroup", generated);
        Assert.Contains("registerUseWithExplanationFamily(this.actionFamily);", generated);
        Assert.Contains("registerUseWithExplanationContext(this.sampleActor, () => ", generated);
        Assert.Contains("ready &&", generated);
        Assert.Contains("\"Context prompt\".translatable(), this.actionFamily", generated);
        Assert.Contains("this.sampleItem.CustomExplanations = this.localGroup;", generated);
        Assert.Contains("this.sampleGoal.CustomExplanations = this.localGroup;", generated);
        Assert.Contains("this.sampleItem.CustomExplanationsIntro = \"Item prompt\".translatable();", generated);
        Assert.Contains("this.sampleContinuation.Continuations = this.continuationGroup;", generated);
        Assert.Contains("this.sampleQuestion.tiCorrectExplanation = this.sampleA;", generated);
        Assert.Contains("__segTextInput.tiVisibleExplanations = this.globalGroup;", generated);
        Assert.Contains("object.ReferenceEquals(__segObjective, this.otherGoal)", generated);
        var root = CSharpSyntaxTree.ParseText(generated).GetRoot();
        var method = Assert.Single(root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>(),
            m => m.Identifier.ValueText == "configureObjectLinks");
        var body = method.Body!.ToString();
        Assert.True(body.IndexOf("explanationsToExcludeOfObjective.Add(this.sampleGoal.serId", StringComparison.Ordinal) <
            body.IndexOf("foreach (var __segObjective", StringComparison.Ordinal));
        Assert.True(body.IndexOf("this.sampleQuestion.tiCorrectExplanation", StringComparison.Ordinal) <
            body.IndexOf("foreach (var __segTextInput", StringComparison.Ordinal));
        Assert.Contains("explanationIsVisibleForTextInput", generated); // existing exclude-exp semantics
        var item = Assert.Single(root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax>(),
            v => v.Identifier.ValueText == "sampleItem");
        Assert.DoesNotContain("CustomExplanations", item.Initializer!.ToString());
        var directory = Path.Combine(Path.GetTempPath(), "seg-exp-links-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "Combined.seg"), combined);
            var strings = new Segusum.Translator.Core.DslSourceStringExtractor().Extract(directory).Select(x => x.Value).ToArray();
            Assert.Contains("Global prompt", strings);
            Assert.Contains("Local prompt", strings);
            Assert.Contains("Context prompt", strings);
            Assert.Contains("Item prompt", strings);
            Assert.Contains("{1} {2}", strings);
            Assert.DoesNotContain("globalGroup", strings);
            Assert.DoesNotContain("a-id", strings);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void ExplanationLinks_RejectInvalidReferencesAndConflictingOverrides()
    {
        var combined = CombinedExplanationLinksFixture(MigrateExplanationLinksFixture());
        foreach (var (source, expected) in new[]
        {
            (combined.Replace("CustomExplanations = localGroup", "CustomExplanations = actionFamily"), "exp-group requires"),
            (combined.Replace("exclude-exp sampleA", "exclude-exp sampleItem"), "Explanation link requires"),
            (combined.Replace("group = localGroup", "group = sampleA"), "exp-group requires"),
            (combined.Replace("exp-context actionFamily:", "exp-context localGroup:"), "exp-family requires"),
            (combined.Replace("except otherGoal", "except sampleItem"), "Objective exception requires"),
            (combined + "\nexp-group duplicateGlobal:\n    global = true\n    sampleA\nend\n", "Only one global exp-group"),
            (combined + "\ndefault-text-input-exp-group localGroup\n", "Duplicate default-text-input-exp-group")
        })
        {
            Assert.NotEqual(combined, source);
            var diagnostics = Run(source, "private bool ready; private bool blocked;").Diagnostics;
            Assert.True(diagnostics.Any(d => d.GetMessage().Contains(expected, StringComparison.Ordinal)),
                $"Expected {expected}; actual: {string.Join(" | ", diagnostics.Select(d => d.GetMessage()))}");
        }
        Assert.Contains(Run(combined, "private bool ready; private bool blocked; protected override void configureObjectLinks() {}").Diagnostics,
            d => d.GetMessage().Contains("configureObjectLinks already has a C# override"));
        Assert.Contains(Run(combined, "private bool ready; private bool blocked; public override Explanation[] getGlobalExplanations() => null!;").Diagnostics,
            d => d.GetMessage().Contains("getGlobalExplanations already has a C# override"));
    }

    [Fact]
    public void ExplanationLinks_GroupReferencesParticipateInSemanticRename()
    {
        var combined = CombinedExplanationLinksFixture(MigrateExplanationLinksFixture());
        var result = Run(combined, "private bool ready; private bool blocked; public Explanation[] GetGroup() => localGroup;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var authorTree = result.Compilation.SyntaxTrees.First(t => !SegusumGeneratedSource.IsGenerated(t));
        var compilation = result.Compilation.ReplaceSyntaxTree(authorTree, authorTree.WithFilePath("World.cs"));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.World")!,
            new[] { new DslSource("test.seg", combined) });
        var lines = combined.Split('\n');
        var line = Array.FindIndex(lines, x => x.Contains("CustomExplanations = localGroup", StringComparison.Ordinal)) + 1;
        var col = lines[line - 1].IndexOf("localGroup", StringComparison.Ordinal) + 1;
        var definition = workspace.GetDefinition("test.seg", line, col);
        Assert.NotNull(definition);
        Assert.Equal("exp-group", definition!.DslSymbol!.Kind);
        var rename = workspace.RenameSymbol("test.seg", line, col, "renamedGroup");
        Assert.True(rename.Succeeded, string.Join("; ", rename.Diagnostics.Select(d => d.Message)));
        Assert.Contains(rename.Edits, e => e.Path == "test.seg" && e.Span.Line == line);
        Assert.Contains(rename.Edits, e => e.Path != "test.seg");
    }

    private const string ExplanationVisibilityFixture = """
        world game
        explanation sampleReason:
            serId = "reason-id"
            text = "Reason"
            visible-when (ready and (not blocked))
        end
        explanation secondReason:
            serId = "second-id"
            text = "Second"
        end
        text-input sampleQuestion:
            serId = "question-id"
            shortTitle = "Question"
            longIntro = "Prompt"
            exclude-exp sampleReason
            exclude-exp secondReason
        end
        """;

    [Fact]
    public void ExplanationVisibility_GeneratesIndependentOverridesAndTrueFallbacks()
    {
        var result = Run(ExplanationVisibilityFixture, "private bool ready; private bool blocked;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var code = Generated(result);
        Assert.Contains("explanationIsVisible(Explanation ex)", code);
        Assert.Contains("object.ReferenceEquals(ex, this.sampleReason)", code);
        Assert.Contains("ready &&", code);
        Assert.Contains("!blocked", code);
        Assert.DoesNotContain("object.ReferenceEquals(ex, this.secondReason)", code);
        Assert.Contains("explanationIsVisibleForTextInput(TextInput ti, Explanation e)", code);
        Assert.Contains("!object.ReferenceEquals(e, this.sampleReason) && !object.ReferenceEquals(e, this.secondReason)", code);
        var root = CSharpSyntaxTree.ParseText(code).GetRoot();
        foreach (var name in new[] { "explanationIsVisible", "explanationIsVisibleForTextInput" })
        {
            var method = Assert.Single(root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>(),
                m => m.Identifier.ValueText == name);
            Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement("return true;"), method.Body!.Statements.Last()));
        }
        var onlyVisible = Run(ExplanationVisibilityFixture.Replace("exclude-exp sampleReason", "").Replace("exclude-exp secondReason", ""),
            "private bool ready; private bool blocked; public override bool explanationIsVisibleForTextInput(TextInput ti, Explanation e) => false;");
        Assert.Empty(onlyVisible.Diagnostics);
        AssertGeneratedCompilationSucceeds(onlyVisible);
    }

    [Fact]
    public void ExplanationVisibility_RejectsInvalidRulesAndOverrides()
    {
        foreach (var (source, expected) in new[]
        {
            (ExplanationVisibilityFixture.Replace("visible-when (ready and (not blocked))", "visible-when 123"), "visible-when must return bool"),
            (ExplanationVisibilityFixture.Replace("visible-when (ready and (not blocked))", "visible-when ready\n    visible-when blocked"), "Duplicate visible-when"),
            (ExplanationVisibilityFixture.Replace("exclude-exp secondReason", "exclude-exp sampleReason"), "Duplicate exclude-exp"),
            (ExplanationVisibilityFixture.Replace("exclude-exp secondReason", "exclude-exp sampleQuestion"), "exclude-exp requires a reference to an Explanation"),
            (ExplanationVisibilityFixture.Replace("exclude-exp secondReason", "exclude-exp missingReason"), "Unknown identifier"),
            (ExplanationVisibilityFixture.Replace("exclude-exp secondReason", "visible-when ready"), "visible-when is only supported on explanation"),
            (ExplanationVisibilityFixture.Replace("visible-when (ready and (not blocked))", "exclude-exp secondReason"), "exclude-exp is only supported on text-input")
        })
        {
            Assert.NotEqual(ExplanationVisibilityFixture, source);
            var diagnostics = Run(source, "private bool ready; private bool blocked;").Diagnostics;
            Assert.True(diagnostics.Any(d => d.GetMessage().Contains(expected, StringComparison.Ordinal)),
                $"Expected {expected}; actual: {string.Join(" | ", diagnostics.Select(d => d.GetMessage()))}");
        }
        Assert.Contains(Run(ExplanationVisibilityFixture, "private bool ready; private bool blocked; public override bool explanationIsVisible(Explanation ex) => true;").Diagnostics,
            d => d.GetMessage().Contains("explanationIsVisible already has a C# override"));
        Assert.Contains(Run(ExplanationVisibilityFixture, "private bool ready; private bool blocked; public override bool explanationIsVisibleForTextInput(TextInput ti, Explanation e) => true;").Diagnostics,
            d => d.GetMessage().Contains("explanationIsVisibleForTextInput already has a C# override"));
    }

    [Fact]
    public void ExplanationVisibility_MigratesSharedConditionsAndPreservesResidual()
    {
        const string input = """
            world game
            explanation sampleReason:
                serId = "reason-id"
                text = "Reason"
            end
            explanation secondReason:
                serId = "second-id"
                text = "Second"
            end
            explanation untouchedReason:
                serId = "untouched-id"
                text = "Untouched"
            end
            text-input sampleQuestion:
                serId = "question-id"
                shortTitle = "Question"
                longIntro = "Prompt"
            end
            """;
        const string cs = """
            partial class World
            {
                public override bool explanationIsVisible(Explanation ex)
                {
                    var sh = new SwitchHelper();
                    if (sh.equals(ex, sampleReason) || sh.equals(ex, secondReason))
                    {
                        // shared gate
                        return ready && !blocked;
                    }
                    else { return true; }
                }

                public override bool explanationIsVisibleForTextInput(TextInput ti, Explanation e)
                {
                    //if (ti == obsoleteQuestion) { return false; }
                    if (ti == sampleQuestion)
                    {
                        // exclusions
                        return e != sampleReason && e != secondReason;
                    }
                    { return true; }
                }

                // unrelated code
                public override bool templateIsVisible(Template te) => false;
                public override bool fillerIsVisible(Filler fi) => true;
            }
            """;
        var sources = new[] { new DslSource("Entities.seg", input) };
        var migrated = CSharpToSegTranspiler.MigrateExplanationVisibility(new DslSource("Visibility.cs", cs), sources);
        Assert.True(migrated.Succeeded, string.Join("; ", migrated.Diagnostics.Select(d => d.Reason)));
        Assert.Equal(2, migrated.VisibleCount);
        Assert.Equal(1, migrated.FilterCount);
        Assert.Equal(2, migrated.ExclusionCount);
        var seg = migrated.SegFiles["Entities.seg"];
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(seg, "shared gate").Cast<System.Text.RegularExpressions.Match>());
        Assert.Contains("// exclusions", seg);
        Assert.Contains("//if (ti == obsoleteQuestion)", migrated.RemainingCSharp);
        Assert.Contains("public override bool templateIsVisible(Template te) => false;", migrated.RemainingCSharp);
        Assert.Contains("public override bool fillerIsVisible(Filler fi) => true;", migrated.RemainingCSharp);
        Assert.DoesNotContain("public override bool explanationIsVisible", migrated.RemainingCSharp);
        var parsed = DslParser.Parse(new DslSource("Entities.seg", seg));
        Assert.Empty(parsed.Diagnostics);
        var entities = parsed.Document.Declarations.OfType<TextEntityDeclaration>().ToArray();
        Assert.Equal(4, entities.Length);
        Assert.NotNull(entities[0].VisibleWhen);
        Assert.NotNull(entities[1].VisibleWhen);
        Assert.Null(entities[2].VisibleWhen);
        Assert.Equal(new[] { "sampleReason", "secondReason" }, entities[3].ExcludedExplanations.Select(x => x.Name));
        AssertGeneratedCompilationSucceeds(Run(seg, "private bool ready; private bool blocked;"));
        var again = CSharpToSegTranspiler.MigrateExplanationVisibility(new DslSource("Visibility.cs", cs), sources);
        Assert.Equal(seg, again.SegFiles["Entities.seg"]);
        Assert.Equal(migrated.RemainingCSharp, again.RemainingCSharp);
        Assert.False(CSharpToSegTranspiler.MigrateExplanationVisibility(new DslSource("Visibility.cs",
            cs.Replace("e != secondReason", "e == secondReason")), sources).Succeeded);
        Assert.False(CSharpToSegTranspiler.MigrateExplanationVisibility(new DslSource("Visibility.cs",
            cs.Replace("sh.equals(ex, secondReason)", "sh.equals(ex, sampleReason)")), sources).Succeeded);
    }

    [Fact]
    public void ExplanationVisibility_ExcludeExpParticipatesInSemanticRename()
    {
        var result = Run(ExplanationVisibilityFixture, "private bool ready; private bool blocked;");
        Assert.Empty(result.Diagnostics);
        var workspace = new DslSemanticWorkspace(result.Compilation, result.Compilation.GetTypeByMetadataName("Demo.World")!,
            new[] { new DslSource("test.seg", ExplanationVisibilityFixture) });
        var lines = ExplanationVisibilityFixture.Split('\n');
        var line = Array.FindIndex(lines, x => x.Contains("exclude-exp sampleReason", StringComparison.Ordinal)) + 1;
        var col = lines[line - 1].IndexOf("sampleReason", StringComparison.Ordinal) + 1;
        var definition = workspace.GetDefinition("test.seg", line, col);
        Assert.NotNull(definition);
        Assert.Equal("explanation", definition!.DslSymbol!.Kind);
        var rename = workspace.RenameSymbol("test.seg", line, col, "renamedReason");
        Assert.True(rename.Succeeded, string.Join("; ", rename.Diagnostics.Select(d => d.Message)));
        Assert.Contains(rename.Edits, e => e.Path == "test.seg" && e.Span.Line == line);
    }

    private const string ObjectNameFixture = """
        world game
        object sampleItem:
            loId = "item-id"
            name = "Item"
            dynamic-name:
                if withArticle:
                    ret "the item"
                elif (IsTextMode and (not isForDialog)):
                    ret "item on the shelf"
                else:
                    ret null
                end
            end
        end
        character sampleActor:
            loId = "actor-id"
            name = "Actor"
            dynamic-name:
                if isForDialog:
                    ret "Speaker"
                end
                ret "Actor"
            end
        end
        object untouched:
            loId = "untouched-id"
            name = "Untouched"
        end
        """;

    [Fact]
    public void ObjectNames_GenerateExistingOverrideAndTypedContext()
    {
        var result = Run(ObjectNameFixture);
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var code = Generated(result);
        Assert.Contains("dynamicObjectName(LogicObj lo, bool withArticle, bool isForDialog)", code);
        Assert.Contains("object.ReferenceEquals(lo, this.sampleItem)", code);
        Assert.Contains("object.ReferenceEquals(lo, this.sampleActor)", code);
        Assert.DoesNotContain("object.ReferenceEquals(lo, this.untouched)", code);
        Assert.Contains("return \"the item\".translatable();", code);
        Assert.Contains("return null;", code);
        var root = CSharpSyntaxTree.ParseText(code).GetRoot();
        var method = Assert.Single(root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>(),
            m => m.Identifier.ValueText == "dynamicObjectName");
        Assert.True(SyntaxFactory.AreEquivalent(SyntaxFactory.ParseStatement("return null;"), method.Body!.Statements.Last()));
        AssertGeneratedCompilationSucceeds(Run("object x:\n    name = \"X\"\n    loId = \"x\"\nend",
            "public override string dynamicObjectName(LogicObj lo, bool withArticle, bool isForDialog) => null!;"));
    }

    [Fact]
    public void ObjectNames_RejectInvalidBlocksAndCSharpOverride()
    {
        string Object(string body) => "world game\nobject sampleItem:\n    loId = \"item-id\"\n    name = \"Item\"\n" + body + "\nend\n";
        foreach (var (body, expected) in new[]
        {
            ("    dynamic-name:\n        ret 1\n    end", "return type mismatch"),
            ("    dynamic-name:\n        if withArticle:\n            ret \"Item\"\n        end\n    end", "Every path"),
            ("    dynamic-name:\n        ret \"Item\"\n    end\n    dynamic-name:\n        ret \"Other\"\n    end", "Duplicate dynamic-name")
        })
        {
            var diagnostics = Run(Object(body)).Diagnostics;
            Assert.True(diagnostics.Any(d => d.GetMessage().Contains(expected, StringComparison.Ordinal)),
                $"Expected {expected}; actual: {string.Join(" | ", diagnostics.Select(d => d.GetMessage()))}");
        }
        Assert.Contains(Run(ObjectNameFixture, "public override string dynamicObjectName(LogicObj lo, bool withArticle, bool isForDialog) => null!;").Diagnostics,
            d => d.GetMessage().Contains("dynamicObjectName already has a C# override"));
        Assert.Contains(Run("def notInName ret bool:\n    ret withArticle\nend").Diagnostics,
            d => d.GetMessage().Contains("Unknown identifier"));
    }

    [Fact]
    public void ObjectNames_MigrateSharedDispatchWithoutDuplicatingComments()
    {
        const string objects = """
            world game
            object sampleItem:
                loId = "item-id"
                name = "Item"
            end
            object secondItem:
                loId = "second-id"
                name = "Second"
            end
            character sampleActor:
                loId = "actor-id"
                name = "Actor"
            end
            object untouched:
                loId = "untouched-id"
                name = "Untouched"
            end
            """;
        const string cs = """
            partial class World
            {
                public override string dynamicObjectName(LogicObj lo, bool withArticle, bool isForDialog)
                {
                    var sh = new SwitchHelper();
                    if (sh.equals(lo, sampleItem) || sh.equals(lo, secondItem))
                    {
                        // belongs to the shared branch
                        if (withArticle)
                        {
                            return "the item".translatable();
                        }
                        else if (IsTextMode && !isForDialog)
                        {
                            return "item on the shelf".translatable();
                        }
                        else
                        {
                            return null;
                        }
                    }
                    //else if (sh.equals(lo, obsoleteItem)) { return "Old".translatable(); }
                    else if (sh.equals(lo, sampleActor))
                    {
                        if (isForDialog)
                            return "Speaker".translatable();
                        else
                            return "Actor".translatable();
                    }
                    else { return null; }
                }
                // unrelated member
                int preserved = 1;
            }
            """;
        var sources = new[] { new DslSource("Objects.seg", objects) };
        var migrated = CSharpToSegTranspiler.MigrateObjectNames(new DslSource("Names.cs", cs), sources);
        Assert.True(migrated.Succeeded, string.Join("; ", migrated.Diagnostics.Select(d => d.Reason)));
        Assert.Equal(2, migrated.Branches);
        Assert.Equal(3, migrated.Names);
        var seg = migrated.SegFiles["Objects.seg"];
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(seg, "belongs to the shared branch").Cast<System.Text.RegularExpressions.Match>());
        Assert.Contains("//else if (sh.equals(lo, obsoleteItem))", migrated.RemainingCSharp);
        Assert.Contains("// unrelated member", migrated.RemainingCSharp);
        Assert.DoesNotContain("obsoleteItem", seg);
        Assert.DoesNotContain("public override string dynamicObjectName", migrated.RemainingCSharp);
        var parsed = DslParser.Parse(new DslSource("Objects.seg", seg));
        Assert.Empty(parsed.Diagnostics);
        var entities = parsed.Document.Declarations.OfType<ObjectDeclaration>().ToArray();
        Assert.Equal(4, entities.Length);
        Assert.NotNull(entities[0].DynamicName);
        Assert.NotNull(entities[1].DynamicName);
        Assert.NotNull(entities[2].DynamicName);
        Assert.Null(entities[3].DynamicName);
        AssertGeneratedCompilationSucceeds(Run(seg));
        var again = CSharpToSegTranspiler.MigrateObjectNames(new DslSource("Names.cs", cs), sources);
        Assert.Equal(seg, again.SegFiles["Objects.seg"]);
        Assert.Equal(migrated.RemainingCSharp, again.RemainingCSharp);
        Assert.False(CSharpToSegTranspiler.MigrateObjectNames(new DslSource("Names.cs",
            cs.Replace("sh.equals(lo, secondItem)", "sh.equals(lo, missingItem)")), sources).Succeeded);
        Assert.False(CSharpToSegTranspiler.MigrateObjectNames(new DslSource("Names.cs",
            cs.Replace("sh.equals(lo, secondItem)", "sh.equals(lo, sampleItem)")), sources).Succeeded);
        Assert.False(CSharpToSegTranspiler.MigrateObjectNames(new DslSource("Names.cs",
            cs.Replace("\"the item\".translatable()", "\"untranslated\"")), sources).Succeeded);
        var directory = Path.Combine(Path.GetTempPath(), "seg-object-names-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "Objects.seg"), seg);
            var strings = new Segusum.Translator.Core.DslSourceStringExtractor().Extract(directory).Select(x => x.Value).ToArray();
            Assert.Contains("the item", strings);
            Assert.Contains("item on the shelf", strings);
            Assert.Contains("Speaker", strings);
            Assert.DoesNotContain("item-id", strings);
            Assert.DoesNotContain("Old", strings);
        }
        finally { Directory.Delete(directory, true); }
    }

    private const string ExampleRoom = "room sampleRoom:\n    roomId = \"sample-id\"\n    nameForMap = \"Sample name\"\n    whatToSayWhenEnteringRoom = \"Sample arrival\"\n    toTheRoom = \"Sample direction\"\nend\n";

    [Fact]
    public void RoomsGeneratePrivateFieldsAndImplicitTranslation()
    {
        var result = Run(ExampleRoom + "def sample ret Room:\n    ret sampleRoom\nend", "public Room FromCSharp() => sampleRoom;");
        Assert.Empty(result.Diagnostics);
        AssertGeneratedCompilationSucceeds(result);
        var field = Assert.IsAssignableFrom<IFieldSymbol>(Assert.Single(result.Compilation.GetTypeByMetadataName("Demo.World")!.GetMembers("sampleRoom")));
        Assert.Equal(Accessibility.Private, field.DeclaredAccessibility);
        Assert.Equal("Seg.Room", field.Type.ToDisplayString());
        Assert.False(field.IsStatic);
        Assert.Contains("nameForMap = \"Sample name\".translatable()", Generated(result));
        Assert.Contains("whatToSayWhenEnteringRoom = \"Sample arrival\".translatable(),", Generated(result));
        Assert.Contains("toTheRoom = \"Sample direction\".translatable()", Generated(result));
        Assert.DoesNotContain("\"sample-id\".translatable()", Generated(result));
    }

    [Fact]
    public void RoomBinderRejectsMissingDuplicateUnknownAndNonConstantProperties()
    {
        foreach (var (source, message) in new[]
        {
            (ExampleRoom.Replace("    roomId = \"sample-id\"\n", ""), "Missing required room property 'roomId'"),
            (ExampleRoom.Replace("    nameForMap = \"Sample name\"\n", ""), "Missing required room property 'nameForMap'"),
            (ExampleRoom.Replace("    whatToSayWhenEnteringRoom = \"Sample arrival\"\n", ""), "Missing required room property 'whatToSayWhenEnteringRoom'"),
            (ExampleRoom.Replace("    roomId =", "    nameForMap = \"duplicate\"\n    roomId ="), "Duplicate room property"),
            (ExampleRoom.Replace("toTheRoom =", "unknownProperty ="), "Unknown or unsupported room property"),
            (ExampleRoom.Replace("\"Sample arrival\"", "42"), "requires a constant string"),
            (ExampleRoom + ExampleRoom, "Duplicate or normalized-colliding room declaration"),
            (ExampleRoom + ExampleRoom.Replace("sampleRoom", "otherRoom"), "Duplicate roomId")
        })
            Assert.Contains(Run(source).Diagnostics, d => d.GetMessage().Contains(message, StringComparison.Ordinal));
        Assert.Contains(Run(ExampleRoom, "private Room sampleRoom = new Room();").Diagnostics,
            d => d.GetMessage().Contains("already has a C# declaration", StringComparison.Ordinal));
        Assert.Contains(Run(ExampleRoom, "private Room anotherRoom = new Room { roomId = \"sample-id\" };").Diagnostics,
            d => d.GetMessage().Contains("Duplicate roomId", StringComparison.Ordinal));
    }

    [Fact]
    public void RoomMigrationExtractsAllTextAndPreservesHistoricalComments()
    {
        const string input = """
            partial class World
            {
                // A historical note.
                Room sampleRoom = new Room
                {
                    roomId = "sample-id",
                    nameForMap = "Sample name".translatable(), // a property comment
                    whatToSayWhenEnteringRoom = "Sample arrival",
                    toTheRoom = "Sample direction".translatable(),
                };
                // A disabled room declaration.
            }
            """;
        var migration = RoomDeclarationMigration.Migrate("sample.cs", input, "game");
        Assert.True(migration.Succeeded, string.Join("; ", migration.Diagnostics.Select(x => x.Reason)));
        Assert.Single(migration.Rooms);
        Assert.Contains("// A historical note.", migration.SegText);
        Assert.Contains("// a property comment", migration.SegText);
        Assert.Contains("// A disabled room declaration.", migration.SegText);
        Assert.Equal(migration.SegText, RoomDeclarationMigration.Migrate("sample.cs", input, "game").SegText);
        var generated = Run(migration.SegText);
        Assert.Empty(generated.Diagnostics);
        AssertGeneratedCompilationSucceeds(generated);
        var directory = Path.Combine(Path.GetTempPath(), "seg-room-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "sample.cs"), input);
            File.WriteAllText(Path.Combine(directory, "sample.seg"), migration.SegText);
            var extractor = new Segusum.Translator.Core.SourceStringExtractor();
            var before = extractor.Extract(directory, new[] { "sample.cs" }).Select(x => x.Value).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var after = extractor.Extract(directory, new[] { "sample.seg" }).Select(x => x.Value).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "Sample direction", "Sample name" }, before);
            Assert.Equal(new[] { "Sample arrival", "Sample direction", "Sample name" }, after);
            Assert.All(before, value => Assert.Contains(value, after));
            Assert.DoesNotContain(".translatable", migration.SegText, StringComparison.Ordinal);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void RoomDeclarationsRejectExplicitTranslationMarker()
    {
        var parsed = DslParser.Parse(new DslSource("room.seg", "world game\n" +
            ExampleRoom.Replace("\"Sample name\"", "\"Sample name\".translatable ()")));
        Assert.NotEmpty(parsed.Diagnostics);
    }

    [Fact]
    public void RoomReferencesAndRenameBridgeCSharpAndSegWithoutChangingId()
    {
        var text = "world game\n" + ExampleRoom + "def sample ret Room:\n    ret sampleRoom\nend\n";
        var result = Run(text, "public Room FromCSharp() => sampleRoom;");
        AssertGeneratedCompilationSucceeds(result);
        var authorTree = result.Compilation.SyntaxTrees.First(t => !SegusumGeneratedSource.IsGenerated(t));
        var compilation = result.Compilation.ReplaceSyntaxTree(authorTree, authorTree.WithFilePath("World.cs"));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.World")!,
            new[] { new DslSource("test.seg", text) });
        var definition = workspace.GetDefinition("test.seg", 2, 8);
        Assert.NotNull(definition);
        Assert.Equal("room", definition!.DslSymbol!.Kind);
        var references = workspace.FindReferences("test.seg", 2, 8);
        Assert.Contains(references, r => r.Location.Language == "CSharp");
        Assert.Contains(references, r => r.Location.Language == "Segusum");
        var rename = workspace.RenameSymbol("test.seg", 2, 8, "renamedRoom");
        Assert.True(rename.Succeeded, string.Join("; ", rename.Diagnostics.Select(d => d.Message)));
        Assert.Contains(rename.Edits, e => e.Path == "test.seg");
        Assert.Contains(rename.Edits, e => e.Path != "test.seg");
        Assert.DoesNotContain(rename.Edits, e => e.Path == "test.seg" && e.Span.Line == 3);
    }

    [Fact]
    public void DefaultStatesAndStartStateGeneratePrivateFieldsAndEngineOverride()
    {
        var result = Run("state flag: bool\nstate timestamp: DateTime\nstate count: int = 3\nstart-state:\n    flag = true\n    count++\n    if (count > 0):\n        timestamp = DateTime.Now\n    end\nend");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        AssertGeneratedCompilationSucceeds(result);
        var world = result.Compilation.GetTypeByMetadataName("Demo.World")!;
        foreach (var name in new[] { "flag", "timestamp", "count" })
        {
            var field = Assert.IsAssignableFrom<IFieldSymbol>(Assert.Single(world.GetMembers(name)));
            Assert.Equal(Accessibility.Private, field.DeclaredAccessibility);
            Assert.False(field.IsStatic);
        }
        Assert.Equal(SpecialType.System_Boolean, ((IFieldSymbol)world.GetMembers("flag").Single()).Type.SpecialType);
        Assert.Equal(SpecialType.System_DateTime, ((IFieldSymbol)world.GetMembers("timestamp").Single()).Type.SpecialType);
        Assert.Equal(SpecialType.System_Int32, ((IFieldSymbol)world.GetMembers("count").Single()).Type.SpecialType);
        var start = Assert.IsAssignableFrom<IMethodSymbol>(Assert.Single(world.GetMembers("setStartState")));
        Assert.True(start.IsOverride);
        Assert.Contains("count = 3;", Generated(result));
        Assert.Contains("flag=true;", Generated(result));
    }

    [Fact]
    public void StartStateAndStateCollisionsAreDiagnosed()
    {
        Assert.Contains(Run("state flag: bool\nstate flag: bool").Diagnostics,
            d => d.GetMessage().Contains("Duplicate state declaration"));
        Assert.Contains(Run("state flag: bool", "private bool flag;").Diagnostics,
            d => d.GetMessage().Contains("already has a C# declaration"));
        Assert.Contains(Run("start-state:\nend\nstart-state:\nend").Diagnostics,
            d => d.GetMessage().Contains("Duplicate start-state"));
        Assert.Contains(Run("start-state:\nend", "public override void setStartState() { }").Diagnostics,
            d => d.GetMessage().Contains("collides with an existing C# setStartState"));
    }

    [Fact]
    public void ExplicitSyntaxCompilesRootNestedNamedAndZeroArgumentCalls()
    {
        var result = Run("def main ret int:\n    var a = number ()\n    var b = choose x=(number)\n    if ((positive a) and not (positive b)):\n        ret (choose a)\n    end\n    ret (a + b)\nend",
            "public int number() => 1; public int choose(int x) => x; public bool positive(int x) => x > 0;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Theory]
    [InlineData("ret getRoom x")]
    [InlineData("ret a + b")]
    [InlineData("if not (f x):\n        ret\n    end")]
    [InlineData("when f x")]
    [InlineData("refresh")]
    [InlineData("var a = f x + 1")]
    [InlineData("f x flag: true")]
    public void ManualParserRejectsOldCompoundSyntax(string statement)
    {
        var parsed = DslParser.Parse(new DslSource("test.seg", "world game\ndef test:\n    " + statement + "\nend"));
        Assert.NotEmpty(parsed.Diagnostics);
    }

    [Fact]
    public void ManualParserPreservesExplicitAssignmentReceiver()
    {
        var parsed = DslParser.Parse(new DslSource("test.seg", "world game\ndef test:\n    (curCutScene).canBeSkipped = true\nend"));
        Assert.Empty(parsed.Diagnostics);
        var function = Assert.IsType<FunctionDeclaration>(Assert.Single(parsed.Document.Declarations));
        var assignment = Assert.IsType<AssignmentStatement>(Assert.Single(function.Body));
        Assert.Equal("canBeSkipped", assignment.MemberName);
        var call = Assert.IsType<CallExpression>(assignment.Receiver);
        Assert.Equal("curCutScene", call.Name);
        Assert.Empty(call.Arguments);
    }

    [Fact]
    public void NormalOverloadWinsTieWithExpandedParamsOverload()
    {
        var result = Run("def main ret int:\n    ret (choose 1)\nend",
            "public int choose(int x) => x; public int choose(int x, params int[] rest) => x;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void CyclePredicateCanReferenceLaterSiblingId()
    {
        var result = Run("var cyc = new-cycle\nadd cyc first when (noneOfThemWasSeenRecently 5 first second)\nend\nadd cyc second\nend", "public CycleElemId first = new(); public CycleElemId second = new(); public bool noneOfThemWasSeenRecently(double n, params object[] x) => true;");
        Assert.DoesNotContain(result.Diagnostics, x => x.Id == "SEGDSL313" && x.GetMessage().Contains("logical operand", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Diagnostics, x => x.GetMessage().Contains("incompatible", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateCycleElementIdInTwoAddsIsRejected()
    {
        var result = Run("def main:\n    var first = new-cycle\n    add first cidShared\n    end\n    var second = new-cycle\n    add second cidShared\n    end\nend");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Duplicate CycleElementId declaration 'cidShared'", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateCycleElementIdInDifferentHandlersIsRejected()
    {
        var result = Run("room-changed roomA:\n    var cycA = new-cycle\n    add cycA cidShared\n    end\nend\nroom-changed roomB:\n    var cycB = new-cycle\n    add cycB cidShared\n    end\nend", "public Room roomA = null!; public Room roomB = null!;");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Duplicate CycleElementId declaration 'cidShared'", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateCycleElementIdAcrossSegFilesIsRejected()
    {
        var result = RunWithWorldFiles("[SegusumWorld(\"game\")] public abstract partial class Pinco : WorldBase { protected Pinco() : base(\"en\") { } public Room roomA = null!; public Room roomB = null!; }", ("a.seg", "world game\nroom-changed roomA:\n    var cycA = new-cycle\n    add cycA cidShared\n    end\nend\n"), ("b.seg", "world game\nroom-changed roomB:\n    var cycB = new-cycle\n    add cycB cidShared\n    end\nend\n"));
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Duplicate CycleElementId declaration 'cidShared'", StringComparison.Ordinal));
    }

    [Fact]
    public void CycleElementReferencesDoNotDeclareDuplicates()
    {
        var result = Run("def main ret bool:\n    var cyc = new-cycle\n    add cyc cidShared\n        when (wasSeenAtLeastOnce cidShared)\n    end\n    ret (wasSeenAtLeastOnce cidShared)\nend");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
    }

    [Fact]
    public void CycleBlockMissingEndAtEofIsRejected()
    {
        var parsed = DslParser.Parse(new DslSource("missing-end.seg", "world game\ndef main:\n    var cyc = new-cycle\n"));
        Assert.Contains(parsed.Diagnostics, d => d.Id == "SEGDSL101" && d.Message.Contains("end", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AddMissingEndAtEofIsRejectedWhenNotFollowedByAnotherAdd()
    {
        var parsed = DslParser.Parse(new DslSource("missing-add-end.seg", "world game\nvar cyc = new-cycle\nadd cyc first\nfoo\n"));
        Assert.Contains(parsed.Diagnostics, d => d.Id == "SEGDSL101" && d.Message.Contains("end", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MalformedNamedCutsceneArgumentAlwaysMakesParserProgress()
    {
        var parsed = DslParser.Parse(new DslSource("malformed-named-cutscene.seg", "world game\ndef main:\n    named-cutscene ncs \"title\" ( :\n    end\nend\n"));
        Assert.NotEmpty(parsed.Diagnostics);
    }

    [Fact]
    public void ParserHonorsCancellationDuringLargeInput()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var text = "world game\n" + string.Concat(Enumerable.Repeat("def helper:\n    foo\nend\n", 10_000));
        Assert.Throws<OperationCanceledException>(() => DslParser.Parse(new DslSource("cancelled.seg", text), cancellation.Token));
    }

    [Fact]
    public void RenameValidationHonorsCancellationForLargeDslSnapshot()
    {
        var body = string.Concat(Enumerable.Repeat("    nar: filler\n", 20_000));
        var text = $"world game\ndef helper ret bool:\n{body}    ret true\nend\n";
        var workspace = CreateSemanticWorkspace(text, "");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => workspace.RenameSymbol("Gameplay/Dirty.seg", 2, 5, "helperRenamed", cancellation.Token));
    }

    [Fact]
    public void ConsecutiveAddsMayOmitOnlyTheIntermediateEnd()
    {
        var parsed = DslParser.Parse(new DslSource("consecutive-adds.seg", "world game\ndef main:\n    var cyc = new-cycle\n    add cyc first\n    foo ()\n    add cyc second\n    bar ()\n    end\nend\n"));
        Assert.DoesNotContain(parsed.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
    }

    [Fact]
    public void LastAddStillRequiresEndAfterAConsecutiveAddChain()
    {
        var parsed = DslParser.Parse(new DslSource("last-add-missing-end.seg", "world game\nvar cyc = new-cycle\nadd cyc first\nadd cyc second\n"));
        Assert.Contains(parsed.Diagnostics, d => d.Id == "SEGDSL101" && d.Message.Contains("end", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ListComprehensionParsesWithFilterAndProjection()
    {
        var parsed = DslParser.Parse(new DslSource("list-comprehension.seg", "world game\ndef main:\n    var filtered = [from items q where (q.ready) select q.target]\nend\n"));
        Assert.DoesNotContain(parsed.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        Assert.Contains(parsed.Document.Declarations.OfType<FunctionDeclaration>().Single().Body, x => x is VariableDeclaration);
    }

    [Fact]
    public void ListComprehensionBindsAndGeneratesWhereSelectArray()
    {
        var result = Run("def main:\n    var filtered = [from items q where (q.ready) select q.target]\nend", "public Item[] items = null!; public sealed class Item { public bool ready => true; public LogicObj target = null!; }");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        Assert.Contains("System.Linq.Enumerable.Select(System.Linq.Enumerable.Where(items", Generated(result), StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyCollectionWithoutContextIsDiagnosedInsteadOfBecomingObjectCollection()
    {
        var result = Run("def main:\n    var result = []\nend");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Empty collection literal requires a contextual element type", StringComparison.Ordinal));
        Assert.DoesNotContain("List<object>", Generated(result), StringComparison.Ordinal);
    }

    [Fact]
    public void RoomChangedContextResolvesThreeLevelMemberChains()
    {
        var result = Run("room-changed roomA:\n    if (isEvenRandomInput i.randomInputs.rnd2):\n        ret\n    end\nend", "public Room roomA = null!; public bool isEvenRandomInput(int value) => true;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        Assert.Contains("isEvenRandomInput(i.randomInputs.rnd2)", Generated(result), StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void ArrayAndStringLengthBindAsInt()
    {
        var result = Run("def arrayLength xs: LogicObj[] ret int:\n    ret xs.Length\nend\ndef stringLength value: string ret int:\n    ret value.Length\nend");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        Assert.Contains("return xs.Length", Generated(result), StringComparison.Ordinal);
        Assert.Contains("return value.Length", Generated(result), StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void NamedCutsceneInheritsEnclosingFunctionReturnType()
    {
        var result = Run("def foo ret bool:\n    named-cutscene ncsFoo \"Titolo\":\n        ret false\n    end\nend", "public NamedCutSceneId ncsFoo = new();");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        Assert.Contains("return false", Generated(result), StringComparison.Ordinal);
    }

    [Fact]
    public void NestedNamedCutsceneStillRejectsReturnTypeMismatch()
    {
        var result = Run("def foo ret int:\n    named-cutscene ncsFoo \"Titolo\":\n        ret false\n    end\nend", "public NamedCutSceneId ncsFoo = new();");

        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("return type mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void StaticCallReceiversArePreservedInGeneratedCSharp()
    {
        var result = Run("def main:\n    Debug.Assert ready\n    CycleMemory.wouldSaySomethingNewAndImportant cyc this cid\nend", "public bool ready; public Cycle cyc = null!; public CycleElemId cid = null!;");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var generated = Generated(result);
        Assert.Contains("global::System.Diagnostics.Debug.Assert(ready)", generated, StringComparison.Ordinal);
        Assert.Contains("global::Seg.CycleMemory.wouldSaySomethingNewAndImportant(cyc, this, cid)", generated, StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void CyclePredicateAndBodyGenerateAsValidCSharp()
    {
        var result = Run("var cyc = new-cycle\nadd cyc first when (guard and other)\n    Debug.Assert ready\nend", "public CycleElemId first = null!; public bool guard; public bool other; public bool ready;");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void ListLiteralInfersTheMostSpecificCommonBaseType()
    {
        var result = Run("def main:\n    var items = [logic, objective]\nend", "public class ChildLogic : LogicObj { } public class ChildObjective : Objective { } public ChildLogic logic = null!; public ChildObjective objective = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        Assert.Contains("new Mentionable[] { logic, objective }", Generated(result), StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void TrulyIncompatibleListLiteralIsRejected()
    {
        var result = Run("def main:\n    var items = [logic, roomA]\nend", "public LogicObj logic = null!; public Room roomA = null!;");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("List elements must have a compatible type", StringComparison.Ordinal));
    }

    [Fact]
    public void PartialWorldMethodsFromAnotherSourceFileResolveAsOrdinaryDslCalls()
    {
        const string worldSource = """
            [SegusumWorld("game")] public abstract partial class Pinco : WorldBase
            {
                protected Pinco() : base("en") { }
            }
            public partial class Pinco
            {
                private Character characterHelper() => null!;
                private bool boolHelper(Character value) => true;
                private Cycle cycleHelper(int value) => new();
            }
            """;
        var result = RunWithWorldFiles(worldSource, ("partial.seg", """
            world game
            def test:
                var c = characterHelper
                var ok = boolHelper c
                var cyc = cycleHelper 3
            end
            """));
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        Assert.Contains("characterHelper()", Generated(result), StringComparison.Ordinal);
        Assert.Contains("boolHelper(c)", Generated(result), StringComparison.Ordinal);
        Assert.Contains("cycleHelper(3)", Generated(result), StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void ApplicationParsingIsLeftAssociativeAndParenthesizedCallsNest()
    {
        var result = Run("def direct ret bool:\n    ret (foo a b)\nend\ndef nested ret bool:\n    ret (foo (bar a) b)\nend\ndef deeplyNested ret bool:\n    ret (foo (bar (baz a)) b)\nend\ndef infix ret bool:\n    ret ((foo a b) and c)\nend\ndef groupedInfix ret bool:\n    ret (foo a (b and c))\nend", "public bool a; public bool b; public bool c; public bool foo(bool x, bool y) => x && y; public bool bar(bool x) => x; public bool baz(bool x) => x;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var generated = Generated(result);
        Assert.Contains("return foo(a, b);", generated, StringComparison.Ordinal);
        Assert.Contains("return foo(bar(a), b);", generated, StringComparison.Ordinal);
        Assert.Contains("return foo(bar(baz(a)), b);", generated, StringComparison.Ordinal);
        Assert.Contains("return (foo(a, b) && c);", generated, StringComparison.Ordinal);
        Assert.Contains("return foo(a, (b && c));", generated, StringComparison.Ordinal);
    }

    [Fact]
    public void BareRetParsesAndGeneratesVoidReturn()
    {
        var parsed = DslParser.Parse(new DslSource("bare-ret.seg", "world game\ndef helper:\n    ret\nend\n"));
        Assert.DoesNotContain(parsed.Diagnostics, x => x.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var result = Run("def helper:\n    ret\nend", "");
        Assert.Contains("return;", Generated(result), StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void SemanticWorkspaceRenamesCSharpSymbolAndBoundDslReferencesOnly()
    {
        const string worldText = "using Seg; namespace Demo { public partial class Pinco : WorldBase { public Pinco() : base(\"en\") { } public Character player = null!; public Character partner = null!; } }";
        const string dslText = "world game\nuse player here:\n\n    player: A raw string mentioning player must remain.\n\n    if player.isHere:\n        partner: Ti vedo.\n    end\nend\n";
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(Seg.WorldBase).Assembly.Location));
        var tree = CSharpSyntaxTree.ParseText(worldText, path: "World.cs");
        var compilation = CSharpCompilation.Create("ToolingTest", new[] { tree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var world = compilation.GetTypeByMetadataName("Demo.Pinco")!;
        var workspace = new DslSemanticWorkspace(compilation, world, new[] { new DslSource("Gameplay/Test.seg", dslText) });
        Assert.DoesNotContain(workspace.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));

        var csharpColumn = worldText.IndexOf("player", StringComparison.Ordinal) + 1;
        var dslDefinition = workspace.GetDefinition("World.cs", 1, csharpColumn);
        Assert.NotNull(dslDefinition);
        Assert.NotNull(dslDefinition!.CSharpSymbol);
        var referencesToField = workspace.FindReferences("World.cs", 1, csharpColumn);
        Assert.True(referencesToField.Count >= 2, string.Join("; ", referencesToField.Select(x => $"{x.Location.Span.Line}:{x.Location.Span.Column}:{x.DisplayName}:{x.CSharpSymbol?.Name}:{x.DslSymbol?.Name}")));
        Assert.Contains(referencesToField, x => x.Location.Span.Line == 4);
        Assert.Contains(referencesToField, x => x.Location.Span.Line == 6);
        Assert.Contains(referencesToField, x => x.Location.Kind == "csharp-definition");

        var result = workspace.RenameSymbol("World.cs", 1, csharpColumn, "playerNew");
        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Contains(result.Edits, x => x.Path == "World.cs");
        Assert.Contains(result.Edits, x => x.Path == "Gameplay/Test.seg" && x.Span.Line == 4);
        Assert.Contains(result.Edits, x => x.Path == "Gameplay/Test.seg" && x.Span.Line == 6);
        Assert.DoesNotContain(result.Edits, x => x.Path == "Gameplay/Test.seg" && x.Span.Line == 4 && x.NewText == "playerNew" && x.Span.Length > "player".Length);
        var finalWorld = ApplyEdits(worldText, result.Edits.Where(x => x.Path == "World.cs"));
        var finalDsl = ApplyEdits(dslText, result.Edits.Where(x => x.Path == "Gameplay/Test.seg"));
        Assert.Contains("Character playerNew", finalWorld, StringComparison.Ordinal);
        Assert.Contains("playerNew: A raw string mentioning player must remain.", finalDsl, StringComparison.Ordinal);
        Assert.Contains("if playerNew.isHere", finalDsl, StringComparison.Ordinal);
    }

    [Fact]
    public void SemanticWorkspaceRenamesDslFunctionBySemanticReferences()
    {
        const string dslText = "world game\ndef helper ret bool:\n    ret true\nend\ndef caller ret bool:\n    ret (helper)\nend\n";
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(Seg.WorldBase).Assembly.Location));
        var tree = CSharpSyntaxTree.ParseText("using Seg; namespace Demo { public partial class Pinco : WorldBase { public Pinco() : base(\"en\") { } } }", path: "World.cs");
        var compilation = CSharpCompilation.Create("ToolingDslTest", new[] { tree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.Pinco")!, new[] { new DslSource("Gameplay/Functions.seg", dslText) });
        Assert.DoesNotContain(workspace.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var result = workspace.RenameSymbol("Gameplay/Functions.seg", 6, 11, "helperNuovo");
        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Contains(result.Edits, x => x.Path == "Gameplay/Functions.seg" && x.NewText == "helperNuovo");
    }

    [Fact]
    public void SemanticWorkspaceUsesOneIdentityForFunctionDeclarationAndReference()
    {
        const string dslText = "world game\ndef helper ret bool:\n    ret true\nend\ndef caller ret bool:\n    ret (helper)\nend\n";
        var workspace = CreateSemanticWorkspace(dslText, "");
        var declarationOffset = dslText.IndexOf("helper", StringComparison.Ordinal);
        var referenceOffset = dslText.LastIndexOf("helper", StringComparison.Ordinal);
        var declarationSpan = SourceSpan.From("Gameplay/Dirty.seg", dslText, declarationOffset, "helper".Length);
        var referenceSpan = SourceSpan.From("Gameplay/Dirty.seg", dslText, referenceOffset, "helper".Length);

        var fromDeclaration = workspace.GetDefinition("Gameplay/Dirty.seg", declarationSpan.Line, declarationSpan.Column);
        var fromReference = workspace.GetDefinition("Gameplay/Dirty.seg", referenceSpan.Line, referenceSpan.Column);
        Assert.NotNull(fromDeclaration);
        Assert.NotNull(fromReference);
        Assert.Equal(fromDeclaration!.Location, fromReference!.Location);
        Assert.Equal(2, workspace.FindReferences("Gameplay/Dirty.seg", referenceSpan.Line, referenceSpan.Column).Count);

        var rename = workspace.RenameSymbol("Gameplay/Dirty.seg", referenceSpan.Line, referenceSpan.Column, "helperNuovo");
        Assert.True(rename.Succeeded, string.Join(Environment.NewLine, rename.Diagnostics));
        Assert.Equal(2, rename.Edits.Count);
    }

    [Fact]
    public void SemanticWorkspaceRejectsFunctionAndCycleElementCollisions()
    {
        const string dslText = "world game\ndef first ret bool:\n    ret true\nend\ndef second ret bool:\n    ret true\nend\nvar cyc = new-cycle\nadd cyc firstElement\nend\nadd cyc secondElement\nend\n";
        var workspace = CreateSemanticWorkspace(dslText, "");
        var firstOffset = dslText.IndexOf("first ret", StringComparison.Ordinal);
        var firstSpan = SourceSpan.From("Gameplay/Dirty.seg", dslText, firstOffset, "first".Length);
        var functionRename = workspace.RenameSymbol("Gameplay/Dirty.seg", firstSpan.Line, firstSpan.Column, "second");
        Assert.False(functionRename.Succeeded);
        Assert.Contains("Cannot rename 'first' to 'second'", functionRename.Diagnostics.Single().Message, StringComparison.Ordinal);

        var elementOffset = dslText.IndexOf("firstElement", StringComparison.Ordinal);
        var elementSpan = SourceSpan.From("Gameplay/Dirty.seg", dslText, elementOffset, "firstElement".Length);
        var elementRename = workspace.RenameSymbol("Gameplay/Dirty.seg", elementSpan.Line, elementSpan.Column, "secondElement");
        Assert.False(elementRename.Succeeded);
        Assert.Contains("Cannot rename 'firstElement' to 'secondElement'", elementRename.Diagnostics.Single().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SemanticWorkspaceAllowsSameTextInIndependentLocalScopes()
    {
        const string dslText = "world game\ndef first ret int:\n    var value = 1\n    ret value\nend\ndef second ret int:\n    var value2 = 2\n    ret value2\nend\n";
        var workspace = CreateSemanticWorkspace(dslText, "");
        var valueOffset = dslText.IndexOf("value =", StringComparison.Ordinal);
        var valueSpan = SourceSpan.From("Gameplay/Dirty.seg", dslText, valueOffset, "value".Length);
        var rename = workspace.RenameSymbol("Gameplay/Dirty.seg", valueSpan.Line, valueSpan.Column, "value2");
        Assert.True(rename.Succeeded, string.Join(Environment.NewLine, rename.Diagnostics));
        Assert.Equal(2, rename.Edits.Count);
        Assert.DoesNotContain(rename.Edits, x => x.Span.Start > dslText.IndexOf("def second", StringComparison.Ordinal));
    }

    [Fact]
    public void SemanticWorkspaceRejectsLocalAndParameterCollisionsInOneScope()
    {
        const string dslText = "world game\ndef locals first: int second: int ret int:\n    var localOne = 1\n    var localTwo = 2\n    ret localOne\nend\n";
        var workspace = CreateSemanticWorkspace(dslText, "");
        var localOffset = dslText.IndexOf("localOne =", StringComparison.Ordinal);
        var localSpan = SourceSpan.From("Gameplay/Dirty.seg", dslText, localOffset, "localOne".Length);
        var localRename = workspace.RenameSymbol("Gameplay/Dirty.seg", localSpan.Line, localSpan.Column, "localTwo");
        Assert.False(localRename.Succeeded);
        Assert.Contains("Cannot rename 'localOne' to 'localTwo'", localRename.Diagnostics.Single().Message, StringComparison.Ordinal);

        var parameterOffset = dslText.IndexOf("first: int", StringComparison.Ordinal);
        var parameterSpan = SourceSpan.From("Gameplay/Dirty.seg", dslText, parameterOffset, "first".Length);
        var parameterRename = workspace.RenameSymbol("Gameplay/Dirty.seg", parameterSpan.Line, parameterSpan.Column, "second");
        Assert.False(parameterRename.Succeeded);
        Assert.Contains("Cannot rename 'first' to 'second'", parameterRename.Diagnostics.Single().Message, StringComparison.Ordinal);
    }

    // Navigation recovers a unique declaration, without turning an invalid
    // invocation into a bound reference or a rename target.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefinitionWithMissingRequiredArgument(bool csharpTarget)
    {
        const string callerPath = "Gameplay/Caller.seg";
        const string callerText = "world game\ndef caller:\n    target 1\n    target ()\nend\n";
        var workspace = csharpTarget
            ? CreateSemanticWorkspace("public void target(int value) { }", (callerPath, callerText))
            : CreateSemanticWorkspace("", ("Gameplay/Definitions.seg", "world game\ndef target value: int:\nend\n"), (callerPath, callerText));
        var validSpan = SourceSpan.From(callerPath, callerText, callerText.IndexOf("target", StringComparison.Ordinal), 6);
        var invalidSpan = SourceSpan.From(callerPath, callerText, callerText.LastIndexOf("target", StringComparison.Ordinal), 6);
        var valid = workspace.GetDefinition(callerPath, validSpan.Line, validSpan.Column);
        Assert.NotNull(valid);
        Assert.Equal("target", valid!.DisplayName);
        Assert.Equal(csharpTarget ? "World.cs" : "Gameplay/Definitions.seg", valid.Location.Path);
        Assert.Contains(workspace.Diagnostics, d => d.Id == "SEGDSL306" && d.Message.Contains("Required argument"));
        Assert.Equal(valid.Location, workspace.GetDefinition(callerPath, invalidSpan.Line, invalidSpan.Column)?.Location);
        Assert.Empty(workspace.FindReferences(callerPath, invalidSpan.Line, invalidSpan.Column));
        Assert.False(workspace.RenameSymbol(callerPath, invalidSpan.Line, invalidSpan.Column, "newTarget").Succeeded);
        // Navigation recovery must not poison the subsequent valid lookup.
        Assert.Equal(valid.Location, workspace.GetDefinition(callerPath, validSpan.Line, validSpan.Column)?.Location);
    }

    [Fact]
    public void SemanticWorkspaceRenamesDslFunctionAcrossFiles()
    {
        var workspace = CreateSemanticWorkspace("", ("Gameplay/Definitions.seg", "world game\ndef helper ret bool:\n    ret true\nend\n"), ("Gameplay/Caller.seg", "world game\ndef caller ret bool:\n    ret (helper)\nend\n"));
        const string callerText = "world game\ndef caller ret bool:\n    ret (helper)\nend\n";
        var offset = callerText.IndexOf("helper", StringComparison.Ordinal);
        var span = SourceSpan.From("Gameplay/Caller.seg", callerText, offset, "helper".Length);
        var definition = workspace.GetDefinition("Gameplay/Caller.seg", span.Line, span.Column);
        Assert.Equal("Gameplay/Definitions.seg", definition?.Location.Path);
        var references = workspace.FindReferences("Gameplay/Caller.seg", span.Line, span.Column);
        Assert.Contains(references, x => x.Location.Path == "Gameplay/Definitions.seg");
        Assert.Contains(references, x => x.Location.Path == "Gameplay/Caller.seg");
        var rename = workspace.RenameSymbol("Gameplay/Caller.seg", span.Line, span.Column, "helperNuovo");
        Assert.True(rename.Succeeded, string.Join(Environment.NewLine, rename.Diagnostics));
        Assert.Equal(2, rename.Edits.Count);
    }

    [Fact]
    public void SemanticWorkspaceExposesStateAndCycleDeclarationSymbols()
    {
        const string dslText = "world game\nstate score: int = 0\nvar cyc = new-cycle\nadd cyc elemId\nend\ndef read ret int:\n    ret score\nend\n";
        var workspace = CreateSemanticWorkspace(dslText, "");
        var stateOffset = dslText.IndexOf("score:", StringComparison.Ordinal);
        var stateSpan = SourceSpan.From("Gameplay/Dirty.seg", dslText, stateOffset, "score".Length);
        var stateDefinition = workspace.GetDefinition("Gameplay/Dirty.seg", stateSpan.Line, stateSpan.Column);
        Assert.Equal("score", stateDefinition?.DisplayName);
        Assert.Equal(stateSpan.Start, stateDefinition?.Location.Span.Start);

        var cycleOffset = dslText.IndexOf("cyc =", StringComparison.Ordinal);
        var cycleSpan = SourceSpan.From("Gameplay/Dirty.seg", dslText, cycleOffset, "cyc".Length);
        var cycleDefinition = workspace.GetDefinition("Gameplay/Dirty.seg", cycleSpan.Line, cycleSpan.Column);
        Assert.Equal("cyc", cycleDefinition?.DisplayName);
        Assert.Equal(cycleSpan.Start, cycleDefinition?.Location.Span.Start);
    }

    [Fact]
    public void SemanticWorkspaceProvidesDefinitionReferencesAndCompletions()
    {
        const string worldText = "using Seg; namespace Demo { public partial class Pinco : WorldBase { public Pinco() : base(\"en\") { } public Character player = null!; public bool helper() => true; } }";
        const string dslText = "world game\ndef localHelper ret bool:\n    ret (helper)\nend\nuse player here:\n    if player.isHere:\n        player: Ciao\n    end\nend\n";
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(Seg.WorldBase).Assembly.Location));
        var tree = CSharpSyntaxTree.ParseText(worldText, path: "World.cs");
        var compilation = CSharpCompilation.Create("ToolingNavigationTest", new[] { tree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.Pinco")!, new[] { new DslSource("Gameplay/Nav.seg", dslText) });

        var definition = workspace.GetDefinition("Gameplay/Nav.seg", 6, 8);
        Assert.NotNull(definition);
        Assert.Equal("player", definition!.DisplayName);
        Assert.Equal("World.cs", definition.Location.Path);
        Assert.Contains(workspace.FindReferences("Gameplay/Nav.seg", 6, 8), x => x.Location.Path == "Gameplay/Nav.seg");
        Assert.Contains("player", workspace.GetCompletions("Gameplay/Nav.seg", 6, 14));

        var methodFromDsl = workspace.FindReferences("Gameplay/Nav.seg", 3, 10).Select(x => (x.Location.Path, x.Location.Span.Start, x.Location.Kind)).ToArray();
        var methodFromCSharp = workspace.FindReferences("World.cs", 1, worldText.IndexOf("helper", StringComparison.Ordinal) + 1).Select(x => (x.Location.Path, x.Location.Span.Start, x.Location.Kind)).ToArray();
        Assert.Equal(methodFromCSharp, methodFromDsl);

        var functionDefinition = workspace.GetDefinition("Gameplay/Nav.seg", 3, 10);
        Assert.NotNull(functionDefinition);
        Assert.Equal("helper", functionDefinition!.DisplayName);
        var memberDefinition = workspace.GetDefinition("Gameplay/Nav.seg", 6, 17);
        Assert.NotNull(memberDefinition);
        Assert.Equal("isHere", memberDefinition!.DisplayName);
        var memberCompletions = workspace.GetCompletions("Gameplay/Nav.seg", 6, 15);
        Assert.Contains("isHere", memberCompletions);
        Assert.DoesNotContain("explanation", memberCompletions, StringComparer.Ordinal);
        Assert.Contains("player", workspace.GetCompletions("Gameplay/Nav.seg", 6, 11));
    }

    [Fact]
    public void SemanticWorkspaceResolvesAssignmentIncrementAndMemberAssignmentTargets()
    {
        const string dslText = "world game\nbefore-room-change:\n    lastSampleTime = DateTime.Now\n    sampleVisitCount++\n    e.canChangeRoom = false\nend\n";
        var workspace = CreateSemanticWorkspace(dslText, "public DateTime lastSampleTime; public int sampleVisitCount; public Character player = null!;");

        var assignment = DefinitionAt(workspace, dslText, "lastSampleTime =");
        var increment = DefinitionAt(workspace, dslText, "sampleVisitCount++");
        var memberAssignment = DefinitionAt(workspace, dslText, "canChangeRoom =");

        Assert.Equal("lastSampleTime", assignment?.DisplayName);
        Assert.Equal("sampleVisitCount", increment?.DisplayName);
        Assert.Equal("canChangeRoom", memberAssignment?.DisplayName);
        Assert.Equal("World.cs", assignment?.Location.Path);
        Assert.Equal("World.cs", increment?.Location.Path);
        Assert.Equal("CSharp", memberAssignment?.Location.Language);
    }

    [Fact]
    public void SemanticWorkspaceUnresolvedDefinitionDoesNotAffectNextLookup()
    {
        const string dslText = "world game\nbefore-room-change:\n    missingField = DateTime.Now\n    if player.isHere:\n    end\nend\n";
        var workspace = CreateSemanticWorkspace(dslText, "public Character player = null!;");

        var missing = DefinitionAt(workspace, dslText, "missingField =");
        var resolved = DefinitionAt(workspace, dslText, "player.isHere");

        Assert.Null(missing);
        Assert.Equal("player", resolved?.DisplayName);
    }

    [Fact]
    public void SemanticWorkspaceRepeatedDefinitionsRemainStable()
    {
        const string dslText = "world game\ndef check ret bool:\n    ret player.isHere\nend\n";
        var workspace = CreateSemanticWorkspace(dslText, "public Character player = null!;");

        var first = workspace.GetDefinition("Gameplay/Dirty.seg", 3, 9);
        var second = workspace.GetDefinition("Gameplay/Dirty.seg", 3, 9);
        var third = workspace.GetDefinition("Gameplay/Dirty.seg", 3, 9);

        Assert.Equal("player", first?.DisplayName);
        Assert.Equal(first?.Location, second?.Location);
        Assert.Equal(first?.Location, third?.Location);
    }

    [Fact]
    public void SemanticWorkspaceResolvesDirtyDslDefinitionByCurrentTokenOffset()
    {
        const string diskText = "world game\ndef createSampleCycle ret bool:\n    ret true\nend\ndef caller ret bool:\n    ret (createSampleCycle)\nend\n";
        const string dirtyText = "world game\n\n\n\ndef createSampleCycle ret bool:\n    ret true\nend\ndef caller ret bool:\n    ret (createSampleCycle)\nend\n";
        var workspace = CreateSemanticWorkspace(dirtyText, "public Character player = null!;");
        var referenceOffset = dirtyText.LastIndexOf("createSampleCycle", StringComparison.Ordinal);
        var reference = SourceSpan.From("Gameplay/Dirty.seg", dirtyText, referenceOffset, "createSampleCycle".Length);
        var definition = workspace.GetDefinition("Gameplay/Dirty.seg", reference.Line, reference.Column);

        Assert.NotNull(definition);
        Assert.True(definition != null && definition.DisplayName == "createSampleCycle",
            $"actual={definition?.DisplayName}; " + string.Join("; ", workspace.FindReferences("Gameplay/Dirty.seg", reference.Line, reference.Column)
                .Select(x => $"{x.DisplayName}@{x.Location.Span.Start}:{x.Location.Span.Line}:{x.Location.Span.Column}:{x.Location.Span.Length}")));
        Assert.Equal("dsl-definition", definition!.Location.Kind);
        Assert.Equal(5, definition.Location.Span.Line);

        var removedLines = diskText;
        var removedWorkspace = CreateSemanticWorkspace(removedLines, "public Character player = null!;");
        var removedOffset = removedLines.LastIndexOf("createSampleCycle", StringComparison.Ordinal);
        var removedReference = SourceSpan.From("Gameplay/Dirty.seg", removedLines, removedOffset, "createSampleCycle".Length);
        var removedDefinition = removedWorkspace.GetDefinition("Gameplay/Dirty.seg", removedReference.Line, removedReference.Column);
        Assert.NotNull(removedDefinition);
        Assert.Equal("createSampleCycle", removedDefinition!.DisplayName);
        Assert.All(workspace.FindReferences("Gameplay/Dirty.seg", reference.Line, reference.Column), x => Assert.Equal("createSampleCycle", x.DisplayName));
    }

    [Fact]
    public void SemanticWorkspaceResolvesDirtyDslReferenceToCSharpMember()
    {
        const string dirtyText = "world game\n\n\nuse player here:\n    if (namedCutSceneIsSeen ncsClockInspection):\n    end\nend\n";
        var workspace = CreateSemanticWorkspace(dirtyText, "public Character player = null!; public NamedCutSceneId ncsClockInspection = new();");
        var offset = dirtyText.LastIndexOf("ncsClockInspection", StringComparison.Ordinal);
        var reference = SourceSpan.From("Gameplay/Dirty.seg", dirtyText, offset, "ncsClockInspection".Length);
        var definition = workspace.GetDefinition("Gameplay/Dirty.seg", reference.Line, reference.Column);

        Assert.NotNull(definition);
        Assert.Equal("ncsClockInspection", definition!.DisplayName);
        Assert.NotNull(definition.CSharpSymbol);
    }

    [Fact]
    public void SemanticWorkspaceTreatsNamedCutsceneIdAsAnImplicitDslIdentity()
    {
        const string dslText = "world game\nuse thing here:\n    named-cutscene ncsTest \"Titolo\" curRoom thing:\n        nar: Testo\n    end\nend\ndef seen ret bool:\n    ret (namedCutSceneIsSeen ncsTest)\nend\n";
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(Seg.WorldBase).Assembly.Location));
        var tree = CSharpSyntaxTree.ParseText("using Seg; namespace Demo { public partial class Pinco : WorldBase { public Pinco() : base(\"en\") { } public LogicObj thing = null!; } }", path: "World.cs");
        var compilation = CSharpCompilation.Create("ToolingNamedCutsceneTest", new[] { tree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.Pinco")!, new[] { new DslSource("Gameplay/Named.seg", dslText) });

        Assert.DoesNotContain(workspace.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var definition = workspace.GetDefinition("Gameplay/Named.seg", 3, 20);
        Assert.NotNull(definition);
        Assert.Equal("ncsTest", definition!.DisplayName);
        Assert.Equal("dsl-definition", definition.Location.Kind);
        var symbolReferences = workspace.FindReferences("Gameplay/Named.seg", 8, 30);
        Assert.Contains(symbolReferences, x => x.Location.Span.Line == 3 && x.Location.Span.Column == 20);
        Assert.Contains(symbolReferences, x => x.Location.Span.Line == 8);
        Assert.Contains("ncsTest", workspace.GetCompletions("Gameplay/Named.seg", 8, 30));

        var rename = workspace.RenameSymbol("Gameplay/Named.seg", 3, 20, "ncsNuova");
        Assert.True(rename.Succeeded, string.Join(Environment.NewLine, rename.Diagnostics));
        Assert.Equal(2, rename.Edits.Count(x => x.Path == "Gameplay/Named.seg" && x.NewText == "ncsNuova"));
    }

    [Fact]
    public void SemanticWorkspaceNavigatesAndRenamesCycleElementIdsWithoutTouchingText()
    {
        const string dslText = "world game\nafter-action-executed:\n    var cyc = new-cycle\n    add cyc oldId\n        nar: \"oldId\"\n    end\n    add cyc otherId\n    end\nend\ndef usesOldId ret bool:\n    ret (oldId was-seen-at-least-once)\nend\n// oldId must remain unchanged\n";
        var workspace = CreateSemanticWorkspace(dslText, "");
        var declarationOffset = dslText.IndexOf("oldId", StringComparison.Ordinal);
        var declarationSpan = SourceSpan.From("Gameplay/Dirty.seg", dslText, declarationOffset, "oldId".Length);

        var definition = workspace.GetDefinition("Gameplay/Dirty.seg", declarationSpan.Line, declarationSpan.Column);
        Assert.NotNull(definition);
        Assert.Equal("oldId", definition!.DisplayName);
        Assert.Equal("dsl-definition", definition.Location.Kind);
        Assert.Equal(declarationSpan.Start, definition.Location.Span.Start);

        var references = workspace.FindReferences("Gameplay/Dirty.seg", declarationSpan.Line, declarationSpan.Column);
        Assert.Contains(references, x => x.Location.Span.Start == declarationSpan.Start);
        Assert.Contains(references, x => x.Location.Path == "Gameplay/Dirty.seg" && x.Location.Span.Start == dslText.IndexOf("oldId was-seen", StringComparison.Ordinal));

        var rename = workspace.RenameSymbol("Gameplay/Dirty.seg", declarationSpan.Line, declarationSpan.Column, "newId");
        Assert.True(rename.Succeeded, string.Join(Environment.NewLine, rename.Diagnostics));
        Assert.Equal(2, rename.Edits.Count(x => x.Path == "Gameplay/Dirty.seg" && x.NewText == "newId"));
        Assert.DoesNotContain(rename.Edits, x => x.Span.Start > dslText.IndexOf("nar:", StringComparison.Ordinal) && x.Span.Start < dslText.IndexOf("end\ndef usesOldId", StringComparison.Ordinal));
        Assert.DoesNotContain(rename.Edits, x => x.Span.Start > dslText.IndexOf("// oldId", StringComparison.Ordinal));

        var renamed = ApplyEdits(dslText, rename.Edits);
        Assert.Contains("add cyc newId", renamed, StringComparison.Ordinal);
        Assert.Contains("ret (newId was-seen-at-least-once)", renamed, StringComparison.Ordinal);
        Assert.Contains("nar: \"oldId\"", renamed, StringComparison.Ordinal);
        Assert.Contains("add cyc otherId", renamed, StringComparison.Ordinal);
        Assert.Contains("// oldId", renamed, StringComparison.Ordinal);
    }

    [Fact]
    public void SemanticWorkspaceKeepsDslLocalIdentityScopedToItsFunction()
    {
        const string dslText = "world game\ndef first ret int:\n    var value = 1\n    ret value\nend\ndef second ret int:\n    var value = 2\n    ret value\nend\n";
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(Seg.WorldBase).Assembly.Location));
        var tree = CSharpSyntaxTree.ParseText("using Seg; namespace Demo { public partial class Pinco : WorldBase { public Pinco() : base(\"en\") { } } }", path: "World.cs");
        var compilation = CSharpCompilation.Create("ToolingLocalTest", new[] { tree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.Pinco")!, new[] { new DslSource("Gameplay/Locals.seg", dslText) });
        var result = workspace.RenameSymbol("Gameplay/Locals.seg", 4, 9, "firstValue");
        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        Assert.Equal(2, result.Edits.Count(x => x.Path == "Gameplay/Locals.seg"));
        Assert.DoesNotContain(result.Edits, x => x.Span.Line == 7);
    }

    [Fact]
    public void SemanticWorkspaceRejectsCSharpAndDslRenameCollisionsAtomically()
    {
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(Seg.WorldBase).Assembly.Location));
        const string worldText = "using Seg; namespace Demo { public partial class Pinco : WorldBase { public Pinco() : base(\"en\") { } public Character player = null!; public Character partner = null!; } }";
        var tree = CSharpSyntaxTree.ParseText(worldText, path: "World.cs");
        var compilation = CSharpCompilation.Create("ToolingCollisionTest", new[] { tree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.Pinco")!, new[] { new DslSource("Gameplay/Collision.seg", "world game\nstate foo: int = 1\nstate bar: int = 2\n") });
        var csharp = workspace.RenameSymbol("World.cs", 1, worldText.IndexOf("player", StringComparison.Ordinal) + 1, "partner");
        Assert.False(csharp.Succeeded);
        Assert.Empty(csharp.Edits);
        var dsl = workspace.RenameSymbol("Gameplay/Collision.seg", 3, 7, "foo");
        Assert.False(dsl.Succeeded);
        Assert.Empty(dsl.Edits);
    }

    [Fact]
    public void SemanticWorkspaceAppliesManyCSharpEditsInOneDocument()
    {
        const string worldText = "using Seg;\nnamespace Demo;\npublic abstract partial class Pinco : WorldBase\n{\n    protected Pinco() : base(\"en\") { }\n    public Character player = null!;\n    public void Use(Character value) { }\n    public void Run()\n    {\n        Use(player);\n        Use(player);\n    }\n}\n";
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(Seg.WorldBase).Assembly.Location));
        var tree = CSharpSyntaxTree.ParseText(worldText, path: "World.cs");
        var compilation = CSharpCompilation.Create("ToolingManyReferences", new[] { tree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var workspace = new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.Pinco")!, new[] { new DslSource("Gameplay/Many.seg", "world game\nuse player here:\n    player: Ciao\nend\n") });
        var declarationColumn = worldText.Split('\n')[5].IndexOf("player", StringComparison.Ordinal) + 1;
        var result = workspace.RenameSymbol("World.cs", 6, declarationColumn, "playerNew");
        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Diagnostics));
        var finalWorld = ApplyEdits(worldText, result.Edits.Where(x => x.Path == "World.cs"));
        Assert.Equal(3, Count(finalWorld, "playerNew"));
        Assert.DoesNotContain("player)", finalWorld, StringComparison.Ordinal);
    }

    [Fact]
    public void SemanticWorkspaceIgnoresSegusumGeneratedCSharpForCollisionsAndReferences()
    {
        const string author = "using Seg; namespace Demo { public partial class Pinco : WorldBase { public Pinco() : base(\"en\") { } public Character player = null!; public Room roomA = null!; public void Use(Character value) { } } }";
        const string generated = "// <auto-generated by Segusum.Scripting.Generator />\nusing Seg; namespace Demo { public partial class Pinco { public CycleElemId cidA { get; set; } = new(); protected override void configureGeneratedActionHandlers() { addRoomChangedHandler(roomA, e => { }); } private void __generated() { Use(player); } } }";
        const string dsl = "world game\nroom-changed roomA:\n    var cyc = new-cycle\n\n    add cyc cidA\n    end\nend\nuse player here:\n    player: Ciao\nend\n";
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(Seg.WorldBase).Assembly.Location));
        var authorTree = CSharpSyntaxTree.ParseText(author, path: "World.cs");
        var generatedTree = CSharpSyntaxTree.ParseText(generated, path: "obj/Segusum.Generated.game.g.cs");
        var compilation = CSharpCompilation.Create("GeneratedFiltering", new[] { authorTree, generatedTree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var world = compilation.GetTypeByMetadataName("Demo.Pinco")!;
        var workspace = new DslSemanticWorkspace(compilation, world, new[] { new DslSource("Gameplay/Test.seg", dsl) });

        Assert.True(SegusumGeneratedSource.IsGenerated(generatedTree));
        Assert.DoesNotContain(workspace.Diagnostics, d => d.Id is "SEGDSL317" or "SEGDSL319");
        var referencesToPlayer = workspace.FindReferences("World.cs", 1, author.IndexOf("player", StringComparison.Ordinal) + 1);
        Assert.DoesNotContain(referencesToPlayer, x => x.Location.Path.Contains("Segusum.Generated", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(referencesToPlayer, x => x.Location.Path == "World.cs");
        Assert.Contains(referencesToPlayer, x => x.Location.Path == "Gameplay/Test.seg");
    }
    [Fact]
    public void ImplicitInvocationAndRoomChangedAreEmitted()
    {
        var result = Run("room-changed roomA:\n nar: Una stanza silenziosa.\nend\ndef check ret bool:\n ret (helper)\nend", "public Room roomA = null!; public bool helper() => true;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.Contains("addRoomChangedHandler(roomA", generated);
        Assert.Contains("narText(\"Una stanza silenziosa.\")", generated);
        Assert.Contains("return helper();", generated);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void MarkHappenedOnceEmitsRefCall()
    {
        var result = Run("use sampleItem here:\n mark-happened-once firstUsedSampleItem\nend", "public LogicObj sampleItem = null!; public DateTime firstUsedSampleItem; public void setIfNeverHappened(ref DateTime value) { }");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.Contains("setIfNeverHappened(ref firstUsedSampleItem);", generated);
        Assert.DoesNotContain("firstUsedSampleItem = setIfNeverHappened", generated, StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void MarkHappenedOnceRejectsNonDateTimeTarget()
    {
        var result = Run("use sampleItem here:\n mark-happened-once flag\nend", "public LogicObj sampleItem = null!; public bool flag;");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("mark-happened-once target must be DateTime", StringComparison.Ordinal));
    }

    [Fact]
    public void MarkHappenedOnceRejectsLiteralTarget()
    {
        var result = Run("use sampleItem here:\n mark-happened-once 1\nend", "public LogicObj sampleItem = null!;");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("assignable flag field", StringComparison.Ordinal));
    }

    [Fact]
    public void DomainHandlerPrimitivesAndMarkHappenedEmitExistingApis()
    {
        var result = Run("pickup item:\n    nar: picked\nend\ntalk-here roomA:\n    nar: talked\nend\ncancel-text-input ti:\n    nar: cancelled\nend\ndef mark:\n    mark-happened stamp\nend", "public LogicObj item = null!; public Room roomA = null!; public TextInput ti = null!; public DateTime stamp;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.Contains("addHandlerPickUp(item", generated);
        Assert.Contains("addHandlerTalkHere(roomA", generated);
        Assert.Contains("addHandlerCancelTextInput(ti", generated);
        Assert.Contains("stamp = System.DateTime.Now;", generated);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void ParameterizedDialogueEmitsTheExistingInstaArgument()
    {
        var result = Run("use player here:\n player: \"{1}, ciao!\" insta: (nome)\nend", "public Character player = null!; public string nome() => \"Nome\";");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.Contains("dial(player,\"{1}, ciao!\", insta: nome());", generated);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void ParameterizedDialogueRejectsAnUnmatchedPlaceholder()
    {
        var result = Run("use player here:\n player: \"Ciao {2}\" insta: (nome)\nend", "public Character player = null!; public string nome() => \"Nome\";");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("requires at least 2 insta arguments", StringComparison.Ordinal));
    }

    [Fact]
    public void MarkHappenedRejectsWrongTypesAndNonAssignableTargets()
    {
        var wrongType = Run("def mark:\n    mark-happened flag\nend", "public bool flag;");
        Assert.Contains(wrongType.Diagnostics, d => d.GetMessage().Contains("mark-happened target must be DateTime", StringComparison.Ordinal));
        var literal = Run("def mark:\n    mark-happened 1\nend");
        Assert.Contains(literal.Diagnostics, d => d.GetMessage().Contains("assignable timestamp field", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateRoomChangedIsDiagnostic()
    {
        var result = Run("room-changed roomA:\n nar: uno\nend\nroom-changed roomA:\n nar: due\nend", "public Room roomA = null!; protected override void configureActionHandlers() { }");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Duplicate room-changed"));
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void BeforeRoomChangeBindsContextAndEmitsRuntimeHookOverride()
    {
        var result = Run("before-room-change:\n if (from == roomA and to == roomB):\n  prevent-room-change\n end\nend", "public Room roomA = null!; public Room roomB = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.Contains("protected override bool hasGeneratedBeforeRoomChange => true;", generated);
        Assert.Contains("protected override void beforeRoomChangeGenerated(Room from, Room to, WalkPath fromToSegment, WalkPath fullPath, BeforeRoomChangeInput e)", generated);
        Assert.Contains("if ((from == roomA && to == roomB))", generated);
        Assert.Contains("e.canChangeRoom = false;", generated);
        Assert.DoesNotContain("foreach", generated, StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void AfterActionExecutedBindsNormalCutSceneAndActionContextMembers()
    {
        var result = Run("after-action-executed:\n    if ((actionContext.WasPerformedOn villain) or actionContext.IsMove):\n        player.Aspect = null\n    end\n    if (cs.Count > 0):\n        player.Aspect = null\n    end\nend", "public Character player = null!; public Character villain = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.Contains("public override void after_action_executed(CutScene cs, ActionContext actionContext)", generated);
        Assert.Contains("actionContext.WasPerformedOn(villain)", generated);
        Assert.Contains("actionContext.IsMove", generated);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void AfterActionExecutedIsUnique()
    {
        var result = Run("after-action-executed:\nend\nafter-action-executed:\nend");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Duplicate after-action-executed", StringComparison.Ordinal));
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void BeforeActionExecutedIsUnique()
    {
        var result = Run("before-action-executed:\nend\nbefore-action-executed:\nend");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Duplicate before-action-executed", StringComparison.Ordinal));
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void StartGameIsUnique()
    {
        var result = Run("start-game:\nend\nstart-game:\nend");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Duplicate start-game", StringComparison.Ordinal));
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void BeforeRoomChangeIsUniqueAndPreventIsContextual()
    {
        var duplicate = Run("before-room-change:\nend\nbefore-room-change:\nend");
        Assert.Contains(duplicate.Diagnostics, d => d.GetMessage().Contains("Duplicate before-room-change", StringComparison.Ordinal));
        var outside = Run("def f:\n prevent-room-change\nend");
        Assert.Contains(outside.Diagnostics, d => d.GetMessage().Contains("only valid inside before-room-change", StringComparison.Ordinal));
    }

    [Fact]
    public void BeforeRoomChangeExposesTechnicalParametersThroughNormalExpressions()
    {
        var result = Run("before-room-change:\n    if (e.canChangeRoom and (fromToSegment.contains roomA)):\n        e.canChangeRoom = false\n    end\n    var first = fullPath.locations.First ()\n    if (not ((curCutScene).isEmpty)):\n        e.canChangeRoom = true\n    end\nend", "public Room roomA = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.True(generated.Contains("e.canChangeRoom=false;", StringComparison.Ordinal), generated);
        Assert.Contains("fromToSegment.contains(roomA)", generated);
        Assert.Contains("System.Linq.Enumerable.First(fullPath.locations)", generated);
        AssertGeneratedCompilationSucceeds(result);
        // Assert the bound calls and logical negation, not the emitter's
        // spelling of extension calls or redundant expression parentheses.
        var generatedTree = result.Compilation.SyntaxTrees.Single(t =>
            t.GetText().ToString().Contains(SegusumGeneratedSource.Marker, StringComparison.Ordinal));
        var semantic = result.Compilation.GetSemanticModel(generatedTree);
        var negation = Assert.Single(generatedTree.GetRoot().DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.PrefixUnaryExpressionSyntax>()
            .Where(n => n.IsKind(SyntaxKind.LogicalNotExpression) &&
                n.Operand.DescendantNodesAndSelf()
                    .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
                    .Any(call => semantic.GetSymbolInfo(call).Symbol is IMethodSymbol method && method.Name == "isEmpty")));
        Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax operand = negation.Operand;
        while (operand is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax grouped)
            operand = grouped.Expression;
        var emptyCall = Assert.IsType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>(operand);
        var emptyMethod = Assert.IsAssignableFrom<IMethodSymbol>(semantic.GetSymbolInfo(emptyCall).Symbol);
        Assert.Equal("isEmpty", emptyMethod.Name);
        Assert.Contains(emptyCall.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>(),
            call => semantic.GetSymbolInfo(call).Symbol is IMethodSymbol method && method.Name == "curCutScene");
    }

    [Fact]
    public void RoomChangedAlreadyRegisteredByCSharpIsDiagnostic()
    {
        var world = "[SegusumWorld(\"game\")] public abstract partial class World : WorldBase { protected World() : base(\"en\") { } public Room roomA = null!; protected override void configureActionHandlers() { addRoomChangedHandler(roomA, e => { }); } }";
        var result = RunWithWorld("world game\nroom-changed roomA:\n nar: duplicato\nend", world);
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("already registered by C#"));
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void MemberAccessAndNullAssignmentAreBound()
    {
        var result = Run("def clear:\n player.Aspect = null\n player.removeFromWorld ()\nend", "public Character player = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("player.Aspect=null", Generated(result));
        Assert.Contains("player.removeFromWorld();", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void RawDialogueAndNarrativeTextPreserveQuotesAndMarkup()
    {
        var result = Run("use player here:\n player: I said \"ciao\" to the guide![[sample translation]]\n nar: You place the sample on the workbench.\n nar-room: La stanza è immersa nel silenzio.\nend", "public Character player = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.Contains("I said \\\"ciao\\\" to the guide![[sample translation]]", generated);
        Assert.Contains("narText(\"You place the sample on the workbench.\")", generated);
        Assert.Contains("narRoom(\"La stanza è immersa nel silenzio.\", curRoom", generated);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void RefIsReservedForFutureFunctionReferences()
    {
        var result = Run("def f:\n var callback = ref helper\nend");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Function references are reserved"));
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void NullLiteralIsNotAnObjectValue()
    {
        var valid = Run("def clear:\n refObj = null\nend", "public string? refObj = null;");
        Assert.DoesNotContain(valid.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        AssertGeneratedCompilationSucceeds(valid);

        var objectValue = Run("def clear:\n refObj = objectValue\nend", "public string? refObj = null!; public object objectValue = null!;");
        Assert.Contains(objectValue.Diagnostics, d => d.GetMessage().Contains("assignment type mismatch"));

        var valueType = Run("def clear:\n number = null\nend", "public int number;");
        Assert.Contains(valueType.Diagnostics, d => d.GetMessage().Contains("assignment type mismatch"));
    }

    [Fact]
    public void RoslynAccessibilityRejectsPrivateBaseButAllowsProtectedReceiverRule()
    {
        var privateBase = RunWithWorld("world game\ndef check ret bool:\n ret hidden\nend", "[SegusumWorld(\"game\")] public abstract partial class World : Base { protected World() : base() { } protected override void configureActionHandlers() { } } public class Base : WorldBase { protected Base() : base(\"en\") { } private bool hidden; protected bool visible; }");
        Assert.Contains(privateBase.Diagnostics, d => d.GetMessage().Contains("Unknown identifier 'hidden'"));

        var protectedReceiver = Run("def check ret bool:\n ret self.visible\nend", "public World self => this; protected bool visible;");
        Assert.DoesNotContain(protectedReceiver.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        AssertGeneratedCompilationSucceeds(protectedReceiver);

        var invalidReceiver = RunWithWorld("world game\ndef check ret bool:\n ret baseObj.visible\nend", "public class Base : WorldBase { protected Base() : base(\"en\") { } protected bool visible; } [SegusumWorld(\"game\")] public abstract partial class World : Base { protected World() : base() { } public Base baseObj = null!; protected override void configureActionHandlers() { } }");
        Assert.Contains(invalidReceiver.Diagnostics, d => d.GetMessage().Contains("Unknown or inaccessible member 'visible'"));
    }

    [Fact]
    public void PrivateSamePartialAndInternalSameAssemblyRemainAccessible()
    {
        var result = Run("def check ret bool:\n ret (privateValue and internalValue)\nend", "private bool privateValue; internal bool internalValue;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        AssertGeneratedCompilationSucceeds(result);
    }

    private const string BranchingCombineFixture = """
world game
combine sampleToken with gatekeeper:
    phrase "inspect the brass token at the gate"
    exp exInspectToken
    if (objectiveIsCurrent goalOpenGate):
        if (namedCutSceneIsSeen ncsReadManual):
            player: "The manual lists a brass token among the accepted passes."
            partner: "Which page?"
            player: "Please check whether the mark matches the diagram."
            gatekeeper: "The mark is too faint to read without a lamp."
            player: "We should fetch a lamp before proceeding."
            partner: "There is a lamp beside the workbench."
        else:
            player: "We have not read the manual yet."
        end
    elif (gateAlreadyOpen):
        player: "The token is no longer needed."
        partner: "The gate has already been opened."
        player: "Then we can continue through the gate."
    else:
        player: "Perhaps we should first find out what the token is for."
        partner: "The gatekeeper can tell us where to look."
        player: "Let us ask before doing anything else."
    end
end
""";

    [Fact]
    public void BranchingCombineAcceptanceCompilesAndBinds()
    {
        var parsed = DslParser.Parse(new DslSource("combine-fixture.seg", BranchingCombineFixture));
        Assert.Empty(parsed.Diagnostics);
        var result = Run(BranchingCombineFixture, """
public Character sampleToken = null!;
public Character gatekeeper = null!;
public Character player = null!;
public Character partner = null!;
public Explanation exInspectToken = null!;
public Objective goalOpenGate = null!;
public NamedCutSceneId ncsReadManual = null!;
public bool gateAlreadyOpen() => true;
""");
        Assert.True(result.Diagnostics.Length == 0, string.Join(Environment.NewLine, result.Diagnostics.Select(d => d.ToString())));
        AssertGeneratedCompilationSucceeds(result);
        var generated = Generated(result);
        Assert.Contains("addHandlerCombine(sampleToken,gatekeeper", generated);
        Assert.Contains("exInspectToken", generated);
        Assert.Contains("objectiveIsCurrent(goalOpenGate)", generated);
        Assert.Contains("namedCutSceneIsSeen(ncsReadManual)", generated);
        Assert.Contains("gateAlreadyOpen()", generated);
        Assert.Contains("#line 2 \"test.seg\"", generated);
    }

    private const string CycleHandlerFixture = """
world game
def createSampleCycle ret Cycle:
    var cyc = new-cycle
    add cyc cidSampleFirst
        caretaker: "The clock has stopped again."
        player: "Can we inspect the mechanism?"
        caretaker: "The small wheel is missing a tooth; we will need a replacement."
        partner: "I will check the drawer for spare parts."
    end
    add cyc cidSampleSecond
        caretaker: "The spare wheel is too large."
        player: "Could we try the smaller one?"
        caretaker: "The axle must be cleaned before fitting a new wheel."
        partner: "I will bring a cleaning cloth."
    end
    ret cyc
end

use caretaker for goalRepairClock:
    exp exNeedsRepair
    if (namedCutSceneIsSeen ncsClockInspection):
        player: "Could you show us how to repair the clock?"
        var cyc = createSampleCycle ()
        next cyc
    else:
        makes-no-sense
    end
end
""";

    [Fact]
    public void CycleHandlerAcceptanceCompilesAndBinds()
    {
        var parsed = DslParser.Parse(new DslSource("cycle-fixture.seg", CycleHandlerFixture));
        Assert.Empty(parsed.Diagnostics);
        var result = Run(CycleHandlerFixture, """
public Character caretaker = null!;
public Character player = null!;
public Character partner = null!;
public Objective goalRepairClock = null!;
public Explanation exNeedsRepair = null!;
public NamedCutSceneId ncsClockInspection = null!;
""");
        Assert.True(result.Diagnostics.Length == 0, string.Join(Environment.NewLine, result.Diagnostics.Select(d => d.ToString())));
        AssertGeneratedCompilationSucceeds(result);
        var generated = Generated(result);
        Assert.Equal(1, Count(generated, "public CycleElemId cidSampleFirst { get; set; } = new();"));
        Assert.Equal(1, Count(generated, "public CycleElemId cidSampleSecond { get; set; } = new();"));
        Assert.Contains("cyc.addToCycle(cidSampleFirst", generated);
        Assert.Contains("cyc.addToCycle(cidSampleSecond", generated);
        Assert.Contains("namedCutSceneIsSeen(ncsClockInspection)", generated);
        Assert.Contains("execNextInCycle(cyc)", generated);
        Assert.Contains("e.makesNoSenseAtThisTime = true;", generated);
    }

    [Fact]
    public void WorldDiscoveryUsesExplicitAttributeAndIgnoresDerivedTutorialWorld()
    {
        var result = RunWithWorld("world game\nvar cyc = new-cycle\nadd cyc fix7\nend", "[SegusumWorld(\"game\")] public abstract partial class GameWorld : WorldBase { protected GameWorld() : base(\"en\") { } protected override void configureActionHandlers() { } } [SegusumWorld(\"tutorial\")] public partial class TutorialWorld : GameWorld { }");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "SEGDSL200");
        Assert.Contains("partial class GameWorld", Generated(result));
        Assert.Contains("partial class TutorialWorld", Generated(result));
        Assert.Equal(2, Count(Generated(result), "protected override void configureGeneratedActionHandlers()"));
    }

    [Fact]
    public void WorldDiscoveryDoesNotUseClassNameConvention()
    {
        var result = RunWithWorld("world game\nvar cyc = new-cycle", "[SegusumWorld(\"game\")] public abstract partial class PincoPallinoWorld : WorldBase { }");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "SEGDSL200");
        Assert.Contains("partial class PincoPallinoWorld", Generated(result));
    }

    [Fact]
    public void WorldDiscoveryReportsUnknownWorldId()
    {
        var result = RunWithWorld("world missing\nvar cyc = new-cycle", "[SegusumWorld(\"game\")] public abstract partial class GameWorld : WorldBase { }");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Unknown SegusumWorld id 'missing'"));
    }

    [Fact]
    public void WorldDiscoveryReportsDuplicateAttributeId()
    {
        var result = RunWithWorld("world game\nvar cyc = new-cycle", "[SegusumWorld(\"game\")] public abstract partial class FirstWorld : WorldBase { } namespace Other { [SegusumWorld(\"game\")] public abstract partial class SecondWorld : WorldBase { } }");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Duplicate SegusumWorld id 'game'"));
    }

    [Fact]
    public void WorldDiscoveryReportsNonPartialTarget()
    {
        var result = RunWithWorld("world game\nvar cyc = new-cycle", "[SegusumWorld(\"game\")] public abstract class GameWorld : WorldBase { }");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("must be declared partial"));
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void WorldDiscoveryReportsMissingTarget()
    {
        var result = RunWithWorld("world game\nvar cyc = new-cycle", "public abstract partial class OtherWorld : WorldBase { }");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Unknown SegusumWorld id 'game'"));
    }

    [Fact]
    public void MultipleFilesForOneWorldShareDslScope()
    {
        var result = RunWithWorldFiles("[SegusumWorld(\"game\")] public abstract partial class GameWorld : WorldBase { }", ("Nora.seg", "world game\ndef helper:\nend"), ("Villain.seg", "world game\ndef main:\n helper ()\nend"));
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "SEGDSL200");
        Assert.Contains("private void helper", Generated(result));
        Assert.Contains("private void main", Generated(result));
    }

    [Fact]
    public void DifferentWorldIdsGenerateSeparatePartialTargets()
    {
        var result = RunWithWorldFiles("[SegusumWorld(\"game\")] public abstract partial class GameWorld : WorldBase { protected GameWorld() : base(\"en\") { } } [SegusumWorld(\"tutorial\")] public abstract partial class TutorialWorld : GameWorld { protected TutorialWorld() : base() { } }", ("Game.seg", "world game\nvar gameCycle = new-cycle\nadd gameCycle gameId\nend"), ("Tutorial.seg", "world tutorial\nvar tutorialCycle = new-cycle\nadd tutorialCycle tutorialId\nend"));
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "SEGDSL200");
        Assert.Contains("partial class GameWorld", Generated(result));
        Assert.Contains("partial class TutorialWorld", Generated(result));
        Assert.Contains("public CycleElemId gameId", Generated(result));
        Assert.Contains("public CycleElemId tutorialId", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void WorldDirectiveDiagnosticsAreExplicit()
    {
        var world = "[SegusumWorld(\"game\")] public abstract partial class GameWorld : WorldBase { }";
        Assert.Contains(RunWithWorld("var cyc = new-cycle", world).Diagnostics, d => d.GetMessage().Contains("must begin with a world directive"));
        Assert.Contains(RunWithWorld("world game\nworld game\nvar cyc = new-cycle", world).Diagnostics, d => d.GetMessage().Contains("exactly once"));
        Assert.Contains(RunWithWorld("var cyc = new-cycle\nworld game", world).Diagnostics, d => d.GetMessage().Contains("before declarations"));
    }
    [Fact]
    public void CycleElementIdGeneratesOneExactPropertyAndUsesIt()
    {
        var result = Run("var cyc = new-cycle\nadd cyc fix7\nend\nadd cyc fix7\nend");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Duplicate CycleElementId declaration", StringComparison.Ordinal));
        Assert.Empty(result.GeneratedSources);

        var valid = Run("var cyc = new-cycle\nadd cyc fix7\nend\nnext cyc");
        AssertGeneratedCompilationSucceeds(valid);
        var generated = Generated(valid);
        Assert.Equal(1, Count(generated, "public CycleElemId fix7 { get; set; } = new();"));
        Assert.Contains("addToCycle(fix7", generated);
    }

    [Fact]
    public void ReusedNamedCutsceneIdInternsOneSymbolWhenMetadataMatches()
    {
        var result = Run("use thing here:\n    named-cutscene ncsTest \"Titolo\" curRoom thing:\n    end\n    named-cutscene ncsTest \"Titolo\" curRoom thing:\n    end\nend", "public LogicObj thing = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Equal(1, Count(Generated(result), "NamedCutSceneId ncsTest"));
    }

    [Fact]
    public void UnknownHelperTypeProducesExplicitDiagnostic()
    {
        var result = Run("def helper value: DefinitelyUnknownType:\nend");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Unknown SEG type 'DefinitelyUnknownType'", StringComparison.Ordinal));
    }

    [Fact]
    public void GenericTypesInDefSignaturesParseRecursively()
    {
        const string text = "world game\ndef first ret List<string>:\nend\ndef second ret Dictionary<string, int>:\nend\ndef third ret Dictionary<string, List<int>>:\nend\ndef fourth ret List<Dictionary<string, int>>:\nend\ndef fifth value: List<string> ret bool:\nend\n";
        var parsed = DslParser.Parse(new DslSource("generic-signatures.seg", text));

        Assert.Empty(parsed.Diagnostics);
        var functions = parsed.Document.Declarations.OfType<FunctionDeclaration>().ToArray();
        Assert.Equal("List<string>", functions[0].ReturnType);
        Assert.Equal("Dictionary<string, int>", functions[1].ReturnType);
        Assert.Equal("Dictionary<string, List<int>>", functions[2].ReturnType);
        Assert.Equal("List<Dictionary<string, int>>", functions[3].ReturnType);
        Assert.Equal(("value", "List<string>"), functions[4].Parameters.Single());
    }

    [Fact]
    public void GenericAndArrayDefTypesBindStructurally()
    {
        const string text = "world game\n" +
            "def strings ret List<string>:\n    ret null\nend\n" +
            "def map ret Dictionary<string, int>:\n    ret null\nend\n" +
            "def nested ret Dictionary<string, List<LogicObj>>:\n    ret null\nend\n" +
            "def array ret List<string>[]:\n    ret null\nend\n";
        var result = Run(text, "public LogicObj thing = null!;");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var generated = Generated(result);
        Assert.Contains("System.Collections.Generic.List<string> strings()", generated, StringComparison.Ordinal);
        Assert.Contains("System.Collections.Generic.Dictionary<string, int> map()", generated, StringComparison.Ordinal);
        Assert.Contains("System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<LogicObj>> nested()", generated, StringComparison.Ordinal);
        Assert.Contains("System.Collections.Generic.List<string>[] array()", generated, StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void GenericReturnTypeDoesNotExpandTheTypeIndex()
    {
        var result = Run("def sampleNormalizeText e: TextHandlerInput ret List<string>:\n    var chosenTextTrim = (e.chosenText.Trim).ToLower ()\n    ret (splitAndTrim chosenTextTrim)\nend", "private static System.Collections.Generic.List<string> splitAndTrim(string value) => new();");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        Assert.Contains("System.Collections.Generic.List<string> sampleNormalizeText", Generated(result), StringComparison.Ordinal);
        Assert.Contains("splitAndTrim(chosenTextTrim)", Generated(result), StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void MalformedGenericTypeTerminatesWithDiagnostic()
    {
        var parsed = DslParser.Parse(new DslSource("malformed-generic.seg", "world game\ndef broken ret List<\n"));

        Assert.NotEmpty(parsed.Diagnostics);
    }

    [Fact]
    public void ParamsRuntimeMethodAcceptsVariableDslArguments()
    {
        var result = Run("def check ret bool:\n    ret (noneOfThemWasSeenRecently 2 1 2)\nend");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("noneOfThemWasSeenRecently(2, 1, 2)", Generated(result), StringComparison.Ordinal);
    }

    [Fact]
    public void KebabCycleElementIdIsRejected()
    {
        var result = Run("var cyc = new-cycle\nadd cyc nora-spac-legn-livello24\nend");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("stable C# identifier"));
        Assert.DoesNotContain(result.GeneratedSources, x => x.SourceText.ToString().Contains("sampleSpac"));
    }

    [Fact]
    public void ForwardCycleElementReferenceResolvesToTheGeneratedProperty()
    {
        var result = Run("def use id: CycleElemId:\n helper id\nend\ndef main:\n use fix7\nend\nvar cyc = new-cycle\nadd cyc fix7\nend");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("use(fix7)", Generated(result));
        Assert.Contains("helper(id)", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void NamedKebabArgumentUsesTheRealParameterName()
    {
        var result = Run("def main:\n helper nome-parametro=1\nend");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("helper(nomeParametro: 1)", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void RuntimeCallsAcceptNamedOptionalArguments()
    {
        var result = Run("def main:\n changeRoom roomA callRoomChangedHandler=true\n narRoom \"Testo\" roomA removeIfLast=false alsoShowGraphicsInTextMode=true\n removeObjective objective solved=false\nend", "public Room roomA = null!; public Objective objective = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.Contains("changeRoom(roomA, callRoomChangedHandler: true)", generated);
        Assert.Contains("narRoom(\"Testo\", roomA, removeIfLast: false, alsoShowGraphicsInTextMode: true)", generated);
        Assert.Contains("removeObjective(objective, solved: false)", generated);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void TerminalColonAfterCallIsNotParsedAsNamedArgument()
    {
        var result = Run("def main:\n if (objectiveIsCurrent puTest):\n  var value = 1\n end\nend", "public Objective puTest = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("if (objectiveIsCurrent(puTest))", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void NamedArgumentAndLogicalContinuationRemainDistinctFromBlockColon()
    {
        var result = Run("def main:\n if ((objectiveIsCurrent puTest) and flag):\n  changeRoom roomA callRoomChangedHandler=false\n end\nend", "public Objective puTest = null!; public bool flag = true; public Room roomA = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("objectiveIsCurrent(puTest) && flag", Generated(result));
        Assert.Contains("changeRoom(roomA, callRoomChangedHandler: false)", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void MemberCallBeforeTerminalColonStillBindsItsArgument()
    {
        var result = Run("def main:\n if (roomA.wasEverVisitedBy player):\n  var value = 1\n end\nend", "public Room roomA = null!; public Character player = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("roomA.wasEverVisitedBy(player)", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void RandomExpressionUsesTheGeneralWorldCapability()
    {
        var result = Run("def main:\n var variante = random 3\nend");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("var variante = random(3);", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void ConditionalExpressionBindsAndGeneratesAsTernary()
    {
        var result = Run("def main:\n var selected = if ready then partner else player\nend", "public bool ready; public Character partner = null!; public Character player = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        Assert.Contains("var selected = (ready ? partner : player);", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void PrivateWorldMethodCanBeCalledDirectlyFromDsl()
    {
        var result = Run("def main:\n performSampleAction ()\nend", "private void performSampleAction() { }");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("performSampleAction();", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void ListLiteralSupportsRoomsAndContains()
    {
        var result = Run("def main:\n var rooms = [\n  roomA,\n  roomB\n ]\n if (rooms.Contains roomA):\n  var found = true\n end\nend", "public Room roomA = null!; public Room roomB = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("new Room[] { roomA, roomB }", Generated(result));
        Assert.Contains("System.Linq.Enumerable.Contains(rooms, roomA)", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void ListLiteralIsNotSpecificToRooms()
    {
        var result = Run("def main:\n var numbers = [1, 2, 3]\n var words = [\"a\", \"b\"]\nend");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("new int[] { 1, 2, 3 }", Generated(result));
        Assert.Contains("new string[] { \"a\", \"b\" }", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void StaticMembersCanBeUsedThroughATypeName()
    {
        var result = Run("def main ret bool:\n ret (state == TestEnums.running)\nend", "public int state; public static class TestEnums { public const int running = 1; }");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("state == TestEnums.running", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void UnknownIdentifierHasDslDiagnosticAndNoGeneratedSource()
    {
        var result = Run("def main:\n missing ()\nend");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Unknown function or method"));
        Assert.Empty(result.GeneratedSources);
    }

    [Theory]
    [InlineData("once", "Repeat.OnlyOnce")]
    [InlineData("forever", "Repeat.Forever")]
    public void RepeatModifiersUseRuntimeEnum(string modifier, string emittedValue)
    {
        var result = Run($"var cyc = new-cycle\nadd cyc fix7 {modifier}\nend");
        Assert.DoesNotContain(result.Diagnostics, d => d.GetMessage().Contains("Repeat"));
        Assert.Contains(emittedValue, Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void OmittedRepeatUsesRuntimeDefaultOverload()
    {
        var result = Run("var cyc = new-cycle\nadd cyc fix7\nend");
        var generated = Generated(result);
        Assert.DoesNotContain("Repeat.", generated);
        Assert.Contains("addToCycle(fix7", generated);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Theory]
    [InlineData("public CycleElemId fix7 { get; set; } = new();")]
    [InlineData("public CycleElemId fix7 = new();")]
    public void CycleElementIdReusesExistingWorldMemberWithoutRedeclaringIt(string member)
    {
        var result = Run("var cyc = new-cycle\nadd cyc fix7\nend", member);
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.DoesNotContain("CycleElemId fix7", generated, StringComparison.Ordinal);
        Assert.Contains("addToCycle(fix7", generated, StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void DomainOperationUsesBoundCyclePropertyAndDateTimeContext()
    {
        var result = Run("var cyc = new-cycle\nadd cyc fix7\n when (it not-seen-recently 5)\nend\ndef check id: CycleElemId ret bool:\n ret (id was-seen-at-least-once)\nend", "public DateTime? last { get; set; }");
        var generated = Generated(result);
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("x.notSeenRecently(5)", generated);
        Assert.Contains("wasSeenAtLeastOnce(id)", generated);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void NotPrecedenceIsPreservedInGeneratedCSharp()
    {
        var result = Run("var cyc = new-cycle\nadd cyc fix7\n when (not it not-seen-recently 5)\nend\ndef compare ret bool:\n ret (not a == b)\nend\ndef compare2 ret bool:\n ret (not a != b)\nend\ndef compare3 ret bool:\n ret (not n < m)\nend\ndef seen ret bool:\n ret (not fix7 was-seen-at-least-once)\nend", "public bool a; public bool b; public int n; public int m;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.Contains("return (!(a == b));", generated);
        Assert.Contains("return (!(a != b));", generated);
        Assert.Contains("return (!(n < m));", generated);
        Assert.Contains("!wasSeenAtLeastOnce(fix7)", generated);
        Assert.Contains("!x.notSeenRecently(5)", generated);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void PrivateMemberInTheTargetPartialIsAccessible()
    {
        var result = Run("def check ret bool:\n ret ownFlag\nend", "private bool ownFlag;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("return ownFlag;", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void PrivateBaseMemberIsNotAccessibleButProtectedAndPublicAre()
    {
        const string world = "public abstract class BaseWorld : WorldBase { protected BaseWorld() : base(\"en\") { } private bool hiddenBase; protected bool protectedBase; public bool publicBase; } [SegusumWorld(\"game\")] public abstract partial class World : BaseWorld { }";
        var hidden = RunWithWorld("world game\ndef check ret bool:\n ret hiddenBase\nend", world);
        Assert.Contains(hidden.Diagnostics, d => d.GetMessage().Contains("Unknown identifier"));

        var accessible = RunWithWorld("world game\ndef check ret bool:\n ret (protectedBase and publicBase)\nend", world);
        Assert.DoesNotContain(accessible.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        AssertGeneratedCompilationSucceeds(accessible);
    }

    [Fact]
    public void InaccessibleExactMemberDoesNotBlockAccessibleNormalizedMember()
    {
        const string world = "public abstract class BaseWorld : WorldBase { protected BaseWorld() : base(\"en\") { } private bool fooBar; public bool FooBar; } [SegusumWorld(\"game\")] public abstract partial class World : BaseWorld { }";
        var result = RunWithWorld("world game\ndef check ret bool:\n ret foo-bar\nend", world);
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("return FooBar;", Generated(result));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void MultipleAccessibleNormalizedMembersRemainAmbiguous()
    {
        const string world = "public abstract class BaseWorld : WorldBase { protected BaseWorld() : base(\"en\") { } public bool fooBar; public bool FooBar; } [SegusumWorld(\"game\")] public abstract partial class World : BaseWorld { }";
        var result = RunWithWorld("world game\ndef check ret bool:\n ret foo-bar\nend", world);
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("Ambiguous name"));
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void GeneratedCycleSourceContainsDslLineMappings()
    {
        var result = RunWithWorldFiles("[SegusumWorld(\"game\")] public abstract partial class World : WorldBase { protected World() : base(\"en\") { } public Character caretaker = null!; public Character player = null!; public Character partner = null!; public Objective goalRepairClock = null!; public Explanation exNeedsRepair = null!; public NamedCutSceneId ncsClockInspection = null!; protected override void configureActionHandlers() { } }", ("Gameplay/CycleFixture.seg", CycleHandlerFixture));
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.Contains("#line 7 \"Gameplay/CycleFixture.seg\"", generated);
        Assert.Contains("#line 2 \"Gameplay/CycleFixture.seg\"", generated);
        Assert.Contains("#line hidden", generated);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void DownstreamGeneratedErrorsMapToFunctionDialogueAndHandlerStatements()
    {
        var function = Run("def main ret bool:\n ret flag\nend", "public bool flag;");
        var functionError = CompileGeneratedMutation(function, "return flag;", "return missingValue;");
        AssertMappedTo(functionError, "test.seg", 3);

        var dialogue = Run("use player here:\n player: \"hello\"\nend", "public Character player = null!;");
        var dialogueError = CompileGeneratedMutation(dialogue, "dial(player,\"hello\");", "missingDial(player,\"hello\");");
        AssertMappedTo(dialogueError, "test.seg", 3);

        var handler = Run("use player here:\n helper ()\nend", "public Character player = null!; public void helper() { }");
        var handlerError = CompileGeneratedMutation(handler, "helper();", "missingHelper();");
        AssertMappedTo(handlerError, "test.seg", 3);
    }

    [Fact]
    public void BinderErrorMapsToTheCorrectFileInMergedWorld()
    {
        var result = RunWithWorldFiles("[SegusumWorld(\"game\")] public abstract partial class World : WorldBase { protected World() : base(\"en\") { } protected override void configureActionHandlers() { } }", ("Gameplay/CycleFixture.seg", "world game\ndef ok ret bool:\n ret true\nend"), ("Gameplay/OtherFixture.seg", "world game\nstate broken: MissingType = 1"));
        var error = Assert.Single(result.Diagnostics.Where(d => d.Id == "SEGDSL200" && d.GetMessage().Contains("Unknown or invalid state type", StringComparison.Ordinal)));
        AssertMappedTo(error, "Gameplay/OtherFixture.seg", 2);
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void DownstreamGeneratedErrorMapsToTheCorrectFileInMergedWorld()
    {
        var result = RunWithWorldFiles("[SegusumWorld(\"game\")] public abstract partial class World : WorldBase { protected World() : base(\"en\") { } protected override void configureActionHandlers() { } }", ("Gameplay/CycleFixture.seg", "world game\ndef ok ret bool:\n ret true\nend"), ("Gameplay/OtherFixture.seg", "world game\nstate broken: int = 1"));
        AssertGeneratedCompilationSucceeds(result);
        var error = CompileGeneratedMutation(result, "private int broken = 1;", "private MissingType broken = 1;", "Gameplay/OtherFixture.seg");
        Assert.Equal("CS0246", error.Id);
        AssertMappedTo(error, "Gameplay/OtherFixture.seg", 2);
    }

    private static RunResult Run(string dsl, string additionalMembers = "")
    {
        if (!dsl.StartsWith("world ", StringComparison.Ordinal)) dsl = "world game\n" + dsl;
        return RunWithWorld(dsl, $"[SegusumWorld(\"game\")] public abstract partial class World : WorldBase {{ protected World() : base(\"en\") {{ }} public void helper(int nomeParametro) {{ }} public void helper(CycleElemId id) {{ }} {additionalMembers} protected override void configureActionHandlers() {{ }} }}");
    }

    [Fact]
    public void ThisExpressionBindsAndGeneratesAsCurrentInstance()
    {
        var result = Run("def current:\n    var currentWorld = this\nend");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        Assert.Contains("var currentWorld = this;", Generated(result), StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void NamedCutsceneAndDomainStatementsAreEmitted()
    {
        var result = Run("use thing here:\n    named-cutscene ncsTest \"Titolo test\" curRoom thing:\n        nar-img \"img/test.png\" size medium show-in-text: Una narrazione.\n        text-input ti\n    end\nend", "public LogicObj thing = null!; public TextInput ti = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.Contains("NamedCutSceneId ncsTest", generated);
        Assert.Contains("serId = \"ncsTest\", titleUntranslated = \"Titolo test\".translatable()", generated);
        Assert.Contains("using (namedCutScene(ncsTest, curRoom, thing))", generated);
        Assert.DoesNotContain("foreach", generated, StringComparison.Ordinal);
        Assert.Contains("narImg(\"Una narrazione.\", \"img/test.png\", NarSize.Medium, alsoShowGraphicsInTextMode: true)", generated);
        Assert.DoesNotContain("narImg(\"\\\"Una narrazione.", generated, StringComparison.Ordinal);
        Assert.Contains("e.textInputToShow = ti;", generated);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void UseForExplanationIsPreservedInGeneratedRegistration()
    {
        var result = Run("use thing for objective:\n    exp explanation\n    nar: Testo\nend", "public LogicObj thing = null!; public Objective objective = null!; public Explanation explanation = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        Assert.Contains("addHandlerUseFor(thing,objective, explanation", Generated(result));
    }

    [Fact]
    public void NamedCutsceneIdsMustBeUnique()
    {
        var result = Run("use thing here:\n    named-cutscene ncsTest \"Titolo 1\" curRoom thing:\n    end\n    named-cutscene ncsTest \"Titolo 2\" curRoom thing:\n    end\n    named-cutscene missing \"Titolo 3\" curRoom thing:\n    end\nend", "public LogicObj thing = null!;");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("reused with incompatible titles", StringComparison.Ordinal));
    }

    [Fact]
    public void NamedCutsceneIdReusesExistingCSharpMemberWithoutRedeclaringIt()
    {
        var result = Run("use thing here:\n    named-cutscene ncsTest \"Titolo\" curRoom thing:\n    end\nend", "public LogicObj thing = null!; public NamedCutSceneId ncsTest = new();");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL"));
        var generated = Generated(result);
        Assert.DoesNotContain("NamedCutSceneId ncsTest", generated, StringComparison.Ordinal);
        Assert.Contains("namedCutScene(ncsTest", generated, StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void TextInputOutsideHandlerIsDiagnostic()
    {
        var result = Run("def helper:\n    text-input ti\nend", "public TextInput ti = null!;");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("text-input is only valid inside an action handler", StringComparison.Ordinal));
    }

    [Fact]
    public void SubmitTextInputWordsLowerAndExistsAreEmittedAsDomainOperations()
    {
        var result = Run("submit-text-input tiTest:\n    var spl = input.wordsLower\n    if (exists [\n        from spl w\n        where (w.startsWith \"bird\")\n    ]):\n        solve ()\n    else:\n        makes-no-sense\n    end\nend", "public TextInput tiTest = null!; public void solve() { } private static System.Collections.Generic.List<string> splittaInputEFaiLower(TextHandlerInput e) => new();");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var generated = Generated(result);
        Assert.Contains("addHandlerSubmitTextInput(tiTest", generated, StringComparison.Ordinal);
        Assert.Contains("var spl = splittaInputEFaiLower(e);", generated, StringComparison.Ordinal);
        Assert.Contains("System.Linq.Enumerable.Any(spl, w => w.StartsWith(\"bird\"))", generated, StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void NormalActionHandlersBindImplicitHandlerInputE()
    {
        var result = Run("use thing for objective:\n    someHelper e\nend", "public LogicObj thing = null!; public Objective objective = null!; public void someHelper(HandlerInput e) { }");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        Assert.Contains("someHelper(e);", Generated(result), StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void HandlerInputCanBePassedToTypedDefAndWrittenThroughNormalPropertyAccess()
    {
        var result = Run("use thing for objective:\n    helper e\nend\ndef helper e: HandlerInput:\n    e.makesNoSenseAtThisTime = true\nend", "public LogicObj thing = null!; public Objective objective = null!;");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var generated = Generated(result);
        Assert.Contains("helper(e);", generated, StringComparison.Ordinal);
        Assert.Contains("private void helper(HandlerInput e)", generated, StringComparison.Ordinal);
        Assert.True(generated.Contains("e.makesNoSenseAtThisTime=true;", StringComparison.Ordinal), $"Generated:\n{generated}");
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void TypedDefSupportsHandlerInputReadAndMultipleTypedParameters()
    {
        var result = Run("use thing for objective:\n    helper e 3\nend\ndef helper e: HandlerInput n: int ret bool:\n    var visible = e.makesNoSenseAtThisTime\n    ret (visible == true and n == 3)\nend", "public LogicObj thing = null!; public Objective objective = null!;");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var generated = Generated(result);
        Assert.Contains("private bool helper(HandlerInput e,int n)", generated, StringComparison.Ordinal);
        Assert.Contains("var visible = e.makesNoSenseAtThisTime;", generated, StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void TypedDefReportsAnUnresolvedParameterType()
    {
        var result = Run("def helper e: MissingHandlerInput:\n    ret e\nend", "public LogicObj thing = null!;");

        Assert.Contains(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
    }

    [Fact]
    public void MakesNoSensePropertyAssignmentRemainsDistinctFromFalseAssignment()
    {
        var result = Run("use thing here:\n    e.makesNoSenseAtThisTime = true\n    e.makesNoSenseAtThisTime = false\nend", "public LogicObj thing = null!;");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var generated = Generated(result);
        Assert.True(generated.Contains("e.makesNoSenseAtThisTime=true;", StringComparison.Ordinal), $"Generated:\n{generated}");
        Assert.Contains("e.makesNoSenseAtThisTime=false;", generated, StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void SubmitTextInputBindsEAsTextHandlerInputAndPreservesLocalScope()
    {
        var result = Run("submit-text-input tiTest:\n    var x = e.chosenText\n    var spl = splitAndTrim x\n    if (exists [from spl word where (word.Contains \"x\")]):\n        solve ()\n    end\nend", "public TextInput tiTest = null!; public void solve() { } private static System.Collections.Generic.List<string> splitAndTrim(string value) => new();");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var generated = Generated(result);
        Assert.Contains("var x = e.chosenText;", generated, StringComparison.Ordinal);
        Assert.Contains("var spl = splitAndTrim(x);", generated, StringComparison.Ordinal);
        Assert.Contains("System.Linq.Enumerable.Any(spl, word => word.Contains(\"x\"))", generated, StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void StaticEnumAndMemberAccessResolveThroughGeneralTypeLookup()
    {
        var result = Run("def enumValue ret NarSize:\n    ret NarSize.Medium\nend\ndef staticValue ret int:\n    ret World.StaticValue\nend\nuse thing here:\n    narImg \"x\" \"img.png\" size=NarSize.Medium\nend", "public static int StaticValue => 3; public LogicObj thing = null!;");

        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var generated = Generated(result);
        Assert.Contains("NarSize enumValue()", generated, StringComparison.Ordinal);
        Assert.Contains("return NarSize.Medium;", generated, StringComparison.Ordinal);
        Assert.Contains("return World.StaticValue;", generated, StringComparison.Ordinal);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void ListOfLogicObjectsBindsToEnumerableOfLogicObjects()
    {
        var result = Run("use thing here:\n    var objects = [a, b, c]\n    countObjects objects character\nend", "public LogicObj thing = null!; public LogicObj a = null!; public LogicObj b = null!; public LogicObj c = null!; public Character character = null!; private static int countObjects(System.Collections.Generic.IEnumerable<LogicObj> objects, Character character) => 0;");

        Assert.DoesNotContain(result.Diagnostics, d => d.GetMessage().Contains("incompatible", StringComparison.Ordinal));
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void ArrayReturnMaterializesCompatibleEnumerableOnlyAtArrayBoundary()
    {
        const string dsl = """
            def arrayResult ret Room[]:
                ret (rooms.Distinct)
            end
            def listResult ret List<Room>:
                ret roomList
            end
            def enumerableResult ret IEnumerable<Room>:
                ret (rooms.Distinct)
            end
            def literalResult ret Room[]:
                ret [roomA, roomB]
            end
            """;
        const string members = "public System.Collections.Generic.IEnumerable<Room> rooms = new System.Collections.Generic.List<Room>(); public System.Collections.Generic.List<Room> roomList = new(); public Room roomA = null!; public Room roomB = null!;";

        var result = Run(dsl, members);
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        var generated = Generated(result);
        Assert.Contains("return System.Linq.Enumerable.Distinct(rooms).ToArray();", generated, StringComparison.Ordinal);
        Assert.Contains("return roomList;", generated, StringComparison.Ordinal);
        Assert.Contains("return System.Linq.Enumerable.Distinct(rooms);", generated, StringComparison.Ordinal);
        Assert.DoesNotContain("return roomList.ToArray();", generated, StringComparison.Ordinal);
        Assert.Equal(1, generated.Split(".ToArray()", StringSplitOptions.None).Length - 1);
        AssertGeneratedCompilationSucceeds(result);
    }

    [Fact]
    public void SubmitTextInputIsRequiredForInputContext()
    {
        var result = Run("def bad:\n    var spl = input.wordsLower\nend");
        Assert.Contains(result.Diagnostics, d => d.GetMessage().Contains("'input' is only valid inside submit-text-input", StringComparison.Ordinal));
    }

    [Fact]
    public void CommentsAreIgnoredWithoutChangingStrings()
    {
        var result = Run("// declaration comment\nsubmit-text-input tiTest: // trailing\n    // body comment\n    nar: https://example.com/test // trailing comment\nend", "public TextInput tiTest = null!;");
        Assert.DoesNotContain(result.Diagnostics, d => d.Id.StartsWith("SEGDSL", StringComparison.Ordinal));
        Assert.Contains("narText(\"https://example.com/test\")", Generated(result), StringComparison.Ordinal);
        Assert.DoesNotContain("trailing comment", Generated(result), StringComparison.Ordinal);
    }

    private static RunResult RunWithWorld(string dsl, string worldSource)
    {
        return RunWithWorldFiles(worldSource, ("test.seg", dsl));
    }

    private static RunResult RunWithWorldFiles(string worldSource, params (string Path, string Text)[] files)
    {
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList() ?? new List<MetadataReference>();
        if (typeof(Seg.WorldBase).Assembly.Location is { Length: > 0 } location) references.Add(MetadataReference.CreateFromFile(location));
        var tree = CSharpSyntaxTree.ParseText($"using System; using Seg; namespace Demo {{ {worldSource} }}");
        var compilation = CSharpCompilation.Create("DslTest", new[] { tree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new SegusumGenerator());
        driver = driver.AddAdditionalTexts(ImmutableArray.Create<AdditionalText>(files.Select(x => (AdditionalText)new InMemoryAdditionalText(x.Path, x.Text)).ToArray()));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out _);
        var generatorDiagnostics = driver.GetRunResult().Diagnostics;
        var generated = driver.GetRunResult().Results.SelectMany(x => x.GeneratedSources).ToImmutableArray();
        return new RunResult(generatorDiagnostics, generated, updated);
    }

    private static DslSemanticWorkspace CreateSemanticWorkspace(string dslText, string worldSource)
    {
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(Seg.WorldBase).Assembly.Location));
        var tree = CSharpSyntaxTree.ParseText($"using System; using Seg; namespace Demo {{ public partial class Pinco : WorldBase {{ public Pinco() : base(\"en\") {{ }} {worldSource} }} }}", path: "World.cs");
        var compilation = CSharpCompilation.Create("DirtyPositionTooling", new[] { tree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.Pinco")!, new[] { new DslSource("Gameplay/Dirty.seg", dslText) });
    }

    private static DslSemanticWorkspace CreateSemanticWorkspace(string worldSource, params (string Path, string Text)[] dslSources)
    {
        var references = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!.Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path)).Cast<MetadataReference>().ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(Seg.WorldBase).Assembly.Location));
        var tree = CSharpSyntaxTree.ParseText($"using System; using Seg; namespace Demo {{ public partial class Pinco : WorldBase {{ public Pinco() : base(\"en\") {{ }} {worldSource} }} }}", path: "World.cs");
        var compilation = CSharpCompilation.Create("CrossFileDslTooling", new[] { tree }, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return new DslSemanticWorkspace(compilation, compilation.GetTypeByMetadataName("Demo.Pinco")!, dslSources.Select(x => new DslSource(x.Path, x.Text)));
    }

    private static SemanticDefinition? DefinitionAt(DslSemanticWorkspace workspace, string text, string tokenContext)
    {
        var offset = text.IndexOf(tokenContext, StringComparison.Ordinal);
        Assert.True(offset >= 0, $"Token context not found: {tokenContext}");
        var token = tokenContext.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        var span = SourceSpan.From("Gameplay/Dirty.seg", text, offset, token.Length);
        return workspace.GetDefinition("Gameplay/Dirty.seg", span.Line, span.Column);
    }

    private static string Generated(RunResult result) => string.Join("\n", result.GeneratedSources.Select(x => x.SourceText.ToString()));
    private static void AssertGeneratedCompilationSucceeds(RunResult result)
    {
        var errors = result.Compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(x => x.ToString())) + Environment.NewLine + Generated(result));
    }
    private static Diagnostic CompileGeneratedMutation(RunResult result, string original, string replacement, string mappedPath = "test.seg")
    {
        var tree = result.Compilation.SyntaxTrees.Single(x => x.GetText().ToString().Contains(SegusumGeneratedSource.Marker, StringComparison.Ordinal));
        var generated = tree.GetText().ToString().Replace(original, replacement, StringComparison.Ordinal);
        Assert.Contains(replacement, generated);
        var compilation = result.Compilation.RemoveSyntaxTrees(tree).AddSyntaxTrees(CSharpSyntaxTree.ParseText(generated, path: "generated.g.cs"));
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.NotEmpty(errors);
        var mapped = errors.Where(d => d.Location.GetMappedLineSpan().Path.Equals(mappedPath, StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.True(mapped.Length == 1, string.Join(Environment.NewLine, errors.Select(d => d.ToString())));
        return mapped[0];
    }
    private static void AssertMappedTo(Diagnostic diagnostic, string path, int line)
    {
        var span = diagnostic.Location.GetMappedLineSpan();
        Assert.Equal(path, span.Path);
        Assert.Equal(line - 1, span.StartLinePosition.Line);
    }
    private static int Count(string text, string value) => text.Split(value, StringSplitOptions.None).Length - 1;
    private static string ApplyEdits(string text, IEnumerable<WorkspaceTextEdit> edits)
    {
        foreach (var edit in edits.OrderByDescending(x => x.Span.Start))
            text = text.Remove(edit.Span.Start, edit.Span.Length).Insert(edit.Span.Start, edit.NewText);
        return text;
    }
    private sealed record RunResult(ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<GeneratedSourceResult> GeneratedSources, Compilation Compilation);

    private sealed class InMemoryAdditionalText(string path, string text) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(System.Threading.CancellationToken cancellationToken = default) => SourceText.From(text);
    }
}
