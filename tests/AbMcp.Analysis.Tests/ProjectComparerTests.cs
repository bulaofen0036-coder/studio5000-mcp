using System.Xml.Linq;
using AbMcp.Analysis;
using Xunit;

namespace AbMcp.Analysis.Tests;

public class ProjectComparerTests
{
    static XDocument SampleDoc() => XDocument.Parse("""
        <RSLogix5000Content SchemaRevision="1.0" SoftwareRevision="37.00" TargetName="Demo" TargetType="Controller" ExportDate="Mon Dec 07 10:00:00 2026">
          <Controller Name="Demo" ProcessorType="5069-L330ER" MajorRev="37" MinorRev="11"
                      ProjectCreationDate="Mon Dec 07 09:00:00 2026"
                      LastModifiedDate="Mon Dec 07 09:30:00 2026"
                      DataExchangeId="{11111111-1111-1111-1111-111111111111}"
                      CurrentProjectLanguage="en-US" DefaultProjectLanguage="en-US">
            <Description>
              <LocalizedDescription Lang="en-US"><![CDATA[Controller EN]]></LocalizedDescription>
              <LocalizedDescription Lang="zh-CN"><![CDATA[控制器中文]]></LocalizedDescription>
            </Description>
            <DataTypes>
              <DataType Name="MyUdt" Family="NoFamily" Class="User">
                <Description><![CDATA[UDT desc]]></Description>
                <Members>
                  <Member Name="Val" DataType="DINT" Dimension="0" Hidden="false" ExternalAccess="Read/Write">
                    <Description><![CDATA[Val desc]]></Description>
                  </Member>
                </Members>
              </DataType>
            </DataTypes>
            <AddOnInstructionDefinitions>
              <AddOnInstructionDefinition Name="ScaleAoi" Revision="1.0" Vendor="Acme"
                  CreatedDate="2026-12-07T09:00:00Z" CreatedBy="Alice"
                  EditedDate="2026-12-07T09:10:00Z" EditedBy="Alice"
                  SoftwareRevision="v37.00" ExecutePrescan="false" ExecutePostscan="false" ExecuteEnableInFalse="false">
                <Description><![CDATA[Scale AOI]]></Description>
                <Parameters>
                  <Parameter Name="InVal" TagType="Base" DataType="REAL" Usage="Input" Radix="Float" Required="true" Visible="true" ExternalAccess="Read/Write">
                    <Description><![CDATA[Input value]]></Description>
                    <DefaultData Format="Decorated"><DataValue DataType="REAL" Radix="Float" Value="1.0"/></DefaultData>
                  </Parameter>
                  <Parameter Name="OutVal" TagType="Base" DataType="REAL" Usage="Output" Radix="Float" Required="true" Visible="true" ExternalAccess="Read Only"/>
                </Parameters>
                <LocalTags>
                  <LocalTag Name="Gain" DataType="REAL" Radix="Float" ExternalAccess="None">
                    <Description><![CDATA[Local gain]]></Description>
                    <DefaultData Format="Decorated"><DataValue DataType="REAL" Radix="Float" Value="2.0"/></DefaultData>
                  </LocalTag>
                </LocalTags>
                <Routines>
                  <Routine Name="Logic" Type="ST">
                    <STContent>
                      <Line Number="0"><![CDATA[OutVal := InVal * Gain;]]></Line>
                    </STContent>
                  </Routine>
                </Routines>
              </AddOnInstructionDefinition>
            </AddOnInstructionDefinitions>
            <Tags>
              <Tag Name="RunCmd" TagType="Base" DataType="DINT" Radix="Decimal" ExternalAccess="Read/Write">
                <Description>
                  <LocalizedDescription Lang="en-US"><![CDATA[Run command]]></LocalizedDescription>
                  <LocalizedDescription Lang="zh-CN"><![CDATA[运行命令]]></LocalizedDescription>
                </Description>
                <Comments>
                  <Comment Operand=".0">
                    <LocalizedComment Lang="en-US"><![CDATA[Bit 0 start]]></LocalizedComment>
                    <LocalizedComment Lang="zh-CN"><![CDATA[位0启动]]></LocalizedComment>
                  </Comment>
                </Comments>
                <Data Format="Decorated"><DataValue DataType="DINT" Radix="Decimal" Value="0"/></Data>
              </Tag>
            </Tags>
            <Programs>
              <Program Name="MainProgram" MainRoutineName="MainRoutine">
                <Tags/>
                <Routines>
                  <Routine Name="MainRoutine" Type="RLL">
                    <Description><![CDATA[Main RLL]]></Description>
                    <RLLContent>
                      <Rung Number="0" Type="N">
                        <Comment>
                          <LocalizedComment Lang="en-US"><![CDATA[Rung 0 EN]]></LocalizedComment>
                          <LocalizedComment Lang="zh-CN"><![CDATA[梯级0中文]]></LocalizedComment>
                        </Comment>
                        <Text><![CDATA[XIC(RunCmd.0)OTE(RunCmd.1);]]></Text>
                      </Rung>
                    </RLLContent>
                  </Routine>
                  <Routine Name="FbdRoutine" Type="FBD">
                    <FBDContent>
                      <Sheet Number="1">
                        <Description><![CDATA[Sheet 1]]></Description>
                        <IRef ID="0" X="100" Y="100" Operand="RunCmd"/>
                        <Block Type="ADD" ID="1" X="240" Y="100" Operand="AddBlk" VisiblePins="SourceA SourceB Dest"/>
                        <ORef ID="2" X="420" Y="100" Operand="RunCmd"/>
                        <Wire FromID="0" ToID="1" ToParam="SourceA"/>
                        <Wire FromID="1" FromParam="Dest" ToID="2"/>
                      </Sheet>
                    </FBDContent>
                  </Routine>
                  <Routine Name="SfcRoutine" Type="SFC">
                    <SFCContent>
                      <Step ID="0" X="100" Y="100" Name="S0" Operand="Step0" InitialStep="true">
                        <Action ID="1" Name="A0" Qualifier="N" Operand="Act0">
                          <Body>
                            <STContent><Line Number="0"><![CDATA[RunCmd := 1;]]></Line></STContent>
                          </Body>
                        </Action>
                      </Step>
                      <Transition ID="2" X="100" Y="220" Name="T0" Operand="Tran0">
                        <Condition>
                          <STContent><Line Number="0"><![CDATA[RunCmd.0;]]></Line></STContent>
                        </Condition>
                      </Transition>
                      <DirectedLink FromID="0" ToID="2"/>
                    </SFCContent>
                  </Routine>
                </Routines>
              </Program>
            </Programs>
            <Tasks/>
            <Modules/>
          </Controller>
        </RSLogix5000Content>
        """);

