using System.Diagnostics;

using System.Xml.Linq;

using AbMcp.Analysis;

using Xunit;

using Xunit.Abstractions;



namespace AbMcp.Analysis.Tests;



public sealed class AnalysisTests(ITestOutputHelper output)

{

    [Theory]

    [InlineData("converted.L5X", 1, 0)]

    [InlineData("behav-full.L5X", 2, 2)]

    public void V37CompilePassedFixturesHaveNoErrors(string fixture, int routines, int lines)

    {

        var report = StaticChecker.Check(Load(fixture));

        Assert.DoesNotContain(report.Diagnostics, d => d.Severity == "error");

        Assert.Equal(routines, report.RoutinesChecked);

        Assert.Equal(lines, report.StLinesChecked);

    }



    [Theory]

    [InlineData("XIC(Missing)OTE(B);", "UNDEFINED_TAG", "XIC", 0, "Missing")]

    [InlineData("TON(N,?,?);", "OPERAND_TYPE", "TON", 0, "N")]

    [InlineData("CTU(T1,?,?);", "OPERAND_TYPE", "CTU", 0, "T1")]

    [InlineData("QWERBAD(A);", "UNKNOWN_INSTRUCTION", "QWERBAD", null, null)]

    [InlineData("XIC(A,B)OTE(B);", "OPERAND_COUNT", "XIC", null, null)]

    [InlineData("XIC(Record.BadMember)OTE(B);", "UNDEFINED_MEMBER", "XIC", 0, "Record.BadMember")]

    [InlineData("XIC(N.32)OTE(B);", "UNDEFINED_MEMBER", "XIC", 0, "N.32")]

    [InlineData("XIC(T1.BadMember)OTE(B);", "UNDEFINED_MEMBER", "XIC", 0, "T1.BadMember")]

    [InlineData("JSR(MissingRoutine,0);", "JSR_TARGET_MISSING", "JSR", 0, "MissingRoutine")]

    [InlineData("XIC(A)OTE(B)", "RLL_SYNTAX", null, null, null)]

    [InlineData("[XIC(A),XIC(B)OTE(B);", "RLL_SYNTAX", null, null, null)]

    [InlineData("XIC(A;", "RLL_SYNTAX", null, null, null)]

    public void InjectedRllFaultHasExactCoordinates(string rung, string code, string? mnemonic, int? index, string? operand)

    {

        var doc = Copy();

        AddSymbols(doc);

        AddRung(doc, 17, rung);

        var diagnostics = StaticChecker.Check(ProjectModel.Load(doc), new("MainProgram", "MainRoutine")).Diagnostics;

        var found = Assert.Single(diagnostics, d => d.Code == code);

        Assert.Equal("Program:MainProgram", found.Container);

        Assert.Equal("MainRoutine", found.Routine);

        Assert.Equal("RLL", found.RoutineType);

        Assert.Equal(17, found.Rung);

        Assert.Equal(mnemonic, found.Instruction);

        Assert.Equal(index, found.OperandIndex);

        Assert.Equal(operand, found.Operand);

        Assert.Equal(rung, found.Text);

    }



    [Theory]

    [InlineData("N := Mystery + 1;", "ST_UNDEFINED", "Mystery")]

    [InlineData("IF A THEN", "ST_SYNTAX", null)]

    [InlineData("CASE N OF", "ST_SYNTAX", null)]

    [InlineData("FOR N := 0 TO 3 DO", "ST_SYNTAX", null)]

    [InlineData("WHILE A DO", "ST_SYNTAX", null)]

    [InlineData("REPEAT", "ST_SYNTAX", null)]

    [InlineData("N := (N + 1;", "ST_SYNTAX", null)]

    [InlineData("JSR(MissingRoutine,0);", "JSR_TARGET_MISSING", "MissingRoutine")]

    [InlineData("N := N + Array[BadIndex];", "ST_UNDEFINED", "BadIndex")]

    public void InjectedStFaultHasOriginalLineNumber(string source, string code, string? operand)

