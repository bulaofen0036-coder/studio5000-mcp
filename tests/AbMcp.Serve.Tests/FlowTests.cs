using System.IO.Compression;
using System.Diagnostics;
using System.Xml.Linq;
using AbMcp.Analysis;
using AbMcp.Server.Tools;
using Xunit;
using Xunit.Abstractions;

namespace AbMcp.Serve.Tests;

public sealed class FlowTests(ITestOutputHelper output)
{
    private const string Headers = "位号,描述,类型,模块型号,槽号,通道,量程下限,量程上限,单位\n";

    private static ProjectModel Fixture() => ProjectModel.Load(XDocument.Parse("""
        <RSLogix5000Content TargetType="Controller" SoftwareRevision="37.00">
          <Controller Name="SyntheticFlow" ProcessorType="5069-L330ER" MajorRev="37" MinorRev="11">
            <DataTypes><DataType Name="SampleUDT"><Members><Member Name="Sample" DataType="REAL"/></Members></DataType></DataTypes>
            <Modules>
              <Module Name="Local" CatalogNumber="5069-L330ER"><Ports><Port Id="1" Type="5069" Upstream="false"><Bus Size="32"/></Port></Ports></Module>
              <Module Name="ExistingOut" ParentModule="Local" ParentModPortId="1" CatalogNumber="5069-OB16/A">
                <Ports><Port Id="1" Type="5069" Address="2" Upstream="true"/></Ports>
                <Communications><Connections><Connection><OutputTag><Data Format="Decorated"><Structure>
                  <StructureMember Name="Pt00"><DataValueMember Name="Data" DataType="BOOL"/></StructureMember>
                </Structure></Data></OutputTag></Connection></Connections></Communications>
              </Module>
            </Modules>
            <AddOnInstructionDefinitions>
              <AddOnInstructionDefinition Name="NeverCalled" Revision="1.0"><Parameters><Parameter Name="PV" Usage="Input" DataType="REAL"/></Parameters></AddOnInstructionDefinition>
              <AddOnInstructionDefinition Name="UsedAoi" Revision="1.0"/>
            </AddOnInstructionDefinitions>
            <Tags>
              <Tag Name="Limit" DataType="BOOL"><Description>输入 | 传感器</Description><Data Format="Decorated"><DataValue DataType="BOOL" Value="1"/></Data></Tag>
              <Tag Name="Output" TagType="Alias" AliasFor="Local:2:O.Pt00.Data"/>
              <Tag Name="OutputAlias" TagType="Alias" AliasFor="Output"/>
              <Tag Name="Unused" DataType="DINT"/>
              <Tag Name="Bits" DataType="BOOL" Dimensions="2"/>
              <Tag Name="AoiInstance" DataType="UsedAoi"/>
            </Tags>
            <Programs>
              <Program Name="Run" MainRoutineName="Main"><Routines>
                <Routine Name="Main" Type="RLL"><RLLContent>
                  <Rung Number="0"><Text>XIC(Limit)OTE(Output);</Text></Rung>
                  <Rung Number="1"><Text>OTE(Local:2:O.Pt00.Data);</Text></Rung>
                  <Rung Number="2"><Text>OTE(Bits[0]);</Text></Rung>
                  <Rung Number="3"><Text>OTE(Bits[1]);</Text></Rung>
                  <Rung Number="4"><Text>UsedAoi(AoiInstance);</Text></Rung>
                  <Rung Number="5"><Text>OTE(OutputAlias);</Text></Rung>
                </RLLContent></Routine>
                <Routine Name="Calc" Type="ST"><STContent><Line Number="7">Limit := TRUE;</Line></STContent></Routine>
              </Routines></Program>
              <Program Name="Spare"><Tags><Tag Name="Limit" DataType="BOOL"/></Tags><Routines>
                <Routine Name="Empty" Type="RLL"><RLLContent/></Routine>
                <Routine Name="Shielded" Type="ST"><EncodedData/></Routine>
                <Routine Name="SpareLogic" Type="RLL"><RLLContent>
                  <Rung Number="1"><Text>OTE(Limit);</Text></Rung>
                </RLLContent></Routine>
              </Routines></Program>
            </Programs>
            <Tasks><Task Name="MainTask" Type="PERIODIC" Rate="20" Priority="8"><ScheduledPrograms><ScheduledProgram Name="Run"/></ScheduledPrograms></Task></Tasks>
          </Controller>
        </RSLogix5000Content>
        """));

