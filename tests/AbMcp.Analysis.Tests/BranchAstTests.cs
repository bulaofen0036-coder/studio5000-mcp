using AbMcp.Analysis;
using Xunit;

namespace AbMcp.Analysis.Tests;

public class BranchAstTests
{
    [Theory]
    [InlineData("XIC(A)MSO(Ax,Ctrl);", true)]
    [InlineData("MSO(Ax,Ctrl)XIC(A);", false)]
    [InlineData("MSO(Ax,Ctrl)XIC(A)OTE(O);", true)]
    [InlineData("DCS(Ctrl,A,B,C,D,E,F,G);", true)]
    public void ConditionalHardwareInstructionsRemainAuthorable(string text, bool accepted)
        => Assert.Equal(accepted, RungText.Validate(text).Errors.Count == 0);

    [Theory]
    [InlineData("XIC(A)GRT(X,Y);", false)]
    [InlineData("XIC(A)GT(X,Y)OTE(O);", true)]
    [InlineData("[OTE(O),LES(A,B)];", false)]
    [InlineData("[OTE(O),LT(A,B)OTE(P)];", true)]
    [InlineData("MOV(A);", false)]
    [InlineData("MOVE(A,B);", true)]
    [InlineData("EQU(A,B);", false)]
    [InlineData("EQ(A,B)OTE(O);", true)]
    [InlineData("LIM(0,A,10);", false)]
    [InlineData("LIMIT(0,A,10)OTE(O);", true)]
    [InlineData("LEQ(A);", false)]
    [InlineData("GE(A,B)OTE(O);", true)]
    public void MissingLegacyMetadataUsesCanonicalShape(string text, bool accepted)
        => Assert.Equal(accepted, RungText.Validate(text).Errors.Count == 0);

    [Fact]
    public void LegacyAvailabilityIsVersionAwareAndSuggestsCanonicalReplacement()
    {
        Assert.Empty(RungText.Validate("MOV(A,B);", revision: 35).Errors);
        Assert.Contains(RungText.Validate("MOV(A,B);", revision: 37).Errors, message => message.Contains("MOVE"));
        Assert.Empty(RungText.Validate("MOVE(A,B);", revision: 37).Errors);
    }

    [Theory]
    [InlineData("MOVE(1,Arr[3]);", true)]
    [InlineData("MOVE(1,Arr[-1]);", true)]
    [InlineData("MOVE(1,Arr[2]);", false)]
    [InlineData("MOVE(1,Arr[Index]);", false)]
    [InlineData("MOVE(1,Grid[2,Index]);", true)]
    [InlineData("MOVE(1,Grid[1,Index]);", false)]
    [InlineData("MOVE(1,Program:Other.Arr[6]);", true)]
    [InlineData("MOVE(1,Program:Other.Arr[5]);", false)]
    [InlineData("MOVE('Arr[100]',Text);", false)]
    public void RllChecksFixedBoundsWithoutInterpretingDynamicIndexesOrStrings(string rung, bool outOfBounds)
    {
        var model = ProjectModel.Load(System.Xml.Linq.XDocument.Parse("""
            <RSLogix5000Content><Controller Name="Test"><Tags>
            <Tag Name="Arr" DataType="DINT" Dimensions="8"/><Tag Name="Grid" DataType="DINT" Dimensions="2 3"/>
            <Tag Name="Index" DataType="DINT"/><Tag Name="Text" DataType="STRING"/>
            </Tags><Programs><Program Name="Demo"><Tags><Tag Name="Arr" DataType="DINT" Dimensions="3"/></Tags>
            <Routines><Routine Name="Main" Type="RLL"><RLLContent><Rung Number="0" Type="N"><Text/></Rung></RLLContent></Routine></Routines>
            </Program><Program Name="Other"><Tags><Tag Name="Arr" DataType="DINT" Dimensions="6"/></Tags></Program></Programs>
            </Controller></RSLogix5000Content>
            """));
        model.Doc.Descendants("Rung").Single().Element("Text")!.Value = rung;
        model = ProjectModel.Load(model.Doc);
        var precheck = StaticChecker.CheckRllArrayBounds(model, "Demo", [RungText.Parse(rung)]);
        Assert.Equal(outOfBounds, precheck.Count != 0);
        Assert.Equal(outOfBounds, StaticChecker.Check(model).Diagnostics.Any(d => d.Code == "ARRAY_INDEX_OUT_OF_BOUNDS"));
    }