    {

        var doc = Copy();

        AddSymbols(doc);

        SetSt(MainProgram(doc).Element("Routines")!.Elements("Routine").Single(r => (string?)r.Attribute("Name") == "Calc"),

            (31, source), (32, "N := 16#FF;"));

        var report = StaticChecker.Check(ProjectModel.Load(doc), new("MainProgram", "Calc"));

        var found = Assert.Single(report.Diagnostics, d => d.Code == code);

        Assert.Equal("Program:MainProgram", found.Container);

        Assert.Equal("Calc", found.Routine);

        Assert.Equal("ST", found.RoutineType);

        Assert.Equal(31, found.Line);

        Assert.Equal(source, found.Text);

        Assert.Equal(operand, found.Operand);

        Assert.Null(found.Rung);

    }



    [Fact]

    public void LegalScopesAndOperandsAreAcceptedAndReferencesResolveToTheirOwner()

    {

        var doc = Copy();

        AddSymbols(doc);

        MainProgram(doc).Element("Tags")!.Add(Tag("A", "DINT"));

        Controller(doc).Element("Tags")!.Add(Tag("AliasN", "DINT", new XAttribute("AliasFor", "N")));

        Controller(doc).Element("Modules")!.Add(

            XElement.Parse("""<Module Name="InputCard" ParentModule="Local"><Ports><Port Upstream="true" Address="7"/></Ports></Module>"""));

        Controller(doc).Element("AddOnInstructionDefinitions")!.Add(XElement.Parse("""

            <AddOnInstructionDefinition Name="Gate">

              <Parameters><Parameter Name="Input" DataType="BOOL" Usage="Input"/></Parameters>

              <LocalTags><LocalTag Name="Output" DataType="BOOL"/></LocalTags>

              <Routines><Routine Name="Logic" Type="RLL"><RLLContent>

                 <Rung Number="8" Type="N"><Text>XIC(Input)OTE(Output);</Text></Rung>

              </RLLContent></Routine></Routines>

            </AddOnInstructionDefinition>

            """));

        AddRung(doc, 4, "[XIC(Local:7:I.Data.0),XIC(InputCard:I.Data.0)]XIC(S:FS)XIC(A.31)OTE(B);");

        AddRung(doc, 5, "MOVE(Array[Idx],AliasN);");

        AddRung(doc, 6, "XIC(T1.DN)XIC(Record.GoodMember)OTE(B);");

        AddRung(doc, 7, "TON(T1,?,?)JSR(Calc,0);");

        SetSt(MainProgram(doc).Element("Routines")!.Elements("Routine").Single(r => (string?)r.Attribute("Name") == "Calc"),

            (20, "(* IF EndBad"), (22, "OffScope := Nope; *)"), (24, "IF B THEN"),

            (25, "  N := ABS(Array[Idx]); // Ghost"), (26, "  TextTag := 'Missing, [)] $' ignored';"),

            (27, "  N := DINT#2 + 16#AB;"), (28, "END_IF;"));

        var m = ProjectModel.Load(doc);

        Assert.Empty(StaticChecker.Check(m).Diagnostics);

        Assert.Empty(CrossReference.FindTagUsages(m, "A"));

        var shadow = Assert.Single(CrossReference.FindTagUsages(m, "a", "mainprogram"));

        Assert.Equal(("Program:MainProgram", "MainRoutine", 4, "XIC", "read", "A.31"),

            (shadow.Container, shadow.Routine, shadow.Index, shadow.Instruction, shadow.Access, shadow.Operand));

        var indexes = CrossReference.FindTagUsages(m, "Idx");

        Assert.Equal(2, indexes.Count);

        Assert.Contains(indexes, u => (u.RoutineType, u.Index, u.Access) == ("RLL", 5, "read"));

        Assert.Contains(indexes, u => (u.RoutineType, u.Index, u.Access) == ("ST", 25, "read"));

        var writes = CrossReference.FindTagUsages(m, "N");

        Assert.Contains(writes, u => u.Index == 5 && u.Operand == "AliasN" && u.Access == "write");

        Assert.Contains(writes, u => u.Index == 25 && u.Operand == "N" && u.Access == "write");

        Assert.Contains(CrossReference.FindTagUsages(m, "Local:7:I.Data"), u => u.Index == 4);

        Assert.Empty(CrossReference.FindTagUsages(m, "Input"));

        var aoi = StaticChecker.Check(m, new(Aoi: "gate", Routine: "LOGIC"));

        Assert.Equal(1, aoi.RoutinesChecked);

        Assert.Equal(1, aoi.RungsChecked);

    }



    [Fact]

