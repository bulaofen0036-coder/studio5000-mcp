// 真编译器二分定位（SDK Build 失败只给错误码、不给位置，靠它补）。
// 安全设计：绝不动常驻工程。先把当前内存状态 SaveAs 成 L5X（实测不改变工作路径），再作为第二个工程打开（实测同进程可开两个），
// 所有「清空例程 / 梯级换 NOP」都在这个副本上做，结束直接关掉副本。常驻工程里的未保存改动不受任何影响。
// 判据：只有「编译失败且错误码与原错误相同」才算复现；换出别的错误码记为 other（中和改变了语义），不当作复现。
using System.Diagnostics;
using System.Xml.Linq;
using RockwellAutomation.LogixDesigner;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace AbMcp.Server;

public sealed class Locator(Session s, RequestedBuildTarget target, int maxBuilds)
{
    int _builds;
    readonly List<string> _trace = new();
    readonly Dictionary<string, XElement> _orig = new(StringComparer.OrdinalIgnoreCase);   // key = 程序/例程，值 = 副本里该例程的原始 XML（局部导出，无格式空白）
    readonly Dictionary<string, string> _state = new(StringComparer.OrdinalIgnoreCase);
    LogixProject? _copy;
    string _controller = "", _rev = "37.00";
    string? _code;
    bool _sawOther;

    /// <summary>编译。返回 null=通过；返回报错文本=编译失败（OperationFailedException）。SDK 本身没执行（OperationNotPerformed 等）照常抛出。</summary>
    public static async Task<string?> TryBuild(LogixProject p, RequestedBuildTarget t)
    {
        try { await p.BuildAsync(t); return null; }
        catch (OperationFailedException e) { return e.Message; }
        catch (AggregateException a) when (a.InnerException is OperationFailedException f) { return f.Message; }
    }

    sealed class Budget : Exception { }

    enum Probe { Pass, Repro, Other }

    async Task<Probe> Build(string why)
    {
        if (_builds >= maxBuilds) throw new Budget();
        _builds++;
        var sw = Stopwatch.StartNew();
        var r = await TryBuild(_copy!, target);
        s.Events.Take();
        var code = r is null ? null : Tool.SdkCode(r) ?? "UNKNOWN";
        var res = r is null ? Probe.Pass : code == _code ? Probe.Repro : Probe.Other;
        if (res == Probe.Other) _sawOther = true;
        _trace.Add($"#{_builds} {why} → {(r is null ? "通过" : code)}{(res == Probe.Other ? "（别的错误，不算复现）" : "")} ({sw.ElapsedMilliseconds}ms)");
        return res;
    }

