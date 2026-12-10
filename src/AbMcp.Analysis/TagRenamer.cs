using System.Xml.Linq;

namespace AbMcp.Analysis;

public sealed record RungRenameEdit(int Number, string Before, string After);
public sealed record StLineRenameEdit(int Number, string Before, string After);

public sealed record RoutineRenamePlan(
    string Program,
    string Routine,
    string RoutineType,
    IReadOnlyList<RungRenameEdit> RungEdits,
    IReadOnlyList<StLineRenameEdit> StEdits,
    GraphTagRename? GraphRename,
    IReadOnlyList<string>? UpdatedRungTexts,
    IReadOnlyList<string>? UpdatedStLines);

public sealed record AliasRenamePlan(string Scope, string Name, string OldAlias, string NewAlias);

public sealed record TagRenamePlan(
    string OldName,
    string NewName,
    string Scope,
    string? Program,
    IReadOnlyList<RoutineRenamePlan> Routines,
    IReadOnlyList<AliasRenamePlan> Aliases)
{
    public int LogicEditCount => Routines.Sum(r =>
        r.RungEdits.Count + r.StEdits.Count + (r.GraphRename?.Edits.Count ?? 0));
}

/// <summary>
/// 事务化重命名后端接口：生产环境绑定 SDK Session，测试环境可绑定内存 L5X 并注入中途失败。
/// </summary>
public interface ITagRenameBackend
{
    Task<string> CaptureFullSnapshotAsync();
    Task<string> ExportTagAsync(string tagName, string? program);
    Task ImportTagXmlAsync(string xml);
    Task<string> ExportRoutineAsync(string program, string routine);
    Task UpdateRllRoutineAsync(string program, string routine, string? description, IReadOnlyList<(string Text, string? Comment)> rungs);
    Task UpdateStRoutineAsync(string program, string routine, string? description, IReadOnlyList<string> lines);
    Task UpdateGraphRoutineAsync(string program, string routine, string routineType, XElement updatedContent);
    Task ImportRoutineXmlAsync(string xml);
    Task UpdateAliasAsync(string aliasName, string? program, string newAliasFor);
    Task DeleteTagAsync(string tagName, string? program);
    Task ReloadSnapshotAsync(string snapshotPath);
}

public sealed record RenameRollbackResult(bool RolledBack, string Method, string FailureMessage);

/// <summary>
/// 基于词法 + 作用域解析的标签重命名规划器与事务执行器。
/// 支持任意深度的数组/结构路径及动态下标（如 Arr[Idx].Sub[J].Member），忽略注释与字符串字面量。
/// </summary>
public static class TagRenamer
{
    public static TagRenamePlan BuildPlan(ProjectModel model, string oldName, string newName, string? program = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var oldTag = (program is null
            ? model.FindControllerTag(oldName)
            : model.FindProgram(program)?.Tags.FirstOrDefault(t => ProjectModel.Cmp.Equals(t.Name, oldName)))
            ?? throw new ArgumentException($"找不到标签 {oldName}");

        var conflict = program is null
            ? model.FindControllerTag(newName)
            : model.FindProgram(program)!.Tags.FirstOrDefault(t => ProjectModel.Cmp.Equals(t.Name, newName));
        if (conflict is not null)
            throw new ArgumentException($"目标标签名 {newName} 已存在");

        var scope = program is null ? "Controller" : "Program:" + program;
        var symbols = new Symbols(model);
        var routinePlans = new List<RoutineRenamePlan>();

        foreach (var prog in model.Programs)
        {
            foreach (var r in prog.Routines)
            {
                if (r.Protected) continue;
                if (r.Type.Equals("RLL", StringComparison.OrdinalIgnoreCase))
                {
                    var plan = PlanRllRoutine(model, symbols, prog.Name, r, scope, oldTag.Name, newName);
                    if (plan is not null) routinePlans.Add(plan);
                }
                else if (r.Type.Equals("ST", StringComparison.OrdinalIgnoreCase))
                {
                    var plan = PlanStRoutine(model, symbols, prog.Name, r, scope, oldTag.Name, newName);
                    if (plan is not null) routinePlans.Add(plan);
                }
                else if (r.Type is "FBD" or "SFC")
                {
                    var graph = CrossReference.PlanGraphTagRename(model, prog.Name, r.Name, scope, oldTag.Name, newName);
                    if (graph is not null)
                        routinePlans.Add(new RoutineRenamePlan(prog.Name, r.Name, r.Type, [], [], graph, null, null));
                }
            }
        }

        // 找出指向 oldTag 的别名标签
        var aliasPlans = new List<AliasRenamePlan>();
        foreach (var t in model.ControllerTags.Concat(model.Programs.SelectMany(pp => pp.Tags)))
        {
            if (string.IsNullOrWhiteSpace(t.AliasFor)) continue;
            var aProg = t.Scope == "Controller" ? null : t.Scope["Program:".Length..];
            var rewritten = RewriteAliasTarget(symbols, t.AliasFor, aProg, scope, oldTag.Name, newName);
            if (rewritten is not null && !string.Equals(rewritten, t.AliasFor, StringComparison.Ordinal))
                aliasPlans.Add(new AliasRenamePlan(t.Scope, t.Name, t.AliasFor, rewritten));
        }

        return new TagRenamePlan(oldTag.Name, newName, scope, program, routinePlans, aliasPlans);
    }

