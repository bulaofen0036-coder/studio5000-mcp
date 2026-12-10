using AbMcp.Analysis;
using Xunit;

namespace AbMcp.Analysis.Tests;

public class InstructionDataTests
{
    [Fact]
    public void CatalogHasCanonicalInstructionsAndLegacySpellings()
    {
        Assert.True(InstructionData.All().Count >= 300);
        Assert.NotNull(InstructionData.Get("pide"));
        Assert.NotNull(InstructionData.Get("PCE"));
        Assert.Null(InstructionData.Get("THIS_INSTRUCTION_DOES_NOT_EXIST"));
    }

    [Fact]
    public void VerifiedTimerExampleDeclaresItsRequiredStructure()
    {
        var ton = InstructionData.Get("TON")!;
        Assert.Equal("pass", ton["languages"]!["RLL"]!["status"]!.GetValue<string>());
        var sample = ton["languages"]!["RLL"]!["sample"]!;
        Assert.Contains("TON(", sample["text"]!.GetValue<string>());
        Assert.Contains(sample["tags"]!.AsArray(), t => t!["dataType"]!.GetValue<string>() == "TIMER");
        Assert.False(ton["nativeSupported"]!["ST"]!.GetValue<bool>());
    }

    [Fact]
    public void PideDeclaresPidEnhancedRatherThanPid()
    {
        var pide = InstructionData.Get("PIDE")!;
        Assert.Equal("PID_ENHANCED", pide["structType"]!.GetValue<string>());
        Assert.Equal("pass", pide["languages"]!["ST"]!["status"]!.GetValue<string>());
    }

    [Fact]
    public void ReadOnlyQueriesReturnDetachedData()
    {
        var first = InstructionData.Get("COP")!;
        first["mnemonic"] = "MUTATED";
        Assert.Equal("COP", InstructionData.Get("COP")!["mnemonic"]!.GetValue<string>());
    }

    [Fact]
    public void EveryPublishedPassHasCompilerEvidenceAndDeclarations()
    {
        foreach (var entry in InstructionData.All())
        foreach (var language in new[] { "RLL", "ST" })
        {
            var state = entry["languages"]![language]!;
            if (state["status"]!.GetValue<string>() != "pass") continue;
            var sample = state["sample"]!;
            Assert.True(sample["compilerVerified"]!.GetValue<bool>());
            Assert.False(string.IsNullOrWhiteSpace(sample["text"]!.GetValue<string>()));
            Assert.NotNull(sample["tags"]);
            Assert.False(string.IsNullOrWhiteSpace(sample["evidence"]!.GetValue<string>()));
        }
    }
}
