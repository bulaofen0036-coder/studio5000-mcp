namespace AbMcp.Analysis;

public sealed record HealthFinding(string Code, string Severity, string Container, string? Routine, int? Index,
    string Item, string Message, string Suggestion);

public static class ProjectHealth
{
    public const string Coverage = "基于可见的 L5X 工程结构及 RLL/ST/FBD/SFC 引用。外部 HMI、其他控制器、受保护逻辑和运行时动态索引可能使用这些对象。";

    public static IReadOnlyList<HealthFinding> Check(ProjectModel model, ProjectUsage usage, int maxRungs, int maxStLines,
        int maxGraphElements = 250)
    {
        var findings = new List<HealthFinding>();
        foreach (var group in usage.Coils.GroupBy(c => $"{c.Scope}/{c.Address}", ProjectModel.Cmp).Where(g => g.Count() > 1))
        {
            var count = group.Count();
            foreach (var coil in group)
                findings.Add(new("DUPLICATE_OTE", "warning", coil.Container, coil.Routine, coil.Rung, coil.Operand,
                    $"同一目标 {group.Key} 有 {count} 处 OTE。",
                    "核对各处执行条件，把输出写入集中到一处。"));
        }

        foreach (var tag in ProjectUsage.Tags(model))
        {
            var references = usage.For(tag).ToArray();
            var read = references.Any(r => r.Read);
            var write = references.Any(r => r.Write);
            if (references.Length == 0 && !usage.IsReferenced(tag))
                AddTag("UNUSED_TAG", "没有找到静态引用。", "核对 HMI、上位机和外部连接后，再决定是否删除。");
            else if (!references.Any(r => r.Unknown))
            {
                if (read && !write)
                    AddTag("READ_ONLY_TAG", "可见工程引用只读。", "核对初值、硬件输入或外部写入来源。", references[0]);
                if (write && !read)
                    AddTag("WRITE_ONLY_TAG", "可见工程引用只写。", "核对硬件输出或外部读取用途。", references[0]);
            }
            if (usage.IoTarget(tag) is { } address && string.IsNullOrWhiteSpace(tag.Description))
                AddTag("UNDESCRIBED_IO_ALIAS", $"I/O 别名 {address} 缺少描述。", "补写设备位号、信号用途或电气图索引。");

            void AddTag(string code, string message, string suggestion, TagRoutineUsage? site = null)
            {
                findings.Add(new(code, "info", site?.Container ?? tag.Scope, site?.Routine, site?.Index, tag.Name,
                    site is null ? message : $"{tag.Scope}/{tag.Name}。{message}", suggestion));
            }
        }

        var controller = model.Doc.Root!.Element("Controller")!;
        var scheduled = model.Tasks.SelectMany(task => task.ScheduledPrograms)
            .Concat(new[] { (string?)controller.Attribute("MajorFaultProgram"), (string?)controller.Attribute("PowerLossProgram") })
            .ToHashSet(ProjectModel.Cmp);
        foreach (var program in model.Programs.Where(program => !program.UseAsFolder && !scheduled.Contains(program.Name)))
            findings.Add(new("UNSCHEDULED_PROGRAM", "warning", "Program:" + program.Name, null, null, program.Name,
                "程序未分配给任务或控制器故障处理。", "核对运行意图并安排到对应任务。"));

        foreach (var site in AnalysisRoutines.Enumerate(model, new()).Where(site => !site.Routine.Protected))
        {
            var routine = site.Routine;
            var (count, limit, unit) = routine.Type switch
            {
                "RLL" => (routine.Rungs.Count, maxRungs, "梯级"),
                "ST" => (routine.Lines.Count, maxStLines, "行"),
                "FBD" => (routine.Graph?.Elements("Sheet").SelectMany(sheet => sheet.Elements()).Count() ?? 0, maxGraphElements, "元素"),
                "SFC" => (routine.Graph?.Elements().Count() ?? 0, maxGraphElements, "元素"),
                _ => (-1, 0, ""),
            };
            if (count == 0 || routine.Type == "ST" && LogicTokens.Lex(string.Join('\n', routine.Lines.Select(l => l.Text)), _ => 0).Count == 0)
                findings.Add(new("EMPTY_ROUTINE", "info", site.Container, routine.Name, null, routine.Name,
                    "没有可执行的例程内容。", "确认是预留例程还是遗漏逻辑。"));
            if (limit > 0 && count > limit)
                findings.Add(new("LONG_ROUTINE", "warning", site.Container, routine.Name,
                    routine.Type switch { "RLL" => routine.Rungs[limit].Number, "ST" => routine.Lines[limit].Number, _ => null },
                    routine.Name,
                    $"例程共 {count} {unit}，超过阈值 {limit}。", "按设备或职责拆成便于复核的例程。"));
        }
        foreach (var aoi in model.Aois.Where(aoi => !usage.IsAoiCalled(aoi.Name)))
            findings.Add(new("UNCALLED_AOI", "info", "AOI:" + aoi.Name, null, null, aoi.Name,
                "在可见的例程中未找到 AOI 调用。", "核对版本库、受保护逻辑和预留用途，再决定是否保留。"));
        return findings;
    }
}
