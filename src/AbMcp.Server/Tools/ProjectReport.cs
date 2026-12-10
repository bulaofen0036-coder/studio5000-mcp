using System.Text;
using System.Xml.Linq;
using AbMcp.Analysis;

namespace AbMcp.Server.Tools;

internal static class ProjectReport
{
    public static string Create(ProjectModel model, ProjectUsage usage)
    {
        var text = new StringBuilder();
        var controller = model.Doc.Root!.Element("Controller")!;
        var firmware = string.Join(".", new[] { (string?)controller.Attribute("MajorRev"), (string?)controller.Attribute("MinorRev") }
            .Where(version => !string.IsNullOrWhiteSpace(version)));
        var tags = ProjectUsage.Tags(model).ToList();
        text.AppendLine("# Logix 工程报告").AppendLine();
        Table("控制器", "名称", "型号", "固件", "软件版本");
        Row(model.ControllerName, model.ProcessorType, firmware, model.SoftwareRevision);

        Table("任务与调度", "任务", "类型", "周期 (ms)", "优先级", "看门狗 (ms)", "排程顺序", "状态");
        foreach (var task in model.Tasks)
            Row(task.Name, task.Type, task.Rate, task.Priority, task.Watchdog, string.Join(" → ", task.ScheduledPrograms),
                task.InhibitTask ? "禁止" : null);

        Table("程序与例程", "任务", "父程序", "程序", "入口", "例程", "语言", "规模", "描述");
        var tasksByProgram = model.Tasks.SelectMany(task => task.ScheduledPrograms.Select(program => (program, task.Name)))
            .ToLookup(item => item.program, item => item.Name, ProjectModel.Cmp);
        foreach (var program in model.Programs)
        {
            var scheduled = string.Join(", ", tasksByProgram[program.Name]);
            Row(scheduled, program.Parent, program.Name, program.UseAsFolder ? "程序文件夹" : program.Disabled ? "禁止" : null,
                null, null, null, program.Description);
            foreach (var routine in program.Routines)
            {
                var entry = ProjectModel.Cmp.Equals(routine.Name, program.MainRoutine) ? "主例程"
                    : ProjectModel.Cmp.Equals(routine.Name, program.FaultRoutine) ? "故障例程" : null;
                var size = routine.Protected ? "保护" : routine.Type switch
                {
                    "RLL" => $"{routine.Rungs.Count} 梯级",
                    "ST" => $"{routine.Lines.Count} 行",
                    _ => null,
                };
                Row(scheduled, program.Parent, program.Name, entry, routine.Name, routine.Type, size, routine.Description);
            }
        }

        Table("I/O 模块", "名称", "型号", "父模块", "槽号或地址", "版本", "标签前缀", "标签后缀", "状态");
        foreach (var module in model.Modules)
            Row(module.Name, module.CatalogNumber, module.ParentModule, module.Address,
                string.Join(".", new[] { (string?)module.Element.Attribute("Major"), (string?)module.Element.Attribute("Minor") }
                    .Where(version => !string.IsNullOrWhiteSpace(version))),
                IoTools.ComputeModuleTagPrefix(model, module), string.Join(", ", module.ConnectionTagSuffixes), module.Inhibited ? "禁止" : null);

        Table("I/O 点位映射", "作用域", "别名", "最终地址", "描述");
        foreach (var tag in tags)
            if (usage.IoTarget(tag) is { } address)
                Row(tag.Scope, tag.Name, address, tag.Description);

        var tagElements = controller.Elements("Tags").Elements("Tag").Select(tag => (Scope: "Controller", Tag: tag))
            .Concat(controller.Elements("Programs").Elements("Program")
                .SelectMany(program => program.Elements("Tags").Elements("Tag")
                    .Select(tag => (Scope: "Program:" + (string?)program.Attribute("Name"), Tag: tag))))
            .ToLookup(row => $"{row.Scope}/{(string?)row.Tag.Attribute("Name")}", row => row.Tag, ProjectModel.Cmp);
        Table("标签与交叉引用", "作用域", "标签", "数据类型", "种类", "初值", "描述", "别名目标", "读取", "写入", "方向未知");
        foreach (var tag in tags)
        {
            var element = tagElements[$"{tag.Scope}/{tag.Name}"].FirstOrDefault();
            var sites = usage.For(tag).ToArray();
            Row(tag.Scope, tag.Name, FormatType(tag.DataType, tag.Dimensions), tag.TagType,
                element is null ? null : InitialValue(element), tag.Description, tag.AliasFor,
                Sites(sites.Where(site => site.Read)), Sites(sites.Where(site => site.Write)), Sites(sites.Where(site => site.Unknown)));
        }

        Table("UDT 接口", "类型", "类型描述", "成员", "数据类型", "描述", "外部访问");
        foreach (var type in model.DataTypes)
        {
            Row(type.Name, type.Description, null, null, null, null);
            foreach (var member in type.Members.Where(member => !member.Hidden))
                Row(type.Name, null, member.Name, member.Dimension > 0 ? $"{member.DataType}[{member.Dimension}]" : member.DataType,
                    member.Description, member.ExternalAccess);
        }

        Table("AOI 接口", "AOI", "版本", "描述", "参数", "方向", "数据类型", "参数描述");
        foreach (var aoi in model.Aois)
        {
            Row(aoi.Name, aoi.Revision, aoi.Description, null, null, null, null);
            foreach (var parameter in aoi.Parameters)
                Row(aoi.Name, null, null, parameter.Name, parameter.Usage,
                    FormatType(parameter.DataType, parameter.Dimensions), parameter.Description);
        }

        Table("未找到静态引用的标签", "作用域", "标签", "类型");
        foreach (var tag in tags.Where(tag => !usage.For(tag).Any() && !usage.IsReferenced(tag)))
            Row(tag.Scope, tag.Name, FormatType(tag.DataType, tag.Dimensions));
        Table("缺少描述的标签", "作用域", "标签", "类型");
        foreach (var tag in tags.Where(tag => string.IsNullOrWhiteSpace(tag.Description)))
            Row(tag.Scope, tag.Name, FormatType(tag.DataType, tag.Dimensions));
        text.AppendLine().AppendLine(ProjectHealth.Coverage);
        return text.ToString();

        void Table(string title, params string[] headers)
        {
            text.AppendLine().Append("## ").AppendLine(title).AppendLine();
            Row(headers);
            Row(headers.Select(_ => "---").ToArray());
        }

        void Row(params string?[] cells) =>
            text.Append("| ").Append(string.Join(" | ", cells.Select(Escape))).AppendLine(" |");
    }

    private static string FormatType(string type, string? dimensions) =>
        string.IsNullOrWhiteSpace(dimensions) || dimensions == "0" ? type : $"{type}[{dimensions}]";

    private static string? InitialValue(XElement tag) => ReadTools.DecodeData(tag) switch
    {
        string value => value,
        null => tag.Elements("Data").FirstOrDefault(data => (string?)data.Attribute("Format") == "L5K")?.Value.Trim(),
        var value => J.S(value),
    };

    private static string Sites(IEnumerable<TagRoutineUsage> sites) =>
        string.Join(", ", sites.Select(site => $"{site.Container}/{site.Routine}"));

    private static string Escape(string? cell) => (cell ?? "")
        .Replace("\\", "\\\\").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("|", "\\|").Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "<br>");
}
