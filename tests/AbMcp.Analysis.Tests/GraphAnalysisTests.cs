using System.Xml.Linq;
using AbMcp.Analysis;
using Xunit;

namespace AbMcp.Analysis.Tests;

public sealed class GraphAnalysisTests
{
    [Fact]
    public void GraphReferencesUseTheirProgramScopeAndReportTheElement()
    {
        var project = Model();
        var controller = CrossReference.FindTagUsages(project, "Shared");
        Assert.Collection(controller,
            use =>
            {
                Assert.Equal("FBD", use.RoutineType);
                Assert.Equal(7, use.Index);
                Assert.Equal(2, use.Sheet);
                Assert.Equal("read", use.Access);
            },
            use =>
            {
                Assert.Equal("SFC", use.RoutineType);
                Assert.Equal(4, use.Index);
                Assert.Equal(3, use.EmbeddedLine);
                Assert.Equal("read", use.Access);
            });
        Assert.Equal("write", Assert.Single(CrossReference.FindTagUsages(project, "Shared", "Shadow")).Access);
        Assert.Equal("write", Assert.Single(CrossReference.FindTagUsages(project, "Result")).Access);
        Assert.Equal("read", Assert.Single(CrossReference.FindTagUsages(project, "Offset")).Access);
    }

    [Fact]
    public void CheckerFlagsMissingGraphTagsAndEmbeddedStSyntax()
    {
        var report = StaticChecker.Check(Model());
        Assert.Equal(3, report.RoutinesChecked);
        Assert.Empty(report.Skipped);
        Assert.Contains(report.Diagnostics, d => d is
            { Code: "UNDEFINED_TAG", RoutineType: "FBD", ElementId: 8, Sheet: 2, Operand: "MissingDest" });
        Assert.Contains(report.Diagnostics, d => d is
            { Code: "UNDEFINED_TAG", RoutineType: "SFC", ElementId: 5, Line: 2, Operand: "MissingCondition" });
        Assert.Contains(report.Diagnostics, d => d is { Code: "ST_SYNTAX", RoutineType: "SFC", ElementId: 5 });
        Assert.DoesNotContain(report.Diagnostics, d => d.Operand == "InComment");
    }

    [Fact]
    public void SfcBindsBareBooleanWordsAsNames()
    {
        var source = Model().Doc;
        source.Descendants("Line").Last().Value = "TRUE AND FALSE";
        source.Root!.Element("Controller")!.Element("Tags")!.Add(
            new XElement("Tag", new XAttribute("Name", "TRUE"), new XAttribute("DataType", "BOOL")));
        var project = ProjectModel.Load(source);
        Assert.Equal("read", Assert.Single(CrossReference.FindTagUsages(project, "TRUE")).Access);
        Assert.Contains(StaticChecker.Check(project).Diagnostics,
            d => d is { Code: "UNDEFINED_TAG", RoutineType: "SFC", Operand: "FALSE" });
    }

    [Fact]
    public void GraphRenameUsesExactLocationsWithoutChangingTheSource()
    {
        var source = Model().Doc;
        var line = source.Descendants("Line").First();
        line.ReplaceNodes(new XCData("Result := Shared + Shared + InputArray[Shared]; // Shared"));
        line.AddAfterSelf(new XElement("Line", new XAttribute("Number", 4),
            new XCData("(* Shared")), new XElement("Line", new XAttribute("Number", 5),
            new XCData("Shared *) Result := 'Shared';")));
        var project = ProjectModel.Load(source);

        var fbd = Assert.IsType<GraphTagRename>(CrossReference.PlanGraphTagRename(project, "Graphs", "F", "Controller", "Shared", "Renamed"));
        Assert.Equal(new GraphTagEdit(7, 2, null, "IRef", "Shared", "Renamed"), Assert.Single(fbd.Edits));
        Assert.Equal("Shared", (string?)source.Descendants("IRef").First().Attribute("Operand"));
        Assert.Null(CrossReference.PlanGraphTagRename(project, "Shadow", "F", "Controller", "Shared", "Renamed"));

        var sfc = Assert.IsType<GraphTagRename>(CrossReference.PlanGraphTagRename(project, "Graphs", "S", "Controller", "Shared", "Renamed"));
        Assert.Equal("Result := Renamed + Renamed + InputArray[Renamed]; // Shared", Assert.Single(sfc.Edits).After);
        Assert.Equal("Shared *) Result := 'Shared';", sfc.Content.Descendants("Line").ElementAt(2).Value);
        Assert.IsType<XCData>(sfc.Content.Descendants("Line").First().FirstNode);
        Assert.Equal("Result := Shared + Shared + InputArray[Shared]; // Shared", line.Value);
    }

    [Fact]
    public void GraphRenamePreservesQualificationAndRefusesControllerTagCapture()
    {
        var source = Model().Doc;
        source.Descendants("IRef").First().SetAttributeValue("Operand", "Program:Shadow.Shared + Shared");
        var graphs = source.Descendants("Program").First();
        graphs.AddFirst(new XElement("Tags", new XElement("Tag", new XAttribute("Name", "Renamed"), new XAttribute("DataType", "DINT"))));
        var project = ProjectModel.Load(source);

        var plan = Assert.IsType<GraphTagRename>(CrossReference.PlanGraphTagRename(project, "Graphs", "F", "Program:Shadow", "Shared", "Renamed"));
        Assert.Equal("Program:Shadow.Renamed + Shared", Assert.Single(plan.Edits).After);
        Assert.Throws<ArgumentException>(() => CrossReference.PlanGraphTagRename(project, "Graphs", "F", "Controller", "Shared", "Renamed"));
    }

    private static ProjectModel Model() => ProjectModel.Load(XDocument.Parse("""
        <RSLogix5000Content SoftwareRevision="37.00" TargetType="Controller"><Controller Name="B4">
          <Tags>
            <Tag Name="Shared" DataType="DINT"/><Tag Name="Offset" DataType="DINT"/>
            <Tag Name="InputArray" DataType="DINT" Dimensions="8"/><Tag Name="Result" DataType="DINT"/>
            <Tag Name="Action1" DataType="SFC_ACTION"/><Tag Name="Step1" DataType="SFC_STEP"/>
            <Tag Name="Go" DataType="BOOL"/>
          </Tags>
          <Programs>
            <Program Name="Graphs"><Routines>
              <Routine Name="F" Type="FBD"><FBDContent><Sheet Number="2">
                <IRef ID="7" Operand="Shared"/><IRef ID="9" Operand="InputArray[Offset]"/>
                <ORef ID="8" Operand="MissingDest"/>
              </Sheet></FBDContent></Routine>
              <Routine Name="S" Type="SFC"><SFCContent>
                <Step ID="1" Operand="Step1" InitialStep="true">
                  <Action ID="4" Operand="Action1"><Body><STContent>
                    <Line Number="3"><![CDATA[Result := Shared; // InComment]]></Line>
                  </STContent></Body></Action>
                </Step>
                <Transition ID="5" Operand="Go"><Condition><STContent>
                  <Line Number="2"><![CDATA[(MissingCondition > 0]]></Line>
                </STContent></Condition></Transition>
              </SFCContent></Routine>
            </Routines></Program>
            <Program Name="Shadow"><Tags><Tag Name="Shared" DataType="DINT"/></Tags><Routines>
              <Routine Name="F" Type="FBD"><FBDContent><Sheet Number="1">
                <ORef ID="0" Operand="Shared"/>
              </Sheet></FBDContent></Routine>
            </Routines></Program>
          </Programs>
        </Controller></RSLogix5000Content>
        """));
}