    [Fact]
    public void Identical_projects_have_zero_diffs()
    {
        var r = ProjectComparer.Compare(ProjectModel.Load(SampleDoc()), ProjectModel.Load(SampleDoc()));
        Assert.True(r.Same);
        Assert.Equal(0, r.TotalDiffs);
    }

    [Fact]
    public void Metadata_is_ignored_by_default_and_reported_when_enabled()
    {
        var left = SampleDoc();
        var right = SampleDoc();
        right.Root!.SetAttributeValue("ExportDate", "Tue Dec 08 12:00:00 2026");
        var rc = right.Root.Element("Controller")!;
        rc.SetAttributeValue("LastModifiedDate", "Tue Dec 08 11:00:00 2026");
        rc.SetAttributeValue("DataExchangeId", "{22222222-2222-2222-2222-222222222222}");
        var aoi = rc.Element("AddOnInstructionDefinitions")!.Element("AddOnInstructionDefinition")!;
        aoi.SetAttributeValue("EditedBy", "Bob");
        aoi.SetAttributeValue("EditedDate", "2026-12-08T11:00:00Z");

        var ignored = ProjectComparer.Compare(ProjectModel.Load(left), ProjectModel.Load(right), includeMetadata: false);
        Assert.True(ignored.Same);

        var included = ProjectComparer.Compare(ProjectModel.Load(left), ProjectModel.Load(right), includeMetadata: true);
        Assert.False(included.Same);
        Assert.Contains(included.Diffs, d => d.Category == "metadata" && d.Target == "Root/Metadata/ExportDate");
        Assert.Contains(included.Diffs, d => d.Category == "metadata" && d.Target == "Controller/Metadata/LastModifiedDate");
        Assert.Contains(included.Diffs, d => d.Category == "metadata" && d.Target == "Controller/Metadata/DataExchangeId");
        Assert.Contains(included.Diffs, d => d.Category == "metadata" && d.Target == "AOI:ScaleAoi/Metadata/EditedBy");
        Assert.Contains(included.Diffs, d => d.Category == "metadata" && d.Target == "AOI:ScaleAoi/Metadata/EditedDate");
    }

    [Fact]
    public void Detects_aoi_internal_parameter_local_tag_and_routine_changes()
    {
        var left = SampleDoc();
        var right = SampleDoc();
        var aoi = right.Root!.Element("Controller")!.Element("AddOnInstructionDefinitions")!.Element("AddOnInstructionDefinition")!;
        // 改参数默认值
        aoi.Element("Parameters")!.Elements("Parameter").First(p => (string?)p.Attribute("Name") == "InVal")
            .Element("DefaultData")!.Element("DataValue")!.SetAttributeValue("Value", "5.0");
        // 改本地标签默认值
        aoi.Element("LocalTags")!.Element("LocalTag")!
            .Element("DefaultData")!.Element("DataValue")!.SetAttributeValue("Value", "9.0");
        // 改内部 ST 逻辑
        aoi.Element("Routines")!.Element("Routine")!.Element("STContent")!.Element("Line")!.Value = "OutVal := InVal * Gain + 1.0;";

        var r = ProjectComparer.Compare(ProjectModel.Load(left), ProjectModel.Load(right));
        Assert.False(r.Same);
        Assert.Contains(r.Diffs, d => d.Category == "aoiParameter" && d.Target == "AOI:ScaleAoi/Parameter/InVal/DefaultData");
        Assert.Contains(r.Diffs, d => d.Category == "aoiLocalTag" && d.Target == "AOI:ScaleAoi/LocalTag/Gain/DefaultData");
        Assert.Contains(r.Diffs, d => d.Category == "stLine" && d.Target == "AOI:ScaleAoi/Routine/Logic:0");
    }