    public void RemoteChassisModuleTagsResolveByAdapterAndSlot()

    {

        var doc = Copy();

        AddSymbols(doc);

        Controller(doc).Element("Modules")!.Add(

            XElement.Parse("""<Module Name="Rack" ParentModule="Local"><Ports><Port Upstream="true" Address="10.0.0.3"/></Ports></Module>"""),

            XElement.Parse("""<Module Name="Rack_DI_03" ParentModule="Rack"><Ports><Port Upstream="true" Address="3"/></Ports></Module>"""));

        AddRung(doc, 4, "XIC(Rack:3:I.Pt00.Data)OTE(B);");

        Assert.Empty(StaticChecker.Check(ProjectModel.Load(doc)).Diagnostics);

        AddRung(doc, 5, "XIC(Rack:9:I.Pt00.Data)OTE(B);");   // 不存在的槽号仍要报

        Assert.Contains(StaticChecker.Check(ProjectModel.Load(doc)).Diagnostics, d => d.Operand == "Rack:9:I.Pt00.Data");

    }



    [Fact]

    public void StWholeArrayAsScalarIsReportedButElementsAndAoiArgumentsAreNot()

    {

        var doc = Copy();

        AddSymbols(doc);

        Controller(doc).Element("Tags")!.Add(Tag("Other", "DINT", new XAttribute("Dimensions", "8")));

        var calc = MainProgram(doc).Element("Routines")!.Elements("Routine").Single(r => (string?)r.Attribute("Name") == "Calc");

        // 反例（必须放行）：元素、COP 写首元素、SIZE 整数组

        SetSt(calc, (1, "IF Array[1] <> Other[1] THEN N := 1; END_IF;"), (2, "COP(Array[0], Other[0], 8);"), (3, "SIZE(Array, 0, N);"));

        Assert.Empty(StaticChecker.Check(ProjectModel.Load(doc)).Diagnostics);

        // 正例：整数组比较（实测工程真编译报 AUDIT_MUSTBEDISCRETE 的两种写法）

        SetSt(calc, (1, "IF Array <> Other THEN N := 1; END_IF;"), (2, "COP(Array, Other, 1);"));

        var d = StaticChecker.Check(ProjectModel.Load(doc)).Diagnostics.Where(x => x.Code == "ARRAY_NOT_INDEXED").ToList();

        Assert.Equal(4, d.Count);

        Assert.Contains(d, x => x.Line == 2 && x.Instruction == "COP" && x.Operand == "Array");

    }



    [Fact]

    public void ExternalAccessToAoiInOutIsReportedButInputIsNot()

    {

        var doc = Copy();

        AddSymbols(doc);

        Controller(doc).Element("AddOnInstructionDefinitions")!.Add(XElement.Parse("""

            <AddOnInstructionDefinition Name="Mgr" Revision="1.0"><Parameters>

              <Parameter Name="EnableIn" DataType="BOOL" Usage="Input"/><Parameter Name="EnableOut" DataType="BOOL" Usage="Output"/>

              <Parameter Name="Speed" DataType="DINT" Usage="Input"/>

              <Parameter Name="Door" DataType="RecordType" Usage="InOut"/>

            </Parameters><Routines><Routine Name="Logic" Type="ST"><STContent><Line Number="0"><![CDATA[Door.GoodMember := Speed > 0;]]></Line></STContent></Routine></Routines>

            </AddOnInstructionDefinition>

            """));

        Controller(doc).Element("Tags")!.Add(Tag("MgrInst", "Mgr"));

        var calc = MainProgram(doc).Element("Routines")!.Elements("Routine").Single(r => (string?)r.Attribute("Name") == "Calc");

        SetSt(calc, (1, "MgrInst.Speed := 5;"), (2, "Mgr(MgrInst, Record);"));

        Assert.Empty(StaticChecker.Check(ProjectModel.Load(doc)).Diagnostics);

        SetSt(calc, (1, "MgrInst.Door.GoodMember := 1;"), (2, "Mgr(MgrInst, Record);"));

        Assert.Contains(StaticChecker.Check(ProjectModel.Load(doc)).Diagnostics, x => x.Code == "AOI_INOUT_EXTERNAL" && x.Line == 1);

    }



    [Fact]

    public void StIgnoresTypedLiteralsAndPreservesNestedBlockAndCallReferences()

