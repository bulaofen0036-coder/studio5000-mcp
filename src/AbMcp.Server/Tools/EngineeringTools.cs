using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RockwellAutomation.LogixDesigner;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class EngineeringTools
{
    // ---------------- 1. CompareProjects ----------------
    [McpServerTool(Name = "CompareProjects", ReadOnly = true), Description("""
        结构化离线对比两份工程（支持 .L5X 或 .ACD）。
        对比维度：控制器属性、任务、UDT（含成员与描述）、AOI 完整内部（参数/本地标签/默认值/内部例程逻辑）、模块、标签（含初值/成员注释）、程序与例程（RLL/ST/FBD/SFC 块·连线·步转换）、单/多语言描述与梯级注释。
        元信息（创建人、修改时间、ExportDate、DataExchangeId）默认忽略，传 includeMetadata=true 可包含。
        传入 .L5X 时毫秒级直接对比；传入 .ACD 时若与当前打开工程相同直接复用内存模型，否则临时只读导出。
        """)]
    public static Task<CallToolResult> CompareProjects(Session s,
        [Description("左侧基准工程绝对路径（.L5X / .ACD）")] string leftPath,
        [Description("右侧对比工程绝对路径（.L5X / .ACD）")] string rightPath,
        [Description("最多返回差异条数")] int limit = 200,
        [Description("true=包含创建人/修改时间等元信息差异；false（默认）=忽略元信息")] bool includeMetadata = false) => Tool.Run(s, nameof(CompareProjects), async _ =>
    {
        var left = await LoadModelAsync(s, leftPath);
        var right = await LoadModelAsync(s, rightPath);
        var res = ProjectComparer.Compare(left, right, limit, includeMetadata);
        return new
        {
            same = res.Same,
            totalDiffs = res.TotalDiffs,
            truncated = res.Truncated,
            summary = res.Summary,
            diffs = res.Diffs.Select(d => new { category = d.Category, kind = d.Kind, target = d.Target, left = d.Left, right = d.Right }).ToList(),
        };
    }, needProject: false);

    static async Task<ProjectModel> LoadModelAsync(Session s, string path)
    {
        if (!File.Exists(path)) throw new UserError($"文件不存在：{path}");
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".l5x") return ProjectModel.Load(path);
        if (ext == ".acd")
        {
            if (s.Project is not null && s.ProjectPath is not null && string.Equals(Path.GetFullPath(s.ProjectPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                return await s.ModelAsync();
            var sw = Stopwatch.StartNew();
            LogixProject opened;
            try { opened = await OpenLogixProjectAsync(path, s.Events); }
            finally { s.RecordProjectLoad?.Invoke(sw.ElapsedMilliseconds); }
            using var p = opened;
            var tmp = s.NewWorkFile("cmp");
            await p.SaveAsAsync(tmp, true);
            return ProjectModel.Load(tmp);
        }
        throw new UserError($"CompareProjects 仅支持 .L5X 或 .ACD，实际：{path}");
    }

    // ---------------- 2. ExportTagsCsv / ImportTagsCsv ----------------
    [McpServerTool(Name = "ExportTagsCsv", ReadOnly = true), Description("按 Logix 标准 CSV 格式（0.3，含 TAG / ALIAS / COMMENT）导出标签到 .CSV 文件。scope：all（默认）/ controller / 程序名。")]
    public static Task<CallToolResult> ExportTagsCsv(Session s,
        [Description("输出 .CSV 绝对路径")] string outPath,
        [Description("all / controller / 程序名")] string scope = "all",
        [Description("目标存在时覆盖")] bool overwrite = false) => Tool.Run(s, nameof(ExportTagsCsv), async _ =>
    {
        if (File.Exists(outPath) && !overwrite) throw new UserError($"目标已存在：{outPath}（overwrite=true 覆盖）");
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        var m = await s.ModelAsync();
        var c = m.Doc.Root!.Element("Controller")!;
        var sb = new StringBuilder();
        sb.AppendLine("remark,\"CSV-Import-Export\"");
        sb.AppendLine($"remark,\"Date = {DateTime.Now:ddd MMM dd HH:mm:ss yyyy}\"");
        sb.AppendLine($"remark,\"Version = RSLogix 5000 v{(m.SoftwareRevision.Length > 0 ? m.SoftwareRevision : "37.00")}\"");
        sb.AppendLine("0.3");
        sb.AppendLine("TYPE,SCOPE,NAME,DESCRIPTION,DATATYPE,SPECIFIER,ATTRIBUTES");

        int tags = 0, aliases = 0, comments = 0;
        void EmitScope(XElement? tagsEl, string scopeCol)
        {
            foreach (var te in tagsEl?.Elements("Tag") ?? [])
            {
                var name = (string?)te.Attribute("Name") ?? "";
                var tagType = (string?)te.Attribute("TagType") ?? "Base";
                var desc = te.Element("Description")?.Value.Trim() ?? "";
                var ea = (string?)te.Attribute("ExternalAccess") ?? "Read/Write";
                if (tagType.Equals("Alias", StringComparison.OrdinalIgnoreCase))
                {
                    var aliasFor = (string?)te.Attribute("AliasFor") ?? "";
                    sb.AppendLine($"ALIAS,{Csv(scopeCol)},{Csv(name)},{Csv(desc)},\"\",{Csv(aliasFor)},{Csv($"(ExternalAccess := {ea})")}");
                    aliases++;
                }
                else
                {
                    var dt = (string?)te.Attribute("DataType") ?? "";
                    var dims = (string?)te.Attribute("Dimensions");
                    var fullDt = string.IsNullOrWhiteSpace(dims) ? dt : $"{dt}[{dims.Replace(' ', ',')}]";
                    var attrs = new List<string>();
                    if ((string?)te.Attribute("Radix") is { Length: > 0 } rx) attrs.Add($"RADIX := {rx}");
                    if ((string?)te.Attribute("Constant") is { Length: > 0 } cn) attrs.Add($"Constant := {cn}");
                    attrs.Add($"ExternalAccess := {ea}");
                    sb.AppendLine($"TAG,{Csv(scopeCol)},{Csv(name)},{Csv(desc)},{Csv(fullDt)},\"\",{Csv("(" + string.Join(", ", attrs) + ")")}");
                    tags++;
                }
                foreach (var cm in te.Element("Comments")?.Elements("Comment") ?? [])
                {
                    var op = (string?)cm.Attribute("Operand") ?? "";
                    if (op.Length > 0)
                    {
                        sb.AppendLine($"COMMENT,{Csv(scopeCol)},{Csv(name)},{Csv(cm.Value.Trim())},\"\",{Csv(op)},\"\"");
                        comments++;
                    }
                }
            }
        }

        if (scope.Equals("all", StringComparison.OrdinalIgnoreCase) || scope.Equals("controller", StringComparison.OrdinalIgnoreCase))
            EmitScope(c.Element("Tags"), "");
        if (scope.Equals("all", StringComparison.OrdinalIgnoreCase))
            foreach (var pr in c.Elements("Programs").Elements("Program"))
                EmitScope(pr.Element("Tags"), (string?)pr.Attribute("Name") ?? "");
        else if (!scope.Equals("controller", StringComparison.OrdinalIgnoreCase))
        {
            var pr = c.Elements("Programs").Elements("Program").FirstOrDefault(p => ProjectModel.Cmp.Equals((string?)p.Attribute("Name"), scope))
                ?? throw new UserError($"找不到程序 {scope}");
            EmitScope(pr.Element("Tags"), (string?)pr.Attribute("Name") ?? "");
        }

        File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(false));
        return new { exported = outPath, tags, aliases, comments };
    });

    [McpServerTool(Name = "ImportTagsCsv"), Description("导入 Logix 标准 CSV 标签文件（支持 TAG / ALIAS / COMMENT，控制器与程序作用域）。先导入基标签再导入别名最后写入成员/位注释。")]
    public static Task<CallToolResult> ImportTagsCsv(Session s,
        [Description("输入 .CSV 绝对路径")] string csvPath,
        [Description("同名标签时覆盖")] bool overwrite = false) => Tool.Run(s, nameof(ImportTagsCsv), async p =>
    {
        if (!File.Exists(csvPath)) throw new UserError($"CSV 文件不存在：{csvPath}");
        var lines = File.ReadAllLines(csvPath, Encoding.UTF8);
        var baseByScope = new Dictionary<string, List<TagSpec>>(StringComparer.OrdinalIgnoreCase);
        var aliasByScope = new Dictionary<string, List<TagSpec>>(StringComparer.OrdinalIgnoreCase);
        var commentsByKey = new Dictionary<(string scope, string name), Dictionary<string, string>>();

        int rowNum = 0;
        foreach (var raw in lines)
        {
            rowNum++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("remark", StringComparison.OrdinalIgnoreCase) || line == "0.3" || line.StartsWith("TYPE,", StringComparison.OrdinalIgnoreCase))
                continue;
            var cols = ParseCsvRow(line);
            if (cols.Count < 6) throw new UserError($"CSV 第 {rowNum} 行列数不足（需 ≥ 6 列）：{line}");
            var type = cols[0].Trim().ToUpperInvariant();
            var scope = cols[1].Trim();
            var name = cols[2].Trim();
            var desc = cols[3];
            var dtCol = cols[4].Trim();
            var spec = cols[5].Trim();
            var attrs = cols.Count > 6 ? ParseCsvAttrs(cols[6]) : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (type == "TAG")
            {
                Ops.RequireName(name, $"CSV 第 {rowNum} 行标签名");
                var (dt, dims) = SplitCsvDataType(dtCol, rowNum);
                attrs.TryGetValue("RADIX", out var rx);
                attrs.TryGetValue("ExternalAccess", out var ea);
                bool constant = attrs.TryGetValue("Constant", out var cn) && cn.Equals("true", StringComparison.OrdinalIgnoreCase);
                var ts = new TagSpec(name, dt, dims, string.IsNullOrEmpty(desc) ? null : desc, null, rx, constant, ea ?? "Read/Write");
                if (!baseByScope.TryGetValue(scope, out var list)) baseByScope[scope] = list = [];
                list.Add(ts);
            }
            else if (type == "ALIAS")
            {
                Ops.RequireName(name, $"CSV 第 {rowNum} 行别名");
                if (string.IsNullOrWhiteSpace(spec)) throw new UserError($"CSV 第 {rowNum} 行 ALIAS 缺 SPECIFIER（AliasFor）");
                attrs.TryGetValue("ExternalAccess", out var ea);
                var ts = new TagSpec(name, null, null, string.IsNullOrEmpty(desc) ? null : desc, null, null, false, ea ?? "Read/Write", spec);
                if (!aliasByScope.TryGetValue(scope, out var list)) aliasByScope[scope] = list = [];
                list.Add(ts);
            }
            else if (type == "COMMENT")
            {
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(spec))
                    throw new UserError($"CSV 第 {rowNum} 行 COMMENT 缺 NAME 或 SPECIFIER");
                var key = (scope, name);
                if (!commentsByKey.TryGetValue(key, out var cm)) commentsByKey[key] = cm = new(StringComparer.OrdinalIgnoreCase);
                cm[L5xBuilder.NormalizeCommentOperand(spec)] = desc;
            }
            else throw new UserError($"CSV 第 {rowNum} 行不支持的 TYPE「{type}」（支持 TAG / ALIAS / COMMENT）");
        }

        var b = await Ops.Builder(s);
        int importedTags = 0, importedAliases = 0, importedComments = 0;

        // 1) 导入基标签
        foreach (var (scope, list) in baseByScope)
        {
            var m = await s.ModelAsync();
            var prog = string.IsNullOrEmpty(scope) ? null : scope;
            if (prog is not null && m.FindProgram(prog) is null) throw new UserError($"CSV 引用了不存在的程序 {prog}");
            if (!overwrite)
            {
                var dup = list.Where(t => (prog is null ? m.FindControllerTag(t.Name) : m.FindProgram(prog)!.Tags.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, t.Name))) is not null).Select(t => t.Name).ToList();
                if (dup.Count > 0) throw new UserError($"CSV 标签已存在：{string.Join(", ", dup)}（overwrite=true 覆盖）");
            }
            await Ops.ImportFragment(s, b.Tags(list, prog, m), "csvtags", overwrite);
            s.MarkChanged("importCsvTags", prog, null, $"{list.Count} tags");
            importedTags += list.Count;
        }

        // 2) 导入别名标签（带目标存在性预检）
        foreach (var (scope, list) in aliasByScope)
        {
            var m = await s.ModelAsync();
            var prog = string.IsNullOrEmpty(scope) ? null : scope;
            foreach (var a in list)
            {
                var err = CrossReference.ValidateAliasTarget(m, a.AliasFor!, prog);
                if (err is not null) throw new UserError($"CSV 别名 {a.Name}：{err}");
            }
            await Ops.ImportFragment(s, b.Tags(list, prog, m), "csvalias", overwrite);
            s.MarkChanged("importCsvAliases", prog, null, $"{list.Count} aliases");
            importedAliases += list.Count;
        }

        // 3) 写入 COMMENT
        foreach (var ((scope, name), cm) in commentsByKey)
        {
            var prog = string.IsNullOrEmpty(scope) ? null : scope;
            var file = s.NewWorkFile("csvcmt");
            await p!.PartialExportToXmlFileAsync(WriteTools.TagPath(name, prog), file);
            var d = XDocument.Load(file);
            var tagEl = d.Descendants("Tag").First(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), name));
            var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (tagEl.Element("Comments") is { } ex)
                foreach (var c in ex.Elements("Comment"))
                    if ((string?)c.Attribute("Operand") is { Length: > 0 } op) merged[op] = c.Value.Trim();
            foreach (var kv in cm) merged[kv.Key] = kv.Value;
            L5xBuilder.SetTagChildInOrder(tagEl, "Comments", L5xBuilder.BuildCommentsElement(merged));
            L5xBuilder.Save(d, file);
            await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
            s.MarkChanged("importCsvComments", prog, null, name);
            importedComments += cm.Count;
        }

        return new { imported = csvPath, importedTags, importedAliases, importedComments };
    });

    static string Csv(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    static List<string> ParseCsvRow(string line)
    {
        var cols = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuotes = false;
                }
                else sb.Append(ch);
            }
            else
            {
                if (ch == '"') inQuotes = true;
                else if (ch == ',') { cols.Add(sb.ToString()); sb.Clear(); }
                else sb.Append(ch);
            }
        }
        cols.Add(sb.ToString());
        return cols;
    }

    static (string dt, string? dims) SplitCsvDataType(string s, int rowNum)
    {
        if (string.IsNullOrWhiteSpace(s)) throw new UserError($"CSV 第 {rowNum} 行 TAG 缺 DATATYPE");
        var lb = s.IndexOf('[');
        if (lb < 0) return (s.Trim(), null);
        var rb = s.LastIndexOf(']');
        if (rb <= lb) throw new UserError($"CSV 第 {rowNum} 行 DATATYPE 维度语法错：{s}");
        var dt = s[..lb].Trim();
        var dims = s[(lb + 1)..rb].Replace(',', ' ').Trim();
        return (dt, dims);
    }

    static Dictionary<string, string> ParseCsvAttrs(string raw)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var s = raw.Trim().Trim('(', ')');
        if (s.Length == 0) return map;
        foreach (var part in s.Split(','))
        {
            var idx = part.IndexOf(":=", StringComparison.Ordinal);
            if (idx > 0) map[part[..idx].Trim()] = part[(idx + 2)..].Trim();
        }
        return map;
    }

    // ---------------- 3. FindUnusedComponents ----------------
    [McpServerTool(Name = "FindUnusedComponents", ReadOnly = true), Description("扫描工程中未被引用的对象：未用控制器/程序标签、未排程程序、未调用例程、未用 UDT、未用 AOI。")]
    public static Task<CallToolResult> FindUnusedComponents(Session s) => Tool.Run(s, nameof(FindUnusedComponents), async _ =>
    {
        var m = await s.ModelAsync();
        var c = m.Doc.Root!.Element("Controller")!;
        var majorFault = (string?)c.Attribute("MajorFaultProgram");
        var powerLoss = (string?)c.Attribute("PowerLossProgram");
        var scheduled = m.Tasks.SelectMany(t => t.ScheduledPrograms).ToHashSet(ProjectModel.Cmp);

        // 收集被别名 / ParameterConnection / MSG 引用的标签名
        var referencedCtrl = new HashSet<string>(ProjectModel.Cmp);
        foreach (var t in m.ControllerTags.Concat(m.Programs.SelectMany(p => p.Tags)))
            if (t.AliasFor is { Length: > 0 }) referencedCtrl.Add(t.AliasFor.Split('.', '[')[0]);
        foreach (var pc in c.Elements("ParameterConnections").Elements("ParameterConnection"))
        {
            foreach (var attr in new[] { "EndPoint1", "EndPoint2" })
            {
                var ep = (string?)pc.Attribute(attr);
                if (ep is { Length: > 0 } && !ep.StartsWith('\\')) referencedCtrl.Add(ep.Split('.', '[')[0]);
            }
        }
        foreach (var mp in c.Descendants("MessageParameters"))
            foreach (var attr in new[] { "LocalElement", "DestinationTag" })
                if ((string?)mp.Attribute(attr) is { Length: > 0 } tn) referencedCtrl.Add(tn.Split('.', '[')[0]);

        var unusedCtrlTags = m.ControllerTags
            .Where(t => !referencedCtrl.Contains(t.Name) && CrossReference.FindTagUsages(m, t.Name, null).Count == 0)
            .Select(t => new { t.Name, t.DataType, t.TagType }).ToList();

        var unusedProgTags = new List<object>();
        var unusedRoutines = new List<object>();
        foreach (var pr in m.Programs)
        {
            foreach (var t in pr.Tags)
                if (CrossReference.FindTagUsages(m, t.Name, pr.Name).Count == 0)
                    unusedProgTags.Add(new { program = pr.Name, t.Name, t.DataType, t.Usage });

            var jsrTargets = new HashSet<string>(ProjectModel.Cmp);
            foreach (var r in pr.Routines)
            {
                foreach (var g in r.Rungs)
                    foreach (Match jm in Regex.Matches(g.Text, @"\bJSR\(\s*([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.IgnoreCase))
                        jsrTargets.Add(jm.Groups[1].Value);
                foreach (var l in r.Lines)
                    foreach (Match jm in Regex.Matches(l.Text, @"\bJSR\(\s*([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.IgnoreCase))
                        jsrTargets.Add(jm.Groups[1].Value);
            }
            foreach (var r in pr.Routines)
                if (!ProjectModel.Cmp.Equals(r.Name, pr.MainRoutine) && !ProjectModel.Cmp.Equals(r.Name, pr.FaultRoutine) && !jsrTargets.Contains(r.Name))
                    unusedRoutines.Add(new { program = pr.Name, routine = r.Name, r.Type });
        }

        var unscheduledPrograms = m.Programs
            .Where(p => !p.UseAsFolder && !scheduled.Contains(p.Name)
                && !ProjectModel.Cmp.Equals(p.Name, majorFault) && !ProjectModel.Cmp.Equals(p.Name, powerLoss))
            .Select(p => p.Name).ToList();

        var allTags = m.ControllerTags.Concat(m.Programs.SelectMany(p => p.Tags)).ToList();
        var unusedUdts = m.DataTypes.Where(dt =>
            !allTags.Any(t => ProjectModel.Cmp.Equals(t.DataType, dt.Name))
            && !m.DataTypes.Any(other => !ProjectModel.Cmp.Equals(other.Name, dt.Name) && other.Members.Any(mm => ProjectModel.Cmp.Equals(mm.DataType, dt.Name)))
            && !m.Aois.Any(a => a.Parameters.Concat(a.LocalTags).Any(p => ProjectModel.Cmp.Equals(p.DataType, dt.Name))))
            .Select(dt => dt.Name).ToList();

        var unusedAois = m.Aois.Where(a => !allTags.Any(t => ProjectModel.Cmp.Equals(t.DataType, a.Name)))
            .Select(a => a.Name).ToList();

        return new
        {
            counts = new
            {
                unusedControllerTags = unusedCtrlTags.Count,
                unusedProgramTags = unusedProgTags.Count,
                unscheduledPrograms = unscheduledPrograms.Count,
                unusedRoutines = unusedRoutines.Count,
                unusedDataTypes = unusedUdts.Count,
                unusedAois = unusedAois.Count,
            },
            unusedControllerTags = unusedCtrlTags,
            unusedProgramTags = unusedProgTags,
            unscheduledPrograms,
            unusedRoutines,
            unusedDataTypes = unusedUdts,
            unusedAois,
        };
    });

    // ---------------- 4. GetCallTree ----------------
    [McpServerTool(Name = "GetCallTree", ReadOnly = true), Description("输出完整调用树：Task → Program → MainRoutine/FaultRoutine → 递归展开 JSR 目标例程与 AOI 调用。")]
    public static Task<CallToolResult> GetCallTree(Session s) => Tool.Run(s, nameof(GetCallTree), async _ =>
    {
        var m = await s.ModelAsync();
        var aoiSet = m.Aois.Select(a => a.Name).ToHashSet(ProjectModel.Cmp);

        object BuildRoutineNode(ProgramDef prog, string routineName, HashSet<string> stack)
        {
            var r = prog.Routines.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, routineName));
            if (r is null) return new { routine = routineName, missing = true };
            if (!stack.Add(r.Name)) return new { routine = r.Name, recursive = true };
            var jsrs = new List<string>();
            var aois = new List<string>();
            void Scan(string text)
            {
                foreach (Match jm in Regex.Matches(text, @"\bJSR\(\s*([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.IgnoreCase))
                    if (!jsrs.Contains(jm.Groups[1].Value, ProjectModel.Cmp)) jsrs.Add(jm.Groups[1].Value);
                foreach (Match cm in Regex.Matches(text, @"\b([A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.IgnoreCase))
                    if (aoiSet.Contains(cm.Groups[1].Value) && !aois.Contains(cm.Groups[1].Value, ProjectModel.Cmp))
                        aois.Add(cm.Groups[1].Value);
            }
            foreach (var g in r.Rungs) Scan(g.Text);
            foreach (var l in r.Lines) Scan(l.Text);

            var children = jsrs.Select(j => BuildRoutineNode(prog, j, new HashSet<string>(stack, ProjectModel.Cmp))).ToList();
            stack.Remove(r.Name);
            return new { routine = r.Name, r.Type, calls = children.Count > 0 ? children : null, aois = aois.Count > 0 ? aois : null };
        }

        object BuildProgramNode(ProgramDef prog) => new
        {
            program = prog.Name,
            prog.Disabled,
            main = prog.MainRoutine is null ? null : BuildRoutineNode(prog, prog.MainRoutine, new HashSet<string>(ProjectModel.Cmp)),
            fault = prog.FaultRoutine is null ? null : BuildRoutineNode(prog, prog.FaultRoutine, new HashSet<string>(ProjectModel.Cmp)),
        };

        var tasks = m.Tasks.Select(t => new
        {
            task = t.Name, t.Type, t.Rate, t.Priority,
            programs = t.ScheduledPrograms.Select(pn => m.FindProgram(pn) is { } pr ? BuildProgramNode(pr) : new { program = pn, missing = true }).ToList(),
        }).ToList();

        var c = m.Doc.Root!.Element("Controller")!;
        var mf = (string?)c.Attribute("MajorFaultProgram");
        var pl = (string?)c.Attribute("PowerLossProgram");
        return new
        {
            tasks,
            majorFaultProgram = mf is not null && m.FindProgram(mf) is { } mfp ? BuildProgramNode(mfp) : null,
            powerLossProgram = pl is not null && m.FindProgram(pl) is { } plp ? BuildProgramNode(plp) : null,
        };
    });

    // ---------------- 5. RenameTag ----------------
    [McpServerTool(Name = "RenameTag"), Description("""
        事务化安全重命名标签（基于词法与作用域解析，支持深层数组/结构路径和动态下标如 Arr[Idx].Member，不误伤注释/字符串/子串/成员名）：
        - dryRun=true（默认）：预览程序例程的 RLL/ST/FBD/SFC 引用及指向此标签的别名，工程保持不变。
        - dryRun=false：写入前拍摄快照，依次创建新标签、更新例程与别名、删除旧标签；任意步骤失败自动回滚到改名前状态并核对一致性。
        """)]
    public static Task<CallToolResult> RenameTag(Session s,
        [Description("原标签名")] string oldName,
        [Description("新标签名（合法 Logix 标识符）")] string newName,
        [Description("程序名；空=控制器标签")] string? program = null,
        [Description("true=仅预览，false=执行重命名")] bool dryRun = true) => Tool.Run(s, nameof(RenameTag), async p =>
    {
        WriteTools.RequireTagName(newName, "新标签名");
        if (ProjectModel.Cmp.Equals(oldName, newName)) throw new UserError("新旧标签名相同");
        var m = await s.ModelAsync();
        TagRenamePlan plan;
        try { plan = TagRenamer.BuildPlan(m, oldName, newName, program); }
        catch (ArgumentException ex) { throw new UserError(ex.Message); }

        var preview = new List<object>();
        foreach (var rp in plan.Routines)
        {
            foreach (var e in rp.RungEdits)
                preview.Add(new { program = rp.Program, routine = rp.Routine, rung = e.Number, before = e.Before, after = e.After });
            foreach (var e in rp.StEdits)
                preview.Add(new { program = rp.Program, routine = rp.Routine, line = e.Number, before = e.Before, after = e.After });
            if (rp.GraphRename is not null)
                preview.AddRange(rp.GraphRename.Edits.Select(edit => new { program = rp.Program, routine = rp.Routine, type = rp.RoutineType,
                    edit.ElementId, edit.Sheet, edit.Line, edit.Kind, edit.Before, edit.After }));
        }

        if (dryRun)
            return new
            {
                dryRun = true, oldName = plan.OldName, newName = plan.NewName, scope = program ?? "Controller",
                affectedRoutines = plan.Routines.Count, logicEdits = plan.LogicEditCount,
                aliasUpdates = plan.Aliases.Select(a => new { a.Scope, a.Name, oldAlias = a.OldAlias, newAlias = a.NewAlias }),
                preview = preview.Take(100),
            };

        var backend = new SessionTagRenameBackend(s, p!, m);
        await TagRenamer.ExecuteTransactionalAsync(m, plan, backend);
        s.MarkChanged("renameTag", program, null, $"{plan.OldName}->{plan.NewName}");

        var m2 = await s.ModelAsync();
        var check = StaticChecker.Check(m2);
        return new
        {
            dryRun = false, renamed = $"{plan.OldName} -> {plan.NewName}", scope = program ?? "Controller",
            updatedRoutines = plan.Routines.Count, updatedAliases = plan.Aliases.Count, logicEdits = plan.LogicEditCount,
            staticErrors = check.Diagnostics.Count(d => d.Severity == "error"),
            diagnostics = check.Diagnostics.Where(d => d.Severity == "error").Take(20),
        };
    });

    sealed class SessionTagRenameBackend(Session s, LogixProject p, ProjectModel m) : ITagRenameBackend
    {
        readonly L5xBuilder _b = new(m.ControllerName, m.SoftwareRevision);

        public Task<string> CaptureFullSnapshotAsync() => s.ExportFullAsync();

        public async Task<string> ExportTagAsync(string tagName, string? program)
        {
            var f = s.NewWorkFile("rentag_exp");
            await p.PartialExportToXmlFileAsync(WriteTools.TagPath(tagName, program), f);
            return File.ReadAllText(f, Encoding.UTF8);
        }

        public async Task ImportTagXmlAsync(string xml)
        {
            var f = s.NewWorkFile("rentag_imp");
            File.WriteAllText(f, xml, new UTF8Encoding(false));
            await p.PartialImportFromXmlFileAsync("Controller", f, ImportCollisionOptions.OverwriteOnColl);
            s.InvalidateModel();
        }

        public async Task<string> ExportRoutineAsync(string program, string routine)
        {
            var f = s.NewWorkFile("renrtn_exp");
            await p.PartialExportToXmlFileAsync(Ops.RoutineXPath(program, routine), f);
            return File.ReadAllText(f, Encoding.UTF8);
        }

        public async Task UpdateRllRoutineAsync(string program, string routine, string? description, IReadOnlyList<(string Text, string? Comment)> rungs)
        {
            var specs = rungs.Select(r => new RungSpec(r.Text, r.Comment)).ToList();
            await Ops.ImportFragment(s, _b.Routine(program, routine, "RLL", description, specs, null), "renrll");
            s.InvalidateModel();
        }

        public async Task UpdateStRoutineAsync(string program, string routine, string? description, IReadOnlyList<string> lines)
        {
            await Ops.ImportFragment(s, _b.Routine(program, routine, "ST", description, null, lines.ToList()), "renst");
            s.InvalidateModel();
        }

        public async Task UpdateGraphRoutineAsync(string program, string routine, string routineType, XElement updatedContent)
        {
            var source = m.Doc.Root!.Element("Controller")!.Elements("Programs").Elements("Program")
                .First(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), program))
                .Elements("Routines").Elements("Routine").First(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), routine));
            var updated = new XElement(source);
            updated.SetAttributeValue("Use", "Target");
            updated.Element(routineType + "Content")!.ReplaceWith(new XElement(updatedContent));
            await Ops.ImportFragment(s, _b.Doc("Controller", L5xBuilder.Ctx("Programs",
                L5xBuilder.Ctx("Program", new XAttribute("Name", program), L5xBuilder.Ctx("Routines", updated)))), "rengraph");
            s.InvalidateModel();
        }

        public async Task ImportRoutineXmlAsync(string xml)
        {
            var f = s.NewWorkFile("renrtn_rb");
            File.WriteAllText(f, xml, new UTF8Encoding(false));
            await p.PartialImportFromXmlFileAsync("Controller", f, ImportCollisionOptions.OverwriteOnColl);
            s.InvalidateModel();
        }

        public async Task UpdateAliasAsync(string aliasName, string? program, string newAliasFor)
        {
            var af = s.NewWorkFile("renalias");
            await p.PartialExportToXmlFileAsync(WriteTools.TagPath(aliasName, program), af);
            var ad = XDocument.Load(af);
            var ael = ad.Descendants("Tag").First(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), aliasName));
            ael.SetAttributeValue("AliasFor", newAliasFor);
            L5xBuilder.Save(ad, af);
            await p.PartialImportFromXmlFileAsync("Controller", af, ImportCollisionOptions.OverwriteOnColl);
            s.InvalidateModel();
        }

        public async Task DeleteTagAsync(string tagName, string? program)
        {
            var marker = Environment.GetEnvironmentVariable("ABMCP_TEST_FAIL_RENAME_MARKER");
            if (!string.IsNullOrWhiteSpace(marker) && File.Exists(marker))
                throw new IOException("测试注入：模拟 DeleteTag 阶段 SDK 失败");
            await Ops.ImportFragment(s, _b.Delete([new DeleteSpec("tag", tagName, program)]), "deltag");
            s.InvalidateModel();
        }

        public Task ReloadSnapshotAsync(string snapshotPath) => s.ReloadFromL5xAsync(snapshotPath);
    }

    // ---------------- 6. ReplaceInLogic ----------------
    [McpServerTool(Name = "ReplaceInLogic"), Description("""
        在 RLL 梯级和 ST 行中批量搜索替换。
        - dryRun=true（默认）：仅预览命中与替换结果。
        - wholeWord=true（默认）：按标识符边界匹配，防止误伤子串（regex=true 时按原正则）。
        执行前对改后梯级/ST 做语法预检，写回后自动跑 CheckProject。
        """)]
    public static Task<CallToolResult> ReplaceInLogic(Session s,
        [Description("要查找的文本或正则")] string find,
        [Description("替换成的文本")] string replace,
        [Description("限定程序名，可空=全工程")] string? program = null,
        [Description("限定例程名，可空")] string? routine = null,
        [Description("是否正则")] bool regex = false,
        [Description("整词匹配防误伤子串（默认 true）")] bool wholeWord = true,
        [Description("true=仅预览，false=写回")] bool dryRun = true) => Tool.Run(s, nameof(ReplaceInLogic), async _ =>
    {
        if (string.IsNullOrEmpty(find)) throw new UserError("find 不能为空");
        var pat = regex ? find : (wholeWord ? $@"(?<![A-Za-z0-9_]){Regex.Escape(find)}(?![A-Za-z0-9_])" : Regex.Escape(find));
        var rx = new Regex(pat, RegexOptions.IgnoreCase);

        var m = await s.ModelAsync();
        var progs = program is null ? m.Programs : [m.FindProgram(program) ?? throw new UserError($"找不到程序 {program}")];
        var edits = new List<object>();
        var toWrite = new List<(string pn, RoutineDef r, List<RungSpec>? rungs, List<string>? lines)>();

        foreach (var pr in progs)
        {
            foreach (var r in pr.Routines)
            {
                if (routine is not null && !ProjectModel.Cmp.Equals(r.Name, routine)) continue;
                if (r.Type == "RLL")
                {
                    bool changed = false;
                    var newRungs = new List<RungSpec>();
                    foreach (var g in r.Rungs)
                    {
                        var after = rx.Replace(g.Text, replace);
                        if (after != g.Text)
                        {
                            changed = true;
                            var prst = RungText.Parse(L5xBuilder.NormalizeRung(after));
                            if (prst.Errors.Count > 0) throw new UserError($"替换后 {pr.Name}/{r.Name} 梯级 {g.Number} 语法非法：{string.Join("; ", prst.Errors)}");
                            edits.Add(new { program = pr.Name, routine = r.Name, rung = g.Number, before = g.Text, after });
                        }
                        newRungs.Add(new RungSpec(after, g.Comment));
                    }
                    if (changed) toWrite.Add((pr.Name, r, newRungs, null));
                }
                else if (r.Type == "ST")
                {
                    bool changed = false;
                    var newLines = new List<string>();
                    foreach (var l in r.Lines)
                    {
                        var after = rx.Replace(l.Text, replace);
                        if (after != l.Text)
                        {
                            changed = true;
                            edits.Add(new { program = pr.Name, routine = r.Name, line = l.Number, before = l.Text, after });
                        }
                        newLines.Add(after);
                    }
                    if (changed)
                    {
                        var pre = WriteTools.StPrecheck(newLines);
                        if (pre.Count > 0) throw new UserError($"替换后 {pr.Name}/{r.Name} ST 预检未过：{J.S(pre)}");
                        toWrite.Add((pr.Name, r, null, newLines));
                    }
                }
            }
        }

        if (dryRun) return new { dryRun = true, matchedRoutines = toWrite.Count, matchedLocations = edits.Count, preview = edits.Take(100) };

        var b = await Ops.Builder(s);
        foreach (var (pn, r, rungs, lines) in toWrite)
        {
            await Ops.ImportFragment(s, b.Routine(pn, r.Name, r.Type, r.Description, rungs, lines), "repl");
            s.MarkChanged("replaceInLogic", pn, r.Name, $"{find}->{replace}");
        }
        var check = StaticChecker.Check(await s.ModelAsync());
        return new
        {
            dryRun = false, updatedRoutines = toWrite.Count, replacedLocations = edits.Count,
            staticErrors = check.Diagnostics.Count(d => d.Severity == "error"),
            diagnostics = check.Diagnostics.Where(d => d.Severity == "error").Take(20),
        };
    });

    // ---------------- 7. WriteStLines ----------------
    [McpServerTool(Name = "WriteStLines"), Description("""
        对已有 ST 例程按行局部编辑（replace / insert / delete，0 起行号），编辑后自动做 ST 块配对预检、覆盖导入并回读行数核对。
        lines 是 JSON 字符串数组（delete 模式可空）。
        """)]
    public static Task<CallToolResult> WriteStLines(Session s,
        [Description("程序名")] string program,
        [Description("ST 例程名")] string routine,
        [Description("replace / insert / delete")] string mode,
        [Description("起始行号（0 起）")] int position = 0,
        [Description("replace/delete 的行数（≥1）")] int count = 1,
        [Description("要写入的行 JSON 字符串数组（delete 可空）")] string? lines = null) => Tool.Run(s, nameof(WriteStLines), async p =>
    {
        mode = mode.Trim().ToLowerInvariant();
        if (mode is not ("replace" or "insert" or "delete")) throw new UserError("mode 只能是 replace / insert / delete");
        if (position < 0) throw new UserError("position 不能为负");
        if (mode is "replace" or "delete" && count <= 0) throw new UserError("count 必须 ≥ 1");
        var newLines = string.IsNullOrWhiteSpace(lines) ? new List<string>() : J.Parse<List<string>>(lines, "lines");
        if (mode != "delete" && newLines.Count == 0) throw new UserError("lines 为空");

        var m = await s.ModelAsync();
        var rt = m.FindRoutine(program, routine) ?? throw new UserError($"找不到例程 {program}/{routine}");
        if (rt.Type != "ST") throw new UserError($"{program}/{routine} 是 {rt.Type} 例程，不是 ST");

        var cur = rt.Lines.Select(l => l.Text).ToList();
        int before = cur.Count;
        if (mode == "insert")
        {
            if (position > before) throw new UserError($"position={position} 越界（允许 0..{before}）");
            cur.InsertRange(position, newLines);
        }
        else if (mode == "replace")
        {
            if (position >= before || position + count > before) throw new UserError($"position={position}, count={count} 越界（当前共 {before} 行）");
            cur.RemoveRange(position, count);
            cur.InsertRange(position, newLines);
        }
        else // delete
        {
            if (position >= before || position + count > before) throw new UserError($"position={position}, count={count} 越界（当前共 {before} 行）");
            cur.RemoveRange(position, count);
            if (cur.Count == 0) cur.Add(""); // Logix ST 不能为空
        }

        var pre = WriteTools.StPrecheck(cur);
        if (pre.Count > 0) throw new UserError("ST 预检未过，未导入：" + J.S(pre));

        var b = await Ops.Builder(s);
        var r = await Ops.ImportFragment(s, b.Routine(program, routine, "ST", rt.Description, null, cur), "stlines", overwrite: true);
        s.MarkChanged("stLines", program, routine, $"{mode}@{position}+{newLines.Count}-{(mode == "insert" ? 0 : count)}");

        var file = s.NewWorkFile("stlinesrb");
        await p!.PartialExportToXmlFileAsync(Ops.RoutineXPath(program, routine), file);
        var back = XDocument.Load(file).Descendants("Line").Select(l => l.Value).ToList();
        if (back.Count != cur.Count) throw new UserError($"回读 {back.Count} 行，与预期 {cur.Count} 行不符");
        return new { routine = $"{program}/{routine}", mode, before, after = back.Count, lines = back, r };
    });
}