    static RoutineRenamePlan? PlanRllRoutine(ProjectModel model, Symbols symbols, string progName, RoutineDef r,
        string targetScope, string oldName, string newName)
    {
        var edits = new List<RungRenameEdit>();
        var updatedTexts = new List<string>(r.Rungs.Count);
        foreach (var rung in r.Rungs)
        {
            var after = RewriteRllRung(model, symbols, progName, r.Name, rung.Text, targetScope, oldName, newName);
            if (after != rung.Text)
                edits.Add(new RungRenameEdit(rung.Number, rung.Text, after));
            updatedTexts.Add(after);
        }
        return edits.Count == 0 ? null : new RoutineRenamePlan(progName, r.Name, "RLL", edits, [], null, updatedTexts, null);
    }

    /// <summary>在 RLL 梯级文本中，仅替换词法+作用域精确匹配目标标签的标识符（包含深层数组/动态下标）。</summary>
    internal static string RewriteRllRung(ProjectModel model, Symbols symbols, string progName, string routineName,
        string rungText, string targetScope, string oldName, string newName)
    {
        var offsets = new HashSet<int>();
        // 扫描所有 指令名(参数1, 参数2, ...) 的每个参数切片，拿到在 rungText 中的精确偏移
        foreach (var (mnemonic, opIndex, opStart, opText) in EnumerateRllOperands(rungText))
        {
            if (InstructionCatalog.IsNameOperand(mnemonic, opIndex) ||
                InstructionCatalog.IsOption(mnemonic, opIndex, opText))
                continue;
            ReferenceScan.GraphOperand(opText, 0, symbols, use =>
            {
                if (use.RoutineTarget || use.Path.NameToken is not { } tok) return;
                if (!ProjectModel.Cmp.Equals(tok.Text, oldName)) return;
                var resolved = symbols.Resolve(use.Path, progName, null);
                if (!ProjectModel.Cmp.Equals(resolved.Scope, targetScope)) return;
                CheckShadowing(model, progName, routineName, targetScope, newName);
                offsets.Add(opStart + tok.Start);
            }, mnemonic, 'r');
        }
        if (offsets.Count == 0) return rungText;
        var result = rungText;
        foreach (var off in offsets.OrderDescending())
            result = result[..off] + newName + result[(off + oldName.Length)..];
        return result;
    }

    static IEnumerable<(string Mnemonic, int OpIndex, int OpStart, string OpText)> EnumerateRllOperands(string text)
    {
        int i = 0;
        int n = text.Length;
        while (i < n)
        {
            if (LogicTokens.IsNameStart(text[i]))
            {
                int nameStart = i;
                while (i < n && LogicTokens.IsNamePart(text[i])) i++;
                string mnemonic = text[nameStart..i];
                if (i < n && text[i] == '(')
                {
                    i++; // skip '('
                    int opIndex = 0;
                    int opStart = i;
                    int parenDepth = 0;
                    int bracketDepth = 0;
                    while (i < n)
                    {
                        char c = text[i];
                        if (c is '\'' or '"')
                        {
                            LogicTokens.SkipString(text, ref i);
                            continue;
                        }
                        if (c == '(') parenDepth++;
                        else if (c == ')')
                        {
                            if (parenDepth == 0 && bracketDepth == 0)
                            {
                                var slice = text[opStart..i];
                                if (!string.IsNullOrWhiteSpace(slice))
                                    yield return (mnemonic, opIndex, opStart, slice);
                                i++;
                                break;
                            }
                            if (parenDepth > 0) parenDepth--;
                        }
                        else if (c == '[') bracketDepth++;
                        else if (c == ']' && bracketDepth > 0) bracketDepth--;
                        else if (c == ',' && parenDepth == 0 && bracketDepth == 0)
                        {
                            var slice = text[opStart..i];
                            yield return (mnemonic, opIndex, opStart, slice);
                            opIndex++;
                            opStart = i + 1;
                        }
                        i++;
                    }
                    continue;
                }
            }
            else if (text[i] is '\'' or '"')
            {
                LogicTokens.SkipString(text, ref i);
                continue;
            }
            i++;
        }
    }