    {

        var doc = Copy();

        SetSt(MainProgram(doc).Element("Routines")!.Elements("Routine").Single(r => (string?)r.Attribute("Name") == "Calc"),

            (10, "REPEAT"),

            (12, "CASE N OF"),

            (14, "0: N := ABS(N) + DINT#-2;"),

            (16, "ELSE N := Mode#Auto;"),

            (18, "END_CASE;"),

            (20, "UNTIL N > 10 END_REPEAT;"));

        var project = ProjectModel.Load(doc);

        Assert.Empty(StaticChecker.Check(project).Diagnostics);

        var usages = CrossReference.FindTagUsages(project, "N");

        var absolute = Assert.Single(usages, u => u.Instruction == "ABS");

        Assert.Equal(("read", 14, 0), (absolute.Access, absolute.Index, absolute.OperandIndex));

        Assert.Contains(usages, u => u.Index == 14 && u.Instruction is null && u.Access == "write");

        Assert.Contains(usages, u => u.Index == 20 && u.Access == "read");

    }



    [Fact]

    public void ExplicitProgramReferenceIsNotAttributedToControllerTag()

    {

        var doc = Copy();

        var other = XElement.Parse("""

            <Program Name="Other"><Tags><Tag Name="A" DataType="BOOL"/></Tags><Routines/></Program>

            """);

        Controller(doc).Element("Programs")!.Add(other);

        AddRung(doc, 9, "XIC(Program:Other.A)OTE(A);");

        var m = ProjectModel.Load(doc);

        Assert.Empty(StaticChecker.Check(m).Diagnostics);

        Assert.Equal("read", Assert.Single(CrossReference.FindTagUsages(m, "A", "Other")).Access);

        var controller = CrossReference.FindTagUsages(m, "A");

        Assert.Equal("write", Assert.Single(controller, u => u.RoutineType == "RLL").Access);

        Assert.Equal("read", Assert.Single(controller, u => u.RoutineType == "ST").Access);

    }



    [Fact]

    public void RungParserPreservesNestedArgumentsStringsBranchesAndOffsets()

    {

        const string text = " [XIC(Array[Index[0]]),CMP((N+2) > 0)]CONCAT(A,'a,$'x[)]',B);";

        var parsed = RungText.Parse(text);

        Assert.Empty(parsed.Errors);

        Assert.Equal(new[] { "XIC", "CMP", "CONCAT" }, parsed.Instructions.Select(i => i.Mnemonic));

        Assert.Equal("Array[Index[0]]", Assert.Single(parsed.Instructions[0].Operands));

        Assert.Equal("(N+2) > 0", Assert.Single(parsed.Instructions[1].Operands));

        Assert.Equal("CONCAT(A,'a,$'x[)]',B)", text.Substring(parsed.Instructions[2].Start, parsed.Instructions[2].Length));

    }



    [Fact]

    public void UnsupportedAndProtectedRoutinesAreCountedAsSkipped()

    {

        var doc = Copy();

        var routines = MainProgram(doc).Element("Routines")!;

        routines.Add(XElement.Parse("""<Routine Name="Chart" Type="SFC"/>"""));

        routines.Add(XElement.Parse("""<Routine Name="Protected" Type="RLL"><EncodedData/></Routine>"""));

        var report = StaticChecker.Check(ProjectModel.Load(doc));

        Assert.Contains("Program:MainProgram/Chart (SFC)", report.Skipped);

        Assert.Contains("Program:MainProgram/Protected (protected)", report.Skipped);

        Assert.Equal(2, report.RoutinesChecked);

    }



    [Fact]

    public void MotionSampleProducesCoverageAndDiagnosticDetails()

    {

        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "t1_full.L5X");

        var timer = Stopwatch.StartNew();

        var project = ProjectModel.Load(path);

        var loaded = timer.Elapsed;

        timer.Restart();

        var report = StaticChecker.Check(project);

        var checkedTime = timer.Elapsed;

        Assert.True(report.RungsChecked > 20);

        Assert.True(report.StLinesChecked > 20);

        output.WriteLine($"Loaded {loaded.TotalMilliseconds:F1} ms, checked {checkedTime.TotalMilliseconds:F1} ms");

        output.WriteLine($"Routines={report.RoutinesChecked} Rungs={report.RungsChecked} STLines={report.StLinesChecked} Skipped={report.Skipped.Count}");