    [Fact]
    public void EncodedAoiInterfacesAreKnownAndRequiredPinsHaveExactArity()
    {
        var model = ProjectModel.Load(System.Xml.Linq.XDocument.Parse("""
            <RSLogix5000Content><Controller Name="Test"><AddOnInstructionDefinitions>
            <EncodedData EncodedType="AddOnInstructionDefinition" Name="Signed" SignatureID="16#1234"><Parameters>
            <Parameter Name="EnableIn" Required="false" Visible="false" DataType="BOOL" Usage="Input"/>
            <Parameter Name="X" Required="true" Visible="true" DataType="DINT" Usage="Input"/>
            <Parameter Name="Optional" Required="false" Visible="true" DataType="DINT" Usage="Input"/>
            </Parameters></EncodedData><EncodedData EncodedType="AddOnInstructionDefinition" Name="Opaque"/>
            </AddOnInstructionDefinitions></Controller></RSLogix5000Content>
            """));
        Assert.True(model.FindAoi("Signed")!.Protected);
        var signatures = RungText.AoiSignatures(model);
        Assert.Empty(RungText.Validate("Signed(Inst,A);", signatures).Errors);
        Assert.NotEmpty(RungText.Validate("Signed(Inst,A,B);", signatures).Errors);
        Assert.Empty(RungText.Validate("Opaque(Inst,A,B);", signatures).Errors);
    }

    [Fact]
    public void StaticCheckerRetainsLegacyOperandCountAndLocation()
    {
        var model = ProjectModel.Load(System.Xml.Linq.XDocument.Parse("""
            <RSLogix5000Content><Controller Name="Test"><Tags>
            <Tag Name="A" DataType="DINT" TagType="Base"/>
            </Tags><Programs><Program Name="Demo"><Routines><Routine Name="Main" Type="RLL"><RLLContent>
            <Rung Number="3" Type="N"><Text>MOV(A);</Text></Rung>
            </RLLContent></Routine></Routines></Program></Programs></Controller></RSLogix5000Content>
            """));
        Assert.Contains(StaticChecker.Check(model).Diagnostics, d => d.Code == "OPERAND_COUNT" && d.Instruction == "MOV" && d.Rung == 3 && d.Routine == "Main");
    }

    [Fact]
    public void NativeNeutralTextWhitespaceIsComparedWithoutChangingQuotedData()
    {
        Assert.Equal(RungText.CanonicalText("[xic(A), XIC(B)]OTE(O);"), RungText.CanonicalText("[XIC(A) ,XIC(B) ] OTE(O);"));
        Assert.NotEqual(RungText.CanonicalText("MOVE('a b',S);"), RungText.CanonicalText("MOVE('ab',S);"));
        Assert.NotEqual(RungText.CanonicalText("MOVE('a',S);"), RungText.CanonicalText("MOVE('A',S);"));
    }
    [Theory]
    [InlineData("[XIC(A),XIC(B)]OTE(O);")]
    [InlineData("XIC(A)[OTE(O),OTE(P)];")]
    [InlineData("[XIC(A),[XIC(B),XIC(C)]XIO(D)]OTE(O);")]
    [InlineData("XIC(A)[[XIC(B),XIC(C)]OTE(O),XIO(D)OTE(P)];")]
    [InlineData("[XIC(A),XIC(B)][XIC(C),XIO(D)]OTE(O);")]
    [InlineData("XIC(A)OTE(O);")]
    [InlineData("XIC(A)[XIC(B),XIO(C)]OTE(O);")]
    [InlineData("XIC(A)[[OTE(O),OTE(P)],OTE(Q)];")]
    [InlineData("[XIC(A)OTE(O),XIO(B)OTE(P)];")]
    [InlineData("[XIC(A),XIC(B),XIO(C)]OTE(O);")]
    [InlineData("[XIC(A),[XIO(B),[XIC(C),XIO(D)]]]OTE(O);")]
    [InlineData("XIC(BA[0])OTE(O);")]
    [InlineData("EQ(DA[0],1)OTE(O);")]
    public void PreservesBranchStructureAndAcceptsOutputBranches(string text)
    {
        var parsed = RungText.Validate(text);
        Assert.Empty(parsed.Errors);
        Assert.NotNull(parsed.Root);
        if (text.StartsWith('[') || text.Contains("[X" ) || text.Contains("[OTE"))
            Assert.Contains(parsed.Root!.Nodes, node => node is RungBranchNode);
    }

    [Fact]
    public void ArrayBracketsAreOperandsRatherThanBranchNodes()
    {
        var parsed = RungText.Validate("EQ(DA[0],1)OTE(O);");
        Assert.Empty(parsed.Errors);
        Assert.Equal(2, parsed.Root!.Nodes.Count);
        Assert.All(parsed.Root.Nodes, node => Assert.IsType<RungInstructionNode>(node));
    }