    [Fact]
    public void ImportPlansDefaultsReuseAndAnalogCalibrationWithoutMutation()
    {
        var model = Fixture();
        var before = model.Doc.ToString();
        var plan = PointList.Plan(model, Csv("Push,\"启,停\",DI,,1,3,,,\nLamp,灯,DO,,2,0,,,\nPressure,压力,AI,,3,7,-10,100,bar\n"));
        Assert.Empty(plan.Conflicts);
        Assert.Equal(new[] { "5069-IB16", "5069-IF8" }, plan.Modules.Select(m => m.CatalogNumber));
        Assert.Contains(plan.Tags, t => t.Name == "Push" && t.AliasFor == "Local:1:I.Pt03.Data" && t.Description == "启,停");
        Assert.Contains(plan.Tags, t => t.Name == "Lamp" && t.AliasFor == "Local:2:O.Pt00.Data");
        Assert.Contains(plan.Tags, t => t.Name == "Pressure_EUMin" && t.Value?.GetSingle() == -10);
        Assert.Contains(plan.Tags, t => t.Name == "Pressure_EUMax" && t.Value?.GetSingle() == 100);
        Assert.Contains(plan.Tags, t => t.Name == "Pressure_EUMin" && t.Description!.Contains("bar"));
        Assert.Equal(before, model.Doc.ToString());
    }

    [Fact]
    public void ImportConflictSentinelsIdentifyExactRows()
    {
        var rows = Csv("Bad-Name,错,DI,,1,16,,,\nAgain,错,DI,NO-SUCH-MODULE,3,0,,,\nAgain,错,DI,,2,0,,,\nUnused,错,AO,,4,0,20,10,mA\n");
        var plan = PointList.Plan(Fixture(), rows);
        Assert.Contains(plan.Conflicts, issue => issue.Row == 2 && issue.Code == "INVALID_NAME");
        Assert.Contains(plan.Conflicts, issue => issue.Row == 2 && issue.Code == "CHANNEL_OUT_OF_RANGE");
        Assert.Contains(plan.Conflicts, issue => issue.Row == 3 && issue.Code == "UNKNOWN_MODEL");
        Assert.Contains(plan.Conflicts, issue => issue.Row == 4 && issue.Code == "SLOT_OCCUPIED");
        Assert.Contains(plan.Conflicts, issue => issue.Row == 4 && issue.Code == "DUPLICATE_NAME");
        Assert.Contains(plan.Conflicts, issue => issue.Row == 5 && issue.Code == "TAG_EXISTS");
        Assert.Contains(plan.Conflicts, issue => issue.Row == 5 && issue.Code == "INVALID_RANGE");
    }

