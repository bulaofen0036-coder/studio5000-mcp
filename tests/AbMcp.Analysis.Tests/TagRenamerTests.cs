using System.Xml.Linq;
using AbMcp.Analysis;
using Xunit;

namespace AbMcp.Analysis.Tests;

public class TagRenamerTests
{
    static XDocument SampleDoc() => XDocument.Parse("""
        <RSLogix5000Content SchemaRevision="1.0" SoftwareRevision="37.00" TargetName="Demo" TargetType="Controller">
          <Controller Name="Demo" ProcessorType="5069-L330ER" MajorRev="37" MinorRev="11">
            <DataTypes>
              <DataType Name="InnerUdt" Family="NoFamily" Class="User">
                <Members>
                  <Member Name="Member" DataType="DINT" Dimension="0" Hidden="false"/>
                  <Member Name="Arr" DataType="DINT" Dimension="0" Hidden="false"/>
                </Members>
              </DataType>
              <DataType Name="OuterUdt" Family="NoFamily" Class="User">
                <Members>
                  <Member Name="Sub" DataType="InnerUdt" Dimension="4" Hidden="false"/>
                </Members>
              </DataType>
            </DataTypes>
            <AddOnInstructionDefinitions/>
            <Tags>
              <Tag Name="Arr" TagType="Base" DataType="OuterUdt" Dimensions="10"/>
              <Tag Name="Idx" TagType="Base" DataType="DINT"/>
              <Tag Name="OutVal" TagType="Base" DataType="DINT"/>
              <Tag Name="AliasArr" TagType="Alias" AliasFor="Arr[0].Sub[1].Member"/>
            </Tags>
            <Programs>
              <Program Name="MainProgram" MainRoutineName="MainRll">
                <Tags>
                  <Tag Name="LocalIdx" TagType="Base" DataType="DINT"/>
                </Tags>
                <Routines>
                  <Routine Name="MainRll" Type="RLL">
                    <RLLContent>
                      <Rung Number="0" Type="N">
                        <Text><![CDATA[MOVE(Arr[Idx].Sub[LocalIdx].Member,OutVal);]]></Text>
                      </Rung>
                      <Rung Number="1" Type="N">
                        <Text><![CDATA[ADD(Arr[Idx + 1].Sub[0].Arr,Idx,OutVal);]]></Text>
                      </Rung>
                    </RLLContent>
                  </Routine>
                  <Routine Name="MainSt" Type="ST">
                    <STContent>
                      <Line Number="0"><![CDATA[// Arr[Idx].Sub[0].Member comment should stay]]></Line>
                      <Line Number="1"><![CDATA[OutVal := Arr[Idx].Sub[LocalIdx].Member + Arr[Idx].Sub[0].Arr;]]></Line>
                      <Line Number="2"><![CDATA[Idx := Idx + 1;]]></Line>
                    </STContent>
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
    public void Renames_deep_array_struct_paths_and_preserves_member_names_and_comments()
    {
        var model = ProjectModel.Load(SampleDoc());
        var plan = TagRenamer.BuildPlan(model, "Arr", "ArrNew");

        var rll = plan.Routines.Single(r => r.Routine == "MainRll");
        Assert.Equal("MOVE(ArrNew[Idx].Sub[LocalIdx].Member,OutVal);", rll.UpdatedRungTexts![0]);
        // .Arr 成员名不能被误改
        Assert.Equal("ADD(ArrNew[Idx + 1].Sub[0].Arr,Idx,OutVal);", rll.UpdatedRungTexts![1]);

        var st = plan.Routines.Single(r => r.Routine == "MainSt");
        // 注释不动
        Assert.Equal("// Arr[Idx].Sub[0].Member comment should stay", st.UpdatedStLines![0]);
        // 基标签改，成员 .Arr 不动
        Assert.Equal("OutVal := ArrNew[Idx].Sub[LocalIdx].Member + ArrNew[Idx].Sub[0].Arr;", st.UpdatedStLines![1]);

        // 指向深层路径的别名同步更新
        var alias = Assert.Single(plan.Aliases);
        Assert.Equal("ArrNew[0].Sub[1].Member", alias.NewAlias);
    }

    [Fact]
    public void Renames_dynamic_index_tag_inside_nested_brackets()
    {
        var model = ProjectModel.Load(SampleDoc());
        var plan = TagRenamer.BuildPlan(model, "Idx", "RowIdx");

        var rll = plan.Routines.Single(r => r.Routine == "MainRll");
        Assert.Equal("MOVE(Arr[RowIdx].Sub[LocalIdx].Member,OutVal);", rll.UpdatedRungTexts![0]);
        Assert.Equal("ADD(Arr[RowIdx + 1].Sub[0].Arr,RowIdx,OutVal);", rll.UpdatedRungTexts![1]);

        var st = plan.Routines.Single(r => r.Routine == "MainSt");
        Assert.Equal("// Arr[Idx].Sub[0].Member comment should stay", st.UpdatedStLines![0]);
        Assert.Equal("OutVal := Arr[RowIdx].Sub[LocalIdx].Member + Arr[RowIdx].Sub[0].Arr;", st.UpdatedStLines![1]);
        Assert.Equal("RowIdx := RowIdx + 1;", st.UpdatedStLines![2]);
    }

    [Theory]
    [InlineData("UpdateStRoutine")]
    [InlineData("UpdateAlias")]
    [InlineData("DeleteTag")]
    public async Task Mid_flight_failure_rolls_back_to_exact_original_l5x(string failStep)
    {
        var originalDoc = SampleDoc();
        var originalModel = ProjectModel.Load(new XDocument(originalDoc));
        var plan = TagRenamer.BuildPlan(originalModel, "Arr", "ArrNew");
        var backend = new InMemoryRenameBackend(new XDocument(originalDoc), failStep);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TagRenamer.ExecuteTransactionalAsync(originalModel, plan, backend));
        Assert.Contains("自动回滚", ex.Message);

        // 回滚后整工程 L5X 与改名前完全相等
        var cmp = ProjectComparer.Compare(ProjectModel.Load(originalDoc), ProjectModel.Load(backend.CurrentDoc), includeMetadata: true);
        Assert.True(cmp.Same, $"回滚后仍有差异：{string.Join(", ", cmp.Diffs.Select(d => d.Target))}");
        Assert.Equal(originalDoc.ToString(SaveOptions.DisableFormatting), backend.CurrentDoc.ToString(SaveOptions.DisableFormatting));
    }

    [Fact]
    public async Task Compensation_failure_falls_back_to_full_snapshot_reload()
    {
        var originalDoc = SampleDoc();
        var originalModel = ProjectModel.Load(new XDocument(originalDoc));
        var plan = TagRenamer.BuildPlan(originalModel, "Arr", "ArrNew");
        var backend = new InMemoryRenameBackend(new XDocument(originalDoc), failOn: "UpdateAlias", failOnCompensation: true);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TagRenamer.ExecuteTransactionalAsync(originalModel, plan, backend));
        Assert.Contains("整工程快照自动回滚", ex.Message);
        Assert.True(backend.ReloadedFromSnapshot);
        Assert.Equal(originalDoc.ToString(SaveOptions.DisableFormatting), backend.CurrentDoc.ToString(SaveOptions.DisableFormatting));
    }

    sealed class InMemoryRenameBackend(XDocument doc, string failOn, bool failOnCompensation = false) : ITagRenameBackend
    {
        public XDocument CurrentDoc { get; private set; } = doc;
        public bool ReloadedFromSnapshot { get; private set; }
        readonly Dictionary<string, string> _snapshots = new();
        bool _inFailure;

        XElement TagsParent(string? program) => program is null
            ? CurrentDoc.Root!.Element("Controller")!.Element("Tags")!
            : CurrentDoc.Root!.Element("Controller")!.Element("Programs")!.Elements("Program")
                .First(p => ProjectModel.Cmp.Equals((string?)p.Attribute("Name"), program)).Element("Tags")!;

        XElement FindRoutine(string program, string routine) =>
            CurrentDoc.Root!.Element("Controller")!.Element("Programs")!.Elements("Program")
                .First(p => ProjectModel.Cmp.Equals((string?)p.Attribute("Name"), program))
                .Element("Routines")!.Elements("Routine")
                .First(r => ProjectModel.Cmp.Equals((string?)r.Attribute("Name"), routine));

        public Task<string> CaptureFullSnapshotAsync()
        {
            var key = "mem://" + Guid.NewGuid().ToString("N");
            _snapshots[key] = CurrentDoc.ToString(SaveOptions.DisableFormatting);
            return Task.FromResult(key);
        }

        public Task<string> ExportTagAsync(string tagName, string? program)
        {
            var tag = TagsParent(program).Elements("Tag").First(t => ProjectModel.Cmp.Equals((string?)t.Attribute("Name"), tagName));
            var wrap = new XDocument(new XElement("RSLogix5000Content", new XAttribute("TargetName", tagName),
                new XElement("Controller", new XElement("Tags", new XElement(tag)))));
            return Task.FromResult(wrap.ToString(SaveOptions.DisableFormatting));
        }

        public Task ImportTagXmlAsync(string xml)
        {
            var d = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
            var tag = d.Descendants("Tag").First();
            var name = (string)tag.Attribute("Name")!;
            var parent = TagsParent(null);
            var existing = parent.Elements("Tag").FirstOrDefault(t => ProjectModel.Cmp.Equals((string?)t.Attribute("Name"), name));
            if (existing is not null) existing.ReplaceWith(new XElement(tag));
            else parent.Add(new XElement(tag));
            return Task.CompletedTask;
        }

        public Task<string> ExportRoutineAsync(string program, string routine)
        {
            var r = FindRoutine(program, routine);
            var wrap = new XDocument(new XElement("RSLogix5000Content",
                new XElement("Controller", new XElement("Programs",
                    new XElement("Program", new XAttribute("Name", program),
                        new XElement("Routines", new XElement(r)))))));
            return Task.FromResult(wrap.ToString(SaveOptions.DisableFormatting));
        }

        public Task UpdateRllRoutineAsync(string program, string routine, string? description, IReadOnlyList<(string Text, string? Comment)> rungs)
        {
            var r = FindRoutine(program, routine);
            var rll = r.Element("RLLContent")!;
            var els = rll.Elements("Rung").ToList();
            for (int i = 0; i < rungs.Count; i++)
                els[i].Element("Text")!.ReplaceNodes(new XCData(rungs[i].Text));
            return Task.CompletedTask;
        }

        public Task UpdateStRoutineAsync(string program, string routine, string? description, IReadOnlyList<string> lines)
        {
            if (failOn == "UpdateStRoutine") { _inFailure = true; throw new IOException("模拟 SDK 写入 ST 例程失败"); }
            var r = FindRoutine(program, routine);
            var st = r.Element("STContent")!;
            var els = st.Elements("Line").ToList();
            for (int i = 0; i < lines.Count; i++)
                els[i].ReplaceNodes(new XCData(lines[i]));
            return Task.CompletedTask;
        }

        public Task UpdateGraphRoutineAsync(string program, string routine, string routineType, XElement updatedContent) => Task.CompletedTask;

        public Task ImportRoutineXmlAsync(string xml)
        {
            if (_inFailure && failOnCompensation) throw new IOException("模拟原地补偿导入失败");
            var d = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
            var prog = (string)d.Descendants("Program").First().Attribute("Name")!;
            var r = d.Descendants("Routine").First();
            var name = (string)r.Attribute("Name")!;
            FindRoutine(prog, name).ReplaceWith(new XElement(r));
            return Task.CompletedTask;
        }

        public Task UpdateAliasAsync(string aliasName, string? program, string newAliasFor)
        {
            if (!_inFailure && failOn == "UpdateAlias") { _inFailure = true; throw new IOException("模拟 SDK 更新别名失败"); }
            var tag = TagsParent(program).Elements("Tag").First(t => ProjectModel.Cmp.Equals((string?)t.Attribute("Name"), aliasName));
            tag.SetAttributeValue("AliasFor", newAliasFor);
            return Task.CompletedTask;
        }

        public Task DeleteTagAsync(string tagName, string? program)
        {
            if (!_inFailure && failOn == "DeleteTag") { _inFailure = true; throw new IOException("模拟 SDK 删除旧标签失败"); }
            TagsParent(program).Elements("Tag").FirstOrDefault(t => ProjectModel.Cmp.Equals((string?)t.Attribute("Name"), tagName))?.Remove();
            return Task.CompletedTask;
        }

        public Task ReloadSnapshotAsync(string snapshotPath)
        {
            ReloadedFromSnapshot = true;
            CurrentDoc = XDocument.Parse(_snapshots[snapshotPath], LoadOptions.PreserveWhitespace);
            return Task.CompletedTask;
        }
    }
}