    [Fact]
    public void Detects_fbd_block_and_wire_changes()
    {
        var left = SampleDoc();
        var right = SampleDoc();
        var sheet = right.Root!.Element("Controller")!.Descendants("Routine")
            .First(r => (string?)r.Attribute("Name") == "FbdRoutine")
            .Element("FBDContent")!.Element("Sheet")!;
        sheet.Element("Block")!.SetAttributeValue("Operand", "AddBlk2");
        sheet.Elements("Wire").First().SetAttributeValue("ToParam", "SourceB");

        var r = ProjectComparer.Compare(ProjectModel.Load(left), ProjectModel.Load(right));
        Assert.False(r.Same);
        Assert.Contains(r.Diffs, d => d.Category == "fbdElement" && d.Target == "MainProgram/FbdRoutine/Sheet[1]/Block[1]");
        Assert.Contains(r.Diffs, d => d.Category == "fbdWire" && d.Kind == "removed" && d.Target == "MainProgram/FbdRoutine/Sheet[1]/Wire[0->1.SourceA]");
        Assert.Contains(r.Diffs, d => d.Category == "fbdWire" && d.Kind == "added" && d.Target == "MainProgram/FbdRoutine/Sheet[1]/Wire[0->1.SourceB]");
    }

    [Fact]
    public void Detects_sfc_action_transition_and_link_changes()
    {
        var left = SampleDoc();
        var right = SampleDoc();
        var sfc = right.Root!.Element("Controller")!.Descendants("Routine")
            .First(r => (string?)r.Attribute("Name") == "SfcRoutine")
            .Element("SFCContent")!;
        sfc.Element("Step")!.Element("Action")!.Element("Body")!.Element("STContent")!.Element("Line")!.Value = "RunCmd := 2;";
        sfc.Element("Transition")!.Element("Condition")!.Element("STContent")!.Element("Line")!.Value = "RunCmd.1;";
        sfc.Element("DirectedLink")!.SetAttributeValue("ToID", "9");

        var r = ProjectComparer.Compare(ProjectModel.Load(left), ProjectModel.Load(right));
        Assert.False(r.Same);
        Assert.Contains(r.Diffs, d => d.Category == "sfcStLine" && d.Target == "MainProgram/SfcRoutine/Step[0:S0]/Action[1:A0]/Body:0");
        Assert.Contains(r.Diffs, d => d.Category == "sfcStLine" && d.Target == "MainProgram/SfcRoutine/Transition[2:T0]/Condition:0");
        Assert.Contains(r.Diffs, d => d.Category == "sfcLink" && d.Kind == "removed" && d.Target == "MainProgram/SfcRoutine/DirectedLink[0->2]");
        Assert.Contains(r.Diffs, d => d.Category == "sfcLink" && d.Kind == "added" && d.Target == "MainProgram/SfcRoutine/DirectedLink[0->9]");
    }

    [Fact]
    public void Detects_localized_descriptions_tag_comments_and_rung_comments()
    {
        var left = SampleDoc();
        var right = SampleDoc();
        var rc = right.Root!.Element("Controller")!;
        // 改控制器中文描述
        rc.Element("Description")!.Elements("LocalizedDescription").First(e => (string?)e.Attribute("Lang") == "zh-CN").Value = "控制器中文已改";
        // 改标签位注释中文
        rc.Element("Tags")!.Element("Tag")!.Element("Comments")!.Element("Comment")!
            .Elements("LocalizedComment").First(e => (string?)e.Attribute("Lang") == "zh-CN").Value = "位0启动已改";
        // 改梯级中文注释
        rc.Descendants("Rung").First().Element("Comment")!
            .Elements("LocalizedComment").First(e => (string?)e.Attribute("Lang") == "zh-CN").Value = "梯级0中文已改";
        // 改 UDT 成员描述
        rc.Element("DataTypes")!.Element("DataType")!.Element("Members")!.Element("Member")!.Element("Description")!.Value = "Val desc changed";

        var r = ProjectComparer.Compare(ProjectModel.Load(left), ProjectModel.Load(right));
        Assert.False(r.Same);
        Assert.Contains(r.Diffs, d => d.Category == "doc" && d.Target == "Controller/Description");
        Assert.Contains(r.Diffs, d => d.Category == "doc" && d.Target == "Controller/RunCmd/Comment[.0]");
        Assert.Contains(r.Diffs, d => d.Category == "doc" && d.Target == "MainProgram/MainRoutine[0]/Comment");
        Assert.Contains(r.Diffs, d => d.Category == "doc" && d.Target == "DataType:MyUdt.Val/Description");
    }
}