    public async Task<object> RunAsync(string firstError)
    {
        if (s.AcquireLocatorSlot is { } acquire && !await acquire())
            return new { status = "project_busy", code = Tool.SdkCode(firstError),
                residentProjectTouched = false, note = "定位需要一个临时工程槽。请等待其他会话关闭工程后重试。" };
        var sw = Stopwatch.StartNew();
        _code = Tool.SdkCode(firstError) ?? "UNKNOWN";
        var m = await s.ModelAsync();
        _controller = m.ControllerName; _rev = m.SoftwareRevision.Length > 0 ? m.SoftwareRevision : "37.00";
        // 1. 副本
        var copyL5x = s.NewWorkFile("locate_copy");
        await s.RequireProject().SaveAsAsync(copyL5x, true);
        var openSw = Stopwatch.StartNew();
        try { _copy = await OpenLogixProjectAsync(copyL5x, s.Events); }
        finally { s.RecordProjectLoad?.Invoke(openSw.ElapsedMilliseconds); }
        s.Events.Take();
        _trace.Add($"打开定位副本 {openSw.ElapsedMilliseconds}ms（常驻工程不动）");
        string status = "inconclusive", scope = "unknown";
        object? aoiWhere = null;
        string? note = null, culprit = null; int? rungNumber = null; string? rungText = null, rungComment = null;
        var candidates = new List<object>();
        try
        {
            // 副本里先确认能复现
            if (await Build("副本原样") != Probe.Repro)
                throw new LocateStop("副本上没有复现原错误（错误可能与内存状态有关），无法定位。");
            foreach (var pr in m.Programs)
                foreach (var r in pr.Routines.Where(r => r.Type is "RLL" or "ST"))
                {
                    var k = pr.Name + "/" + r.Name;
                    _orig[k] = await ExportRoutine(pr.Name, r.Name);
                    _state[k] = "orig";
                }
            var changed = s.Changes.Where(x => x.Program is not null && x.Routine is not null).Select(x => x.Program + "/" + x.Routine)
                .Reverse().Distinct(StringComparer.OrdinalIgnoreCase).Where(_orig.ContainsKey).ToList();
            var order = changed.Concat(_orig.Keys.Where(k => !changed.Contains(k, StringComparer.OrdinalIgnoreCase))).ToList();

            // 2. 全部中和：低端点
            foreach (var k in order) await Set(k, "neutral");
            var low = await Build("全部例程中和");
            if (low == Probe.Repro)
            {
                scope = "not-in-routine-logic";
                note = "把全部程序例程清空（仅保留 SBR/RET/LBL 梯级）后仍是同一个错误：错误多半在标签（别名/数组/初值）、UDT、AOI 内部、模块配置，或保留下来的 SBR/RET/LBL 梯级里。看 staticDiagnostics。";
                // 3'. AOI 级：逐个清空 AOI 逻辑，二分找最小复现前缀
                var aoiNames = m.Aois.Where(a => !a.Protected).Select(a => a.Name).ToList();
                if (aoiNames.Count > 0)
                {
                    foreach (var n in aoiNames) { _aoiOrig[n] = await ExportAoi(n); _aoiState[n] = "orig"; }
                    foreach (var n in aoiNames) await SetAoi(n, "neutral");
                    var aLow = await Build("全部例程 + 全部 AOI 逻辑中和");
                    if (aLow == Probe.Repro) { note = "例程和 AOI 逻辑全部清空仍复现：错误在标签（数组维度/初值/别名）、UDT、AOI 参数或本地标签定义、模块配置。"; throw new LocateStop(null); }
                    int alo = 0, ahi = aoiNames.Count;
                    while (ahi - alo > 1)
                    {
                        int mid = (alo + ahi) / 2;
                        for (int i = 0; i < aoiNames.Count; i++) await SetAoi(aoiNames[i], i < mid ? "orig" : "neutral");
                        if (await Build($"恢复前 {mid}/{aoiNames.Count} 个 AOI 逻辑") == Probe.Repro) ahi = mid; else alo = mid;
                    }
                    var hitAoi = aoiNames[ahi - 1];
                    scope = "aoi-logic"; status = _sawOther ? "candidate" : "confirmed";
                    note = $"错误在 AOI {hitAoi} 的逻辑里（清空它之前的 AOI 都原样时，加回它就复现）。";

                    foreach (var aoiRoutine in _aoiOrig[hitAoi].Elements("Routines").Elements("Routine").Where(r => (string?)r.Attribute("Type") == "RLL"))
                    {
                        var routineName = (string)aoiRoutine.Attribute("Name")!;
                        var originalRungs = aoiRoutine.Elements("RLLContent").Elements("Rung").ToList();
                        if (originalRungs.Count == 0) continue;
                        await SetAoi(hitAoi, $"rll:{routineName}:0");
                        if (await Build($"{hitAoi}/{routineName} RLL 全部中和") == Probe.Repro) break;
                        await SetAoi(hitAoi, $"rll:{routineName}:{originalRungs.Count}");
                        if (await Build($"{hitAoi}/{routineName} RLL 原样复现") != Probe.Repro) continue;
                        int rlo = 0, rhi = originalRungs.Count;
                        while (rhi - rlo > 1)
                        {
                            int mid = (rlo + rhi) / 2;
                            await SetAoi(hitAoi, $"rll:{routineName}:{mid}");
                            if (await Build($"{hitAoi}/{routineName} 前 {mid} 梯级") == Probe.Repro) rhi = mid; else rlo = mid;
                        }
                        await SetAoi(hitAoi, $"rll:{routineName}:{rhi - 1}");
                        var rBefore = await Build("AOI 梯级命中前相邻状态复测");
                        await SetAoi(hitAoi, $"rll:{routineName}:{rhi}");
                        var rAfter = await Build("AOI 梯级命中后相邻状态复测");
                        var hitRung = originalRungs[rhi - 1];
                        var hitNumber = (int?)hitRung.Attribute("Number") ?? rhi - 1;
                        scope = "aoi-rung";
                        status = rBefore != Probe.Repro && rAfter == Probe.Repro ? (_sawOther ? "candidate" : "confirmed") : "inconclusive";
                        aoiWhere = new { aoi = hitAoi, routine = routineName, type = "RLL", rung = hitNumber,
                            rungText = hitRung.Element("Text")?.Value, rungComment = hitRung.Element("Comment")?.Value };
                        candidates.Add(aoiWhere);
                        note = $"AOI {hitAoi}/{routineName} 第 {hitNumber} 梯级复现原编译错误。";
                        throw new LocateStop(null);
                    }
                    await SetAoi(hitAoi, "orig");
                    object? stHit = null;
                    // AOI 的 ST 逻辑：按行前缀二分（截到第 k 行，未闭合的 IF/CASE/FOR/WHILE/REPEAT 自动补 END_*）
                    var logic = _aoiOrig[hitAoi].Elements("Routines").Elements("Routine").FirstOrDefault(r => (string?)r.Attribute("Name") == "Logic" && (string?)r.Attribute("Type") == "ST");
                    if (logic is not null)
                    {
                        var stLines = logic.Element("STContent")!.Elements("Line").Select(l => l.Value).ToList();
                        var cuts = StCuts(stLines);
                        if (cuts.Count > 1)
                        {
                            int clo = 0, chi = cuts.Count;   // 不变量：前 cuts[clo-1] 行通过（clo=0 表示空），前 cuts[chi-1] 行复现
                            while (chi - clo > 1)
                            {
                                int mid = (clo + chi) / 2;
                                await SetAoi(hitAoi, "st:" + cuts[mid - 1]);
                                if (await Build($"{hitAoi} 只保留前 {cuts[mid - 1]}/{stLines.Count} 行") == Probe.Repro) chi = mid; else clo = mid;
                            }
                            int from = clo >= 1 ? cuts[clo - 1] : 0, to = cuts[chi - 1];
                            stHit = new { lines = $"{from}..{to - 1}", text = stLines.Skip(from).Take(Math.Min(to - from, 20)) };
                            note += $" 出错的 ST 行 {from}..{to - 1}：{string.Join(" ⏎ ", stLines.Skip(from).Take(Math.Min(to - from, 3)).Select(x => x.Trim()))}";
                        }
                    }
                    candidates.Add(new { aoi = hitAoi, st = stHit, staticDiagnostics = AbMcp.Analysis.StaticChecker.Check(m, new AbMcp.Analysis.CheckScope(Aoi: hitAoi)).Diagnostics.Take(20) });
                }
                throw new LocateStop(null);
            }
            if (low == Probe.Other) note = "全部中和后出现别的错误，例程级二分结论只作候选。";

            // 3. 例程级：最小复现前缀
            int lo = 0, hi = order.Count;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) / 2;
                for (int i = 0; i < order.Count; i++) await Set(order[i], i < mid ? "orig" : "neutral");
                if (await Build($"恢复前 {mid}/{order.Count} 个例程") == Probe.Repro) hi = mid; else lo = mid;
            }
            culprit = order[hi - 1];
            // 相邻状态复测：前缀 hi-1 不复现、前缀 hi 复现
            for (int i = 0; i < order.Count; i++) await Set(order[i], i < hi - 1 ? "orig" : "neutral");
            var before = await Build($"复测：前 {hi - 1} 个例程（不含 {culprit}）");
            await Set(culprit, "orig");
            var with = await Build($"复测：再加回 {culprit}");
            if (before == Probe.Repro || with != Probe.Repro)
            {
                status = "inconclusive"; scope = "routine-interaction";
                note = $"复测不稳定（不含={before}，含={with}）：错误可能由多个例程共同引起（JSR 参数与 SBR 不一致、重复输出等）。候选例程 {culprit}。";
                candidates.Add(new { routine = culprit });
                throw new LocateStop(null);
            }
            var ce = _orig[culprit];
            if ((string?)ce.Attribute("Type") == "ST")
            {
                scope = "st-routine"; status = _sawOther ? "candidate" : "confirmed";
                throw new LocateStop(null);
            }
            // 4. 梯级级：前 a 条原样、其余 NOP
            var rungs = ce.Elements("RLLContent").Elements("Rung").ToList();
            await Set(culprit, "partial:0");
            var g0 = await Build($"{culprit} 全部梯级换 NOP");
            if (g0 == Probe.Repro)
            {
                scope = "routine"; status = "candidate";
                note = $"{culprit} 的梯级全换成 NOP 仍复现：错误在保留的 SBR/RET/LBL 梯级，或与例程本身属性有关。";
                throw new LocateStop(null);
            }
            int a = 0, b = rungs.Count;
            while (b - a > 1)
            {
                int mid = (a + b) / 2;
                await Set(culprit, "partial:" + mid);
                if (await Build($"{culprit} 只保留前 {mid}/{rungs.Count} 条梯级") == Probe.Repro) b = mid; else a = mid;
            }
            // 相邻复测
            await Set(culprit, "partial:" + (b - 1));
            var rb = await Build($"复测：前 {b - 1} 条");
            await Set(culprit, "partial:" + b);
            var ra = await Build($"复测：前 {b} 条");
            var hit = rungs[b - 1];
            rungNumber = int.TryParse((string?)hit.Attribute("Number"), out var rn) ? rn : b - 1;
            rungText = hit.Element("Text")?.Value.Trim();
            rungComment = hit.Element("Comment")?.Value.Trim();
            scope = "rung";
            status = rb != Probe.Repro && ra == Probe.Repro ? (_sawOther ? "candidate" : "confirmed") : "inconclusive";
            if (_sawOther) note = (note is null ? "" : note + " ") + "二分过程中出现过别的错误码（把梯级换成 NOP 改变了语义），结果作候选，建议对照静态诊断。";
        }
        catch (Budget) { note = $"达到编译次数上限 {maxBuilds}，定位未完成。"; status = "incomplete"; }
        catch (LocateStop st) { if (st.Message.Length > 0 && st.Reason is not null) { note = st.Reason; status = "failed"; } }
        finally
        {
            try { _copy?.Dispose(); } catch { }
            _copy = null;
            try { File.Delete(copyL5x); File.Delete(Path.ChangeExtension(copyL5x, ".ACD")); } catch { }
        }
        object? where = null;
        if (culprit is not null)
        {
            var parts = culprit.Split('/');
            var diags = AbMcp.Analysis.StaticChecker.Check(m, new AbMcp.Analysis.CheckScope(parts[0], parts[1])).Diagnostics;
            where = new
            {
                program = parts[0], routine = parts[1], type = (string?)_orig[culprit].Attribute("Type"),
                rung = rungNumber, rungText, rungComment, staticDiagnosticsInRoutine = diags.Take(20),
            };
        }
        return new { code = _code, status, scope, culprit = aoiWhere ?? where, candidates = candidates.Count > 0 ? candidates : null, note, builds = _builds, ms = sw.ElapsedMilliseconds, trace = _trace, residentProjectTouched = false };
    }

    sealed class LocateStop(string? reason) : Exception(reason ?? "") { public string? Reason => reason; }

    async Task<XElement> ExportRoutine(string program, string routine)
    {
        var file = s.NewWorkFile("loc_x");
        await _copy!.PartialExportToXmlFileAsync(Ops.RoutineXPath(program, routine), file);
        var r = Ops.PickRoutine(XDocument.Load(file), routine);   // 不保留空白：ST 行只剩 CDATA 内容
        File.Delete(file);
        return new XElement(r);
    }

    /// <summary>orig / neutral（RLL 只留 SBR/RET/LBL 梯级，ST 清空）/ partial:n（前 n 条原样，其余 NOP，SBR/RET/LBL 保留）。</summary>
    async Task Set(string key, string state)
    {
        if (_state[key] == state) return;
        var r = new XElement(_orig[key]);
        r.SetAttributeValue("Use", "Target");
        var type = (string?)r.Attribute("Type");
        if (state == "neutral" && type == "RLL")
        {
            var content = r.Element("RLLContent");
            if (content is not null)
            {
                var keep = content.Elements("Rung").Where(g => Keep(g.Element("Text")?.Value)).ToList();
                content.RemoveNodes();
                int n = 0;
                foreach (var g in keep) { g.SetAttributeValue("Number", n++); content.Add(g); }
            }
        }
        else if (state == "neutral" && type == "ST")
        {
            r.Element("STContent")?.Remove();
            r.Add(new XElement("STContent", new XElement("Line", new XAttribute("Number", 0), new XCData(""))));
        }
        else if (state.StartsWith("partial:"))
        {
            int keepN = int.Parse(state["partial:".Length..]), i = 0;
            foreach (var g in r.Elements("RLLContent").Elements("Rung"))
                if (i++ >= keepN && !Keep(g.Element("Text")?.Value)) g.Element("Text")?.ReplaceNodes(new XCData("NOP();"));
        }
        _state[key] = "?" + state;   // 先记「尝试过修改」，导入失败也知道它可能已变
        var parts = key.Split('/');
        var doc = new XDocument(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement("RSLogix5000Content", new XAttribute("SchemaRevision", "1.0"), new XAttribute("SoftwareRevision", _rev),
                new XAttribute("TargetType", "Controller"), new XAttribute("ContainsContext", "true"),
                new XElement("Controller", new XAttribute("Use", "Context"), new XAttribute("Name", _controller),
                    new XElement("Programs", new XAttribute("Use", "Context"),
                        new XElement("Program", new XAttribute("Use", "Context"), new XAttribute("Name", parts[0]),
                            new XElement("Routines", new XAttribute("Use", "Context"), r))))));
        var file = s.NewWorkFile("loc");
        L5xBuilder.Save(doc, file);
        await _copy!.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
        s.Events.Take();
        _state[key] = state;
        try { File.Delete(file); } catch { }
    }

    readonly Dictionary<string, XElement> _aoiOrig = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> _aoiState = new(StringComparer.OrdinalIgnoreCase);

    async Task<XElement> ExportAoi(string name)
    {
        var file = s.NewWorkFile("loc_aoi");
        await _copy!.PartialExportToXmlFileAsync($"Controller/AddOnInstructionDefinitions/AddOnInstructionDefinition[@Name='{name}']", file);
        var a = XDocument.Load(file).Descendants("AddOnInstructionDefinition").First(x => string.Equals((string?)x.Attribute("Name"), name, StringComparison.OrdinalIgnoreCase));
        File.Delete(file);
        return new XElement(a);
    }

    /// <summary>orig / neutral（AOI 的全部例程清空：ST 一行空、RLL 无梯级）。</summary>
    async Task SetAoi(string name, string state)
    {
        if (_aoiState[name] == state) return;
        var a = new XElement(_aoiOrig[name]);
        a.SetAttributeValue("Use", "Target");
        if (state.StartsWith("rll:"))
        {
            var parts = state.Split(':'); var targetRoutine = parts[1]; var keep = int.Parse(parts[2]);
            foreach (var routine in a.Elements("Routines").Elements("Routine"))
            {
                if ((string?)routine.Attribute("Type") == "ST")
                {
                    routine.Element("STContent")?.ReplaceNodes(new XElement("Line", new XAttribute("Number", 0), new XCData(";")));
                    continue;
                }
                if ((string?)routine.Attribute("Type") != "RLL") continue;
                var rungs = routine.Elements("RLLContent").Elements("Rung").ToList();
                for (int i = 0; i < rungs.Count; i++)
                {
                    if ((string?)routine.Attribute("Name") == targetRoutine && i < keep) continue;
                    var text = rungs[i].Element("Text")!;
                    if (System.Text.RegularExpressions.Regex.IsMatch(text.Value, @"\b(SBR|RET|LBL)\s*\(")) continue;
                    text.ReplaceNodes(new XCData("NOP();"));
                }
            }
        }
        else if (state.StartsWith("st:"))
        {
            // 只保留 Logic 例程的前 n 行（n 是顶层语句块的结束行），其余删掉
            int keepN = int.Parse(state[3..]);
            var lg = a.Elements("Routines").Elements("Routine").First(r => (string?)r.Attribute("Name") == "Logic");
            var ls = lg.Element("STContent")!.Elements("Line").ToList();
            var closers = StClosers(ls.Take(keepN).Select(l => l.Value).ToList());
            for (int i = keepN; i < ls.Count; i++) ls[i].Remove();
            int no = keepN;
            foreach (var c in closers) lg.Element("STContent")!.Add(new XElement("Line", new XAttribute("Number", no++), new XCData(c)));
            if (keepN == 0 && closers.Count == 0) lg.Element("STContent")!.Add(new XElement("Line", new XAttribute("Number", 0), new XCData("")));
        }
        else if (state == "neutral")
            foreach (var r in a.Elements("Routines").Elements("Routine"))
            {
                if ((string?)r.Attribute("Type") == "ST") { r.Element("STContent")?.Remove(); r.Add(new XElement("STContent", new XElement("Line", new XAttribute("Number", 0), new XCData("")))); }
                else r.Element("RLLContent")?.RemoveNodes();
            }
        _aoiState[name] = "?" + state;
        var doc = new XDocument(new XDeclaration("1.0", "UTF-8", "yes"),
            new XElement("RSLogix5000Content", new XAttribute("SchemaRevision", "1.0"), new XAttribute("SoftwareRevision", _rev),
                new XAttribute("TargetType", "Controller"), new XAttribute("ContainsContext", "true"),
                new XElement("Controller", new XAttribute("Use", "Context"), new XAttribute("Name", _controller),
                    new XElement("AddOnInstructionDefinitions", new XAttribute("Use", "Context"), a))));
        var file = s.NewWorkFile("loc_aoi_in");
        L5xBuilder.Save(doc, file);
        await _copy!.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
        s.Events.Take();
        _aoiState[name] = state;
        try { File.Delete(file); } catch { }
    }

    static readonly System.Text.RegularExpressions.Regex StTok = new(@"\b(END_IF|END_CASE|END_FOR|END_WHILE|END_REPEAT|IF|CASE|FOR|WHILE|REPEAT)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    static string StStrip(string l) => System.Text.RegularExpressions.Regex.Replace(l, @"//.*$|\(\*.*?\*\)|'[^']*'", "");

    /// <summary>可截断的行号（前缀长度）：该行以 ; / THEN / DO / ELSE / REPEAT 结尾，且不是 CASE 的 OF 行或选择标签行。</summary>
    internal static List<int> StCuts(IReadOnlyList<string> lines)
    {
        var cuts = new List<int>();
        for (int i = 0; i < lines.Count; i++)
        {
            var t = StStrip(lines[i]).Trim();
            if (t.Length == 0) continue;
            var u = t.ToUpperInvariant();
            if (u.EndsWith(" OF") || System.Text.RegularExpressions.Regex.IsMatch(t, @"^[^;]*:\s*$")) continue;
            if (u.EndsWith(";") || u.EndsWith("THEN") || u.EndsWith(" DO") || u == "ELSE" || u == "REPEAT") cuts.Add(i + 1);
        }
        if (cuts.Count == 0 || cuts[^1] != lines.Count) cuts.Add(lines.Count);
        return cuts;
    }

    /// <summary>前缀里没闭合的结构 → 依次补的结束语句。</summary>
    internal static List<string> StClosers(IReadOnlyList<string> prefix)
    {
        var stack = new Stack<string>();
        foreach (var l in prefix)
            foreach (System.Text.RegularExpressions.Match m in StTok.Matches(StStrip(l)))
            {
                var k = m.Value.ToUpperInvariant();
                if (k.StartsWith("END_")) { if (stack.Count > 0) stack.Pop(); }
                else stack.Push(k);
            }
        return stack.Select(k => k switch { "IF" => "END_IF;", "CASE" => "END_CASE;", "FOR" => "END_FOR;", "WHILE" => "END_WHILE;", _ => "UNTIL 1 END_REPEAT;" }).ToList();
    }

    static bool Keep(string? text)
    {
        if (text is null) return false;
        var t = text.ToUpperInvariant();
        return t.Contains("SBR(") || t.Contains("RET(") || t.Contains("LBL(");
    }
}