    static RoutineRenamePlan? PlanStRoutine(ProjectModel model, Symbols symbols, string progName, RoutineDef r,
        string targetScope, string oldName, string newName)
    {
        if (r.Lines.Count == 0) return null;
        var lineOffsets = new Dictionary<int, HashSet<int>>();
        var starts = new int[r.Lines.Count];
        int acc = 0;
        for (int i = 0; i < r.Lines.Count; i++)
        {
            starts[i] = acc;
            acc += r.Lines[i].Text.Length + 1;
        }
        int LineIndexAt(int offset)
        {
            var idx = Array.BinarySearch(starts, offset);
            return idx >= 0 ? idx : ~idx - 1;
        }

        ReferenceScan.St(r.Lines, symbols, use =>
        {
            if (use.RoutineTarget || use.Path.NameToken is not { } tok) return;
            if (!ProjectModel.Cmp.Equals(tok.Text, oldName)) return;
            var resolved = symbols.Resolve(use.Path, progName, null);
            if (!ProjectModel.Cmp.Equals(resolved.Scope, targetScope)) return;
            CheckShadowing(model, progName, r.Name, targetScope, newName);
            int li = LineIndexAt(tok.Start);
            int inLine = tok.Start - starts[li];
            if (!lineOffsets.TryGetValue(li, out var set)) lineOffsets[li] = set = [];
            set.Add(inLine);
        }, syntax: null);

        if (lineOffsets.Count == 0) return null;

        var edits = new List<StLineRenameEdit>();
        var updatedLines = new List<string>(r.Lines.Count);
        for (int i = 0; i < r.Lines.Count; i++)
        {
            var before = r.Lines[i].Text;
            if (lineOffsets.TryGetValue(i, out var offs))
            {
                var after = before;
                foreach (var off in offs.OrderDescending())
                    after = after[..off] + newName + after[(off + oldName.Length)..];
                edits.Add(new StLineRenameEdit(r.Lines[i].Number, before, after));
                updatedLines.Add(after);
            }
            else
            {
                updatedLines.Add(before);
            }
        }
        return edits.Count == 0 ? null : new RoutineRenamePlan(progName, r.Name, "ST", [], edits, null, null, updatedLines);
    }

    static string? RewriteAliasTarget(Symbols symbols, string aliasFor, string? aliasProgram,
        string targetScope, string oldName, string newName)
    {
        var offsets = new HashSet<int>();
        ReferenceScan.GraphOperand(aliasFor, 0, symbols, use =>
        {
            if (use.RoutineTarget || use.Path.NameToken is not { } tok) return;
            if (!ProjectModel.Cmp.Equals(tok.Text, oldName)) return;
            var resolved = symbols.Resolve(use.Path, aliasProgram, null);
            if (!ProjectModel.Cmp.Equals(resolved.Scope, targetScope)) return;
            offsets.Add(tok.Start);
        }, "ALIAS", 'b');
        if (offsets.Count == 0) return null;
        var after = aliasFor;
        foreach (var off in offsets.OrderDescending())
            after = after[..off] + newName + after[(off + oldName.Length)..];
        return after;
    }

    static void CheckShadowing(ProjectModel model, string progName, string routineName, string targetScope, string newName)
    {
        if (targetScope == "Controller" &&
            model.FindProgram(progName)?.Tags.Any(t => ProjectModel.Cmp.Equals(t.Name, newName)) == true)
            throw new ArgumentException($"{progName}/{routineName} 中程序标签 {newName} 会遮蔽改名后的控制器标签");
    }