    [Theory]
    [InlineData("[XIC(A),XIC(B)OTE(O);")]
    [InlineData("XIC(A)]OTE(O);")]
    [InlineData("XIC(A),XIC(B)OTE(O);")]
    [InlineData("[XIC(A),XIC(B)];")]
    [InlineData("XIC(A)[OTE(O),XIC(B)];")]
    [InlineData("[[OTE(O),XIC(A)],OTE(P)];")]
    [InlineData("[XIC(A)XIC(B),XIC(C)OTE(O);")]
    [InlineData("[XIC(A),XIC(B)]]OTE(O);")]
    [InlineData("[[XIC(A),XIC(B)]OTE(O);")]
    [InlineData("[OTE(O),XIC(A)];")]
    [InlineData("XIC(A)[XIC(B),XIO(C)];")]
    [InlineData("XIC(A)[OTE(O),[OTE(P),XIO(B)]];")]
    [InlineData("[XIC(A)OTE(O),XIC(B)];")]
    [InlineData("[XIC(A),XIC(B)]XIC(C);")]
    [InlineData("[[XIC(A),XIC(B)],XIC(C)]XIO(D);")]
    [InlineData("XIC(BA[0)OTE(O);")]
    public void RejectsMalformedOrIncompleteTerminalPaths(string text) => Assert.NotEmpty(RungText.Validate(text).Errors);

    [Fact]
    public void UsesCatalogArityAndAllowsSystemValueEmptyInstance()
    {
        Assert.NotEmpty(RungText.Validate("XIC(A,B)OTE(O);").Errors);
        Assert.NotEmpty(RungText.Validate("UNKNOWN_INSTR(A);").Errors);
        Assert.Empty(RungText.Validate("GSV(WallClockTime,,LocalDateTime,Clock[0]);").Errors);
    }

    [Fact]
    public void UsesProjectAoiInterfaceInsteadOfCallingItAnUnknownInstruction()
    {
        var signatures = new Dictionary<string, RungSignature>(StringComparer.OrdinalIgnoreCase) { ["MyAoi"] = new(3, 3) };
        Assert.Empty(RungText.Validate("MyAoi(Instance,A,B);", signatures).Errors);
        Assert.NotEmpty(RungText.Validate("MyAoi(Instance,A);", signatures).Errors);
        Assert.NotEmpty(RungText.Validate("MyAoi(Instance,A,B,7);", signatures).Errors);
    }

    // These boundaries were checked by raw V37 import/Build on the isolated 5069 oracle.
    [Theory]
    [InlineData("[]OTE(O1);", true)]
    [InlineData("[,]OTE(O1);", true)]
    [InlineData("[XIC(A),]OTE(O1);", true)]
    [InlineData("[XIC(A),,XIC(B)]OTE(O1);", true)]
    [InlineData("[XIC(A)]OTE(O1);", false)]
    [InlineData("XIC(A)OTE(O1)OTE(O2);", true)]
    [InlineData("OTE(O1)XIC(A)OTE(O2);", true)]
    public void MatchesNativeCompilerBoundary(string text, bool accepted)
        => Assert.Equal(accepted, RungText.Validate(text).Errors.Count == 0);

    // Instruction-probe evidence: the same typed operands failed Build at the right rail,
    // and adding NOP was then verified by the V37 compiler.
    [Theory]
    [InlineData("HMIBC(Ctrl);", false)]
    [InlineData("HMIBC(Ctrl)NOP();", true)]
    [InlineData("SBR();", false)]
    [InlineData("SBR()NOP();", true)]
    [InlineData("SQI(Arr[0],255,Dest,Ctl,8,0);", false)]
    [InlineData("SQI(Arr[0],255,Dest,Ctl,8,0)NOP();", true)]
    public void CatalogInputBoxesRequireOutputTerminal(string text, bool accepted)
        => Assert.Equal(accepted, RungText.Validate(text).Errors.Count == 0);

    [Fact]
    public void VisibleOptionalAoiParametersDoNotAddRllCallOperands()
    {
        var model = ProjectModel.Load(System.Xml.Linq.XDocument.Parse("<RSLogix5000Content SoftwareRevision='37.00'><Controller Name='Test' ProcessorType='5069-L330ER'><AddOnInstructionDefinitions><AddOnInstructionDefinition Name='Opt'><Parameters><Parameter Name='EnableIn' DataType='BOOL' Usage='Input' Required='false' Visible='false'/><Parameter Name='RequiredValue' DataType='DINT' Usage='Input' Required='true' Visible='true'/><Parameter Name='VisibleOptional' DataType='DINT' Usage='Input' Required='false' Visible='true'/></Parameters><LocalTags/><Routines/></AddOnInstructionDefinition></AddOnInstructionDefinitions></Controller></RSLogix5000Content>"));
        var signatures = RungText.AoiSignatures(model);
        Assert.Empty(RungText.Validate("Opt(Instance,Value);", signatures).Errors);
        Assert.NotEmpty(RungText.Validate("Opt(Instance,Value,7);", signatures).Errors);
    }
}
