using Segusum.Translator.Core;

namespace Segusum.Translator.Core.Tests;

public sealed class DslBranchingCombineExtractionTests
{
    [Fact]
    public void ExtractsBranchingCombineDialoguesFromDslAst()
    {
        const string dsl = """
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
        var root = Path.Combine(Path.GetTempPath(), "segusum-dsl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "combine-fixture.seg"), dsl);
            var extracted = new DslSourceStringExtractor().Extract(root);
            Assert.Equal(14, extracted.Count);
            Assert.All(extracted, x => Assert.Equal("combine-fixture.seg", x.RelativePath));
            Assert.Equal(new[]
            {
                "inspect the brass token at the gate", "The manual lists a brass token among the accepted passes.", "Which page?", "Please check whether the mark matches the diagram.", "The mark is too faint to read without a lamp.", "We should fetch a lamp before proceeding.", "There is a lamp beside the workbench.", "We have not read the manual yet.", "The token is no longer needed.", "The gate has already been opened.", "Then we can continue through the gate.", "Perhaps we should first find out what the token is for.", "The gatekeeper can tell us where to look.", "Let us ask before doing anything else."
            }, extracted.Select(x => x.Value));
            Assert.All(extracted, x => Assert.InRange(x.LineNumber, 1, 26));
            Assert.Equal(14, extracted.Select(x => x.LineNumber).Distinct().Count());
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