    /// <summary>
    /// 事务化执行重命名：
    /// 1. 写入前拍摄整工程快照 + 保存受影响对象的原始片段；
    /// 2. 依次执行：建新标签 → 更新例程 → 更新别名 → 删旧标签；
    /// 3. 任意步骤失败时自动逆序回滚并校验与改名前一致，若原地回滚失败则重载整工程快照。
    /// </summary>
    public static async Task ExecuteTransactionalAsync(
        ProjectModel model,
        TagRenamePlan plan,
        ITagRenameBackend backend)
    {
        // 1) 写入前全量快照 & 受影响对象备份
        var fullSnapshot = await backend.CaptureFullSnapshotAsync();
        var oldTagXml = await backend.ExportTagAsync(plan.OldName, plan.Program);
        var routineBackups = new List<(string Program, string Routine, string Xml)>();
        foreach (var rp in plan.Routines)
            routineBackups.Add((rp.Program, rp.Routine, await backend.ExportRoutineAsync(rp.Program, rp.Routine)));

        bool newTagCreated = false;
        var modifiedRoutines = new List<(string Program, string Routine, string Xml)>();
        var modifiedAliases = new List<AliasRenamePlan>();
        bool oldTagDeleted = false;

        try
        {
            // Step 1: 复制旧标签定义到新名
            var td = XDocument.Parse(oldTagXml, LoadOptions.PreserveWhitespace);
            var tel = td.Descendants("Tag").First(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), plan.OldName));
            tel.SetAttributeValue("Name", plan.NewName);
            if ((string?)td.Root?.Attribute("TargetName") is not null)
                td.Root!.SetAttributeValue("TargetName", plan.NewName);
            await backend.ImportTagXmlAsync(td.ToString(SaveOptions.DisableFormatting));
            newTagCreated = true;

            // Step 2: 更新受影响的例程
            for (int i = 0; i < plan.Routines.Count; i++)
            {
                var rp = plan.Routines[i];
                var rDef = model.FindRoutine(rp.Program, rp.Routine)!;
                if (rp.RoutineType == "RLL")
                {
                    var rungs = rDef.Rungs.Select((g, idx) => (rp.UpdatedRungTexts![idx], g.Comment)).ToList();
                    await backend.UpdateRllRoutineAsync(rp.Program, rp.Routine, rDef.Description, rungs);
                }
                else if (rp.RoutineType == "ST")
                {
                    await backend.UpdateStRoutineAsync(rp.Program, rp.Routine, rDef.Description, rp.UpdatedStLines!);
                }
                else if (rp.GraphRename is not null)
                {
                    await backend.UpdateGraphRoutineAsync(rp.Program, rp.Routine, rp.RoutineType, rp.GraphRename.Content);
                }
                modifiedRoutines.Add(routineBackups[i]);
            }

            // Step 3: 更新指向 oldTag 的别名
            foreach (var a in plan.Aliases)
            {
                var aProg = a.Scope == "Controller" ? null : a.Scope["Program:".Length..];
                await backend.UpdateAliasAsync(a.Name, aProg, a.NewAlias);
                modifiedAliases.Add(a);
            }

            // Step 4: 删除旧标签
            await backend.DeleteTagAsync(plan.OldName, plan.Program);
            oldTagDeleted = true;
        }
        catch (Exception ex)
        {
            // 事务回滚：先原地逆序补偿，再核对；补偿失败则整工程快照重载
            try
            {
                if (oldTagDeleted)
                    await backend.ImportTagXmlAsync(oldTagXml);

                for (int i = modifiedAliases.Count - 1; i >= 0; i--)
                {
                    var a = modifiedAliases[i];
                    var aProg = a.Scope == "Controller" ? null : a.Scope["Program:".Length..];
                    await backend.UpdateAliasAsync(a.Name, aProg, a.OldAlias);
                }

                for (int i = modifiedRoutines.Count - 1; i >= 0; i--)
                    await backend.ImportRoutineXmlAsync(modifiedRoutines[i].Xml);

                if (newTagCreated)
                    await backend.DeleteTagAsync(plan.NewName, plan.Program);
            }
            catch (Exception compEx)
            {
                try
                {
                    await backend.ReloadSnapshotAsync(fullSnapshot);
                }
                catch (Exception reloadEx)
                {
                    throw new InvalidOperationException(
                        $"RenameTag 中途失败（{ex.Message}），原地回滚失败（{compEx.Message}），快照重载也失败（{reloadEx.Message}）。改名前快照：{fullSnapshot}", ex);
                }
                throw new InvalidOperationException(
                    $"RenameTag 中途失败（{ex.Message}），已通过整工程快照自动回滚到改名前状态。", ex);
            }

            // 核对回滚后工程与改名前是否一致（若支持文件快照）
            if (File.Exists(fullSnapshot))
            {
                try
                {
                    var afterRollback = await backend.CaptureFullSnapshotAsync();
                    if (File.Exists(afterRollback))
                    {
                        var cmp = ProjectComparer.Compare(ProjectModel.Load(fullSnapshot), ProjectModel.Load(afterRollback), limit: 5, includeMetadata: false);
                        if (!cmp.Same)
                            await backend.ReloadSnapshotAsync(fullSnapshot);
                    }
                }
                catch
                {
                    await backend.ReloadSnapshotAsync(fullSnapshot);
                }
            }

            throw new InvalidOperationException(
                $"RenameTag 中途失败（{ex.Message}），已自动回滚到改名前状态，工程未产生残留变更。", ex);
        }
    }
}