    [Fact]
    public void WorkbookUsesRelationshipAndSparseCells()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "_rels/.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="wb" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            Add(zip, "xl/workbook.xml", """<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Points" sheetId="9" r:id="data"/></sheets></workbook>""");
            Add(zip, "xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="data" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="/xl/worksheets/points.xml"/><Relationship Id="strings" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings" Target="strings.xml"/></Relationships>""");
            Add(zip, "xl/strings.xml", """<sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><si><r><t>Test</t></r><r><t>Point</t></r></si></sst>""");
            Add(zip, "xl/worksheets/points.xml", """
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>
                  <row r="1">
                    <c r="A1" t="inlineStr"><is><t>位号</t></is></c><c r="B1" t="inlineStr"><is><t>描述</t></is></c>
                    <c r="C1" t="inlineStr"><is><t>类型</t></is></c><c r="D1" t="inlineStr"><is><t>模块型号</t></is></c>
                    <c r="E1" t="inlineStr"><is><t>槽号</t></is></c><c r="F1" t="inlineStr"><is><t>通道</t></is></c>
                  </row>
                  <row r="7"><c r="A7" t="s"><v>0</v></c><c r="C7" t="inlineStr"><is><t>DI</t></is></c>
                    <c r="E7"><v>1</v></c><c r="F7"><v>3</v></c>
                  </row>
                </sheetData></worksheet>
                """);
        }
        stream.Position = 0;
        var row = Assert.Single(PointList.ReadWorkbook(stream));
        Assert.Equal(7, row.Number);
        Assert.Empty(PointList.Plan(Fixture(), [row]).Conflicts);
    }

    [Fact]
    public void ReportRetainsScopeInitialValuesAndEscapesMarkdown()
    {
        var model = Fixture();
        var report = ProjectReport.Create(model, ProjectUsage.Scan(model));
        Assert.Contains("5069-L330ER", report);
        Assert.Contains("37.11", report);
        Assert.Contains("MainTask", report);
        Assert.Contains("Local:2:O.Pt00.Data", report);
        Assert.Contains(@"输入 \| 传感器", report);
        Assert.Contains("SampleUDT", report);
        Assert.Contains("NeverCalled", report);
        Assert.Contains("Program:Run/Calc", report);
        Assert.Contains("Program:Spare/SpareLogic", report);
        Assert.Contains("| Controller | Limit | BOOL | Base | 1 |", report);
        Assert.DoesNotContain("Program:Spare/SpareLogic", report.Split('\n').Single(l => l.StartsWith("| Controller | Limit |")));
    }

    [Fact]
    public void ReportMissingValueSentinelDoesNotCopyOtherScopeOrInventZero()
    {
        var model = Fixture();
        var report = ProjectReport.Create(model, ProjectUsage.Scan(model));
        var local = report.Split('\n').Single(l => l.StartsWith("| Program:Spare | Limit | BOOL | Base |"));
        Assert.StartsWith("| Program:Spare | Limit | BOOL | Base |  |", local);
        Assert.DoesNotContain("Program:Run/Calc", local);
    }

    [Fact]
    public void HealthFindsAliasesToSameCoilButNotDistinctArrayElements()
    {
        var model = Fixture();
        var health = ProjectHealth.Check(model, ProjectUsage.Scan(model), 4, 100);
        var coils = health.Where(h => h.Code == "DUPLICATE_OTE").ToArray();
        Assert.Equal(new int?[] { 0, 1, 5 }, coils.Select(h => h.Index));
        Assert.All(coils, h => Assert.Equal("Main", h.Routine));
        Assert.Contains(health, h => h.Code == "UNUSED_TAG" && h.Item == "Unused");
        Assert.Contains(health, h => h.Code == "WRITE_ONLY_TAG" && h.Item == "Output" && h.Routine == "Main" && h.Index == 0);
        Assert.Contains(health, h => h.Code == "UNDESCRIBED_IO_ALIAS" && h.Item == "OutputAlias");
        Assert.Contains(health, h => h.Code == "LONG_ROUTINE" && h.Routine == "Main");
        Assert.Contains(health, h => h.Code == "UNSCHEDULED_PROGRAM" && h.Container == "Program:Spare");
        Assert.Contains(health, h => h.Code == "EMPTY_ROUTINE" && h.Routine == "Empty");
        Assert.DoesNotContain(health, h => h.Code == "EMPTY_ROUTINE" && h.Routine == "Shielded");
        Assert.Contains(health, h => h.Code == "UNCALLED_AOI" && h.Item == "NeverCalled");
        Assert.DoesNotContain(health, h => h.Code == "UNCALLED_AOI" && h.Item == "UsedAoi");
        Assert.DoesNotContain(health, h => h.Code == "READ_ONLY_TAG" && h.Item == "Limit");
    }

    [Fact]
    public void HealthSentinelNeedsTwoInstructionsEvenOnTheSameRung()
    {
        var model = Fixture();
        var rungs = model.Doc.Descendants("Rung").Take(6).ToArray();
        rungs[0].Element("Text")!.Value = "[OTE(Output),OTE(OutputAlias)];";
        rungs[1].Remove();
        rungs[5].Remove();
        model = ProjectModel.Load(model.Doc);
        Assert.Equal(2, ProjectHealth.Check(model, ProjectUsage.Scan(model), 100, 100)
            .Count(x => x.Code == "DUPLICATE_OTE" && x.Index == 0));
    }

    [Fact]
    public void ReportHandles994RungsAndThousandsOfTags()
    {
        const int rungs = 994;
        var indices = Enumerable.Range(0, rungs);
        var tags = new XElement("Tags", indices.SelectMany(i => new[]
        {
            new XElement("Tag", new XAttribute("Name", $"TestIn{i}"), new XAttribute("DataType", "BOOL")),
            new XElement("Tag", new XAttribute("Name", $"TestOut{i}"), new XAttribute("DataType", "BOOL")),
        }));
        var logic = new XElement("RLLContent", indices.Select(i =>
            new XElement("Rung", new XAttribute("Number", i), new XElement("Text", $"XIC(TestIn{i})OTE(TestOut{i});"))));
        var routine = new XElement("Routine", new XAttribute("Name", "Main"), new XAttribute("Type", "RLL"), logic);
        var program = new XElement("Program", new XAttribute("Name", "TestProgram"), new XElement("Routines", routine));
        var controller = new XElement("Controller", new XAttribute("Name", "SyntheticLarge"), tags, new XElement("Programs", program));
        var timer = Stopwatch.StartNew();
        var model = ProjectModel.Load(new XDocument(new XElement("RSLogix5000Content", controller)));
        var report = ProjectReport.Create(model, ProjectUsage.Scan(model));
        output.WriteLine($"994 rungs, 1,988 tags, {report.Length:N0} characters, {timer.Elapsed.TotalMilliseconds:F1} ms");
        Assert.Contains("994 梯级", report);
        Assert.Contains("| Controller | TestIn993 | BOOL | Base |  |  |  | Program:TestProgram/Main |", report);
        Assert.Contains("| Controller | TestOut993 | BOOL | Base |  |  |  |  | Program:TestProgram/Main |", report);
    }

    [Fact]
    public void ImportRefusesMissingActualIoMemberAndCollidingGeneratedTag()
    {
        var plan = PointList.Plan(Fixture(),
            Csv("MissingChannel,例,DO,5069-OB16,2,1,,,\nRangePoint,例,AI,,3,0,0,100,kPa\nrangePoint_eumin,例,DI,,4,0,,,\n"));
        Assert.Contains(plan.Conflicts, conflict => conflict.Row == 2 && conflict.Code == "IO_MEMBER_MISSING");
        Assert.Contains(plan.Conflicts, conflict => conflict.Row == 4 && conflict.Code == "DUPLICATE_NAME");
    }

    [Fact]
    public void ImportKeepsCsvPhysicalRowNumberAfterBlankLinesAndBeforeQuotedNewline()
    {
        var row = Assert.Single(Csv("\n\nBadPoint,\"跨\n行\",DI,,1,16,,,"));
        Assert.Equal(4, row.Number);
        Assert.Contains(PointList.Plan(Fixture(), [row]).Conflicts,
            conflict => conflict.Row == 4 && conflict.Code == "CHANNEL_OUT_OF_RANGE");
    }

    [Fact]
    public void HealthUsesGraphThresholdAndFindsFbdAndStAoiCalls()
    {
        var doc = Fixture().Doc;
        doc.Descendants("Routines").First().Add(XElement.Parse("""
            <Routine Name="Graph" Type="FBD"><FBDContent><Sheet Number="0">
              <AddOnInstruction ID="1" Name="NeverCalled" Operand="AoiInstance"/>
              <IRef ID="2" Operand="Limit"/>
            </Sheet></FBDContent></Routine>
            """), XElement.Parse("""
            <Routine Name="CallSt" Type="ST"><STContent><Line Number="10">UsedAoi(AoiInstance);</Line></STContent></Routine>
            """));
        doc.Descendants("Rung").Single(rung => (string?)rung.Attribute("Number") == "4").Remove();
        var model = ProjectModel.Load(doc);
        var findings = ProjectHealth.Check(model, ProjectUsage.Scan(model), 100, 100, maxGraphElements: 1);
        Assert.Contains(findings, finding => finding.Code == "LONG_ROUTINE" && finding.Routine == "Graph");
        Assert.DoesNotContain(findings, finding => finding.Code == "UNCALLED_AOI");
    }

    private static IReadOnlyList<PointListRow> Csv(string body) => PointList.ReadCsv(new StringReader(Headers + body));

    private static void Add(ZipArchive zip, string path, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open());
        writer.Write(text);
    }
}
