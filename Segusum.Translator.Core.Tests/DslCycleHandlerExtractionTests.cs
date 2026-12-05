using Segusum.Translator.Core;

namespace Segusum.Translator.Core.Tests;

public sealed class DslCycleHandlerExtractionTests
{
    [Fact]
    public void ExtractsAllNineCycleHandlerDialoguesFromDslAst()
    {
        const string dsl = """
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
    exp explanation
    if (namedCutSceneIsSeen ncs):
        player: "Could you show us how to repair the clock?"
        makes-no-sense
    end
end
""";
        var root = Path.Combine(Path.GetTempPath(), "segusum-dsl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "cycle-fixture.seg"), dsl);
            var extracted = new DslSourceStringExtractor().Extract(root);
            Assert.Equal(9, extracted.Count);
            Assert.All(extracted, x => Assert.Equal("cycle-fixture.seg", x.RelativePath));
            Assert.Equal(new[]
            {
                "The clock has stopped again.",
                "Can we inspect the mechanism?",
                "The small wheel is missing a tooth; we will need a replacement.",
                "I will check the drawer for spare parts.",
                "The spare wheel is too large.",
                "Could we try the smaller one?",
                "The axle must be cleaned before fitting a new wheel.",
                "I will bring a cleaning cloth.",
                "Could you show us how to repair the clock?"
            }, extracted.Select(x => x.Value));
            Assert.Equal(4, extracted.Take(4).Select(x => x.LineNumber).Distinct().Count());
            Assert.True(extracted.Max(x => x.LineNumber) > extracted.Min(x => x.LineNumber));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