        output.WriteLine($"Diagnostics={report.Diagnostics.Count} (error={report.Diagnostics.Count(d => d.Severity == "error")})");

        foreach (var diagnostic in report.Diagnostics.Take(20))

            output.WriteLine($"{diagnostic.Code} {diagnostic.Container}/{diagnostic.Routine} rung={diagnostic.Rung} line={diagnostic.Line} operand={diagnostic.Operand} {diagnostic.Message}");

    }



    [Fact]

    public void ValidateAliasTarget_AcceptsValidAndRejectsMissing()

    {

        var doc = Copy();

        AddSymbols(doc);

        var model = ProjectModel.Load(doc);

        Assert.Null(CrossReference.ValidateAliasTarget(model, "Record.GoodMember", null));

        Assert.Null(CrossReference.ValidateAliasTarget(model, "Idx.0", null));

        Assert.NotNull(CrossReference.ValidateAliasTarget(model, "NoSuchTag", null));

        Assert.NotNull(CrossReference.ValidateAliasTarget(model, "Record.BadMember", null));

        Assert.NotNull(CrossReference.ValidateAliasTarget(model, "Idx.32", null));

    }



    private static ProjectModel Load(string name) => ProjectModel.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    [Theory]
    [InlineData("XIC(Alm.InAlm)OTE(B);", "Alm.InAlm")]
    [InlineData("MOVE(Loop.OUTX,Rv);", "Loop.OUTX")]
    [InlineData("XIC(Msg.ERRCODE)OTE(B);", "Msg.ERRCODE")]
    [InlineData("XIC(Alm.InAlarm)MOVE(Loop.OUT,Rv)XIC(Msg.ER)OTE(B);", null)] // 哨兵：V37 真实成员名必须放行
    public void BuiltinStructureMembersFollowV37Definitions(string rung, string? badOperand)
    {
        var doc = Copy();
        Controller(doc).Element("Tags")!.Add(Tag("Alm", "ALARM_DIGITAL"), Tag("Loop", "PID"), Tag("Msg", "MESSAGE"), Tag("Rv", "REAL"));
        AddRung(doc, 17, rung);
        var bad = StaticChecker.Check(ProjectModel.Load(doc), new("MainProgram", "MainRoutine")).Diagnostics
            .Where(d => d.Code == "UNDEFINED_MEMBER").ToList();
        if (badOperand is null) Assert.Empty(bad);
        else Assert.Equal(badOperand, Assert.Single(bad).Operand);
    }

    private static XDocument Copy() => new(Load("behav-full.L5X").Doc);

    private static XElement Controller(XDocument doc) => doc.Root!.Element("Controller")!;

    private static XElement MainProgram(XDocument doc) => Controller(doc).Element("Programs")!.Elements("Program").First();

    private static XElement Tag(string name, string type, params XAttribute[] attributes) =>

        new("Tag", new XAttribute("Name", name), new XAttribute("DataType", type), attributes);



    private static void AddSymbols(XDocument doc)

    {

        Controller(doc).Element("DataTypes")!.Add(XElement.Parse("""

            <DataType Name="RecordType"><Members>

                <Member Name="GoodMember" DataType="BOOL" Dimension="0"/>

            </Members></DataType>

            """));

        Controller(doc).Element("Tags")!.Add(Tag("Record", "RecordType"),

            Tag("Array", "DINT", new XAttribute("Dimensions", "8")), Tag("Idx", "DINT"), Tag("TextTag", "STRING"));

    }



    private static void AddRung(XDocument doc, int number, string text)

    {

        var routine = MainProgram(doc).Element("Routines")!.Elements("Routine")

            .Single(r => (string?)r.Attribute("Name") == "MainRoutine");

        if (routine.Element("RLLContent") is null) routine.Add(new XElement("RLLContent"));

        routine.Element("RLLContent")!.Add(new XElement("Rung", new XAttribute("Number", number),

            new XAttribute("Type", "N"), new XElement("Text", new XCData(text))));

    }



    private static void SetSt(XElement routine, params (int Number, string Text)[] lines)

    {

        routine.Element("STContent")!.ReplaceNodes(lines.Select(line => new XElement("Line",

            new XAttribute("Number", line.Number), new XText("\n"), new XCData(line.Text), new XText("\n"))));

    }

}

