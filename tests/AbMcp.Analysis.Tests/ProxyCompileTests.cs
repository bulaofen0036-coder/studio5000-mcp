using System.Xml.Linq;
using AbMcp.Analysis;
using Xunit;

namespace AbMcp.Analysis.Tests;

public class ProxyCompileTests
{
    [Theory]
    [InlineData("1769-L33ER", true)]
    [InlineData("1769-L36ERM", true)]
    [InlineData("1769-L18ER-BB1B", true)]
    [InlineData("5069-L330ER", false)]
    [InlineData("5069-L320ERP", false)]
    [InlineData("1756-L85E", false)]
    [InlineData("", false)]
    public void Identifies_1769_noop_build_processors(string proc, bool expected)
    {
        Assert.Equal(expected, ProxyCompileHelper.IsNoOpBuildProcessor(proc));
    }

    [Fact]
    public void Builds_5069_proxy_import_doc_preserving_logic_and_stripping_1769_modules()
    {
        var src = XDocument.Parse("""
            <RSLogix5000Content SchemaRevision="1.0" SoftwareRevision="37.00" TargetName="C1769" TargetType="Controller">
              <Controller Name="C1769" ProcessorType="1769-L33ER" MajorRev="37" MinorRev="11">
                <DataTypes>
                  <DataType Name="MotorData" Family="NoFamily" Class="User">
                    <Members><Member Name="Run" DataType="BOOL" Dimension="0" Hidden="false"/></Members>
                  </DataType>
                </DataTypes>
                <Modules>
                  <Module Name="Local" CatalogNumber="1769-L33ER"/>
                  <Module Name="DI_1" CatalogNumber="1769-IQ16/A"/>
                </Modules>
                <AddOnInstructionDefinitions>
                  <AddOnInstructionDefinition Name="MyAoi" Revision="1.0"/>
                </AddOnInstructionDefinitions>
                <Tags>
                  <Tag Name="StartBtn" TagType="Base" DataType="BOOL"/>
                  <Tag Name="IoAlias" TagType="Alias" AliasFor="Local:1:I.Data.0"/>
                </Tags>
                <Programs>
                  <Program Name="MainProgram" MainRoutineName="MainRoutine">
                    <Tags/>
                    <Routines>
                      <Routine Name="MainRoutine" Type="RLL">
                        <RLLContent><Rung Number="0" Type="N"><Text><![CDATA[XIC(StartBtn)OTE(StartBtn);]]></Text></Rung></RLLContent>
                      </Routine>
                    </Routines>
                  </Program>
                </Programs>
                <Tasks>
                  <Task Name="MainTask" Type="CONTINUOUS"><ScheduledPrograms><ScheduledProgram Name="MainProgram"/></ScheduledPrograms></Task>
                </Tasks>
              </Controller>
            </RSLogix5000Content>
            """);

        var plan = ProxyCompileHelper.Build5069ProxyImportDoc(src, "Proxy5069_abc");
        Assert.Equal("1769-L33ER", plan.SourceProcessor);
        Assert.Equal("5069-L330ER", plan.ProxyProcessor);
        Assert.Equal(["DI_1 (1769-IQ16/A)"], plan.StrippedModules);

        var ctrl = plan.ProxyFragmentDoc.Root!.Element("Controller")!;
        Assert.Equal("Proxy5069_abc", (string?)ctrl.Attribute("Name"));
        Assert.Null(ctrl.Element("Modules"));
        Assert.Single(ctrl.Element("DataTypes")!.Elements("DataType"));
        Assert.Single(ctrl.Element("AddOnInstructionDefinitions")!.Elements("AddOnInstructionDefinition"));
        // 剥离了指向 Local:1:I 的别名，保留普通标签
        var tags = ctrl.Element("Tags")!.Elements("Tag").Select(t => (string?)t.Attribute("Name")).ToList();
        Assert.Equal(["StartBtn"], tags);
        Assert.Single(ctrl.Element("Programs")!.Elements("Program"));
        Assert.Single(ctrl.Element("Tasks")!.Elements("Task"));
    }
}
