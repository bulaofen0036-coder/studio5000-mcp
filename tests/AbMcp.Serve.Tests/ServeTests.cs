using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using AbMcp.Analysis;
using AbMcp.Server;
using AbMcp.Server.Serve;
using AbMcp.Server.Tools;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit;

public class ServeTests
{
    [Fact]
    public void ProjectLanguageLocalizesDocumentationWithoutChangingFbdSheetsOrSfcLogic()
    {
        var controller = XElement.Parse("""
            <Controller CurrentProjectLanguage="zh-CN" DefaultProjectLanguage="en-US">
              <Description><![CDATA[Project documentation]]></Description>
              <Tags><Tag Name="Trigger"><Description><LocalizedDescription Lang="en-US">Trigger</LocalizedDescription>
                <LocalizedDescription Lang="zh-CN">触发</LocalizedDescription></Description></Tag></Tags>
              <AddOnInstructionDefinitions><AddOnInstructionDefinition Name="Aoi">
                <RevisionNote><![CDATA[Revision metadata]]></RevisionNote>
              </AddOnInstructionDefinition></AddOnInstructionDefinitions>
              <Programs><Program Name="Demo"><Routines>
                <Routine Name="Diagram" Type="FBD"><Description><![CDATA[Diagram documentation]]></Description>
                  <FBDContent><Sheet Number="1"><Description><![CDATA[Input]]></Description><IRef ID="1" Operand="Input"/></Sheet>
                  <Sheet Number="2"><Description><![CDATA[Output]]></Description><ORef ID="2" Operand="Output"/></Sheet></FBDContent>
                </Routine>
                <Routine Name="Chart" Type="SFC"><Description><![CDATA[Chart documentation]]></Description><SFCContent>
                  <Step ID="1" Operand="Initial"><Action ID="2" Operand="OnStep"><Body><STContent>
                    <Line Number="0"><![CDATA[Output := Input;]]></Line></STContent></Body></Action></Step>
                  <Transition ID="3" Operand="Ready"><Condition><STContent>
                    <Line Number="0"><![CDATA[Input > 0]]></Line></STContent></Condition></Transition>
                </SFCContent></Routine>
                <Routine Name="Ladder" Type="RLL"><RLLContent><Rung Number="0"><Comment>Rung documentation</Comment></Rung></RLLContent></Routine>
              </Routines></Program></Programs>
            </Controller>
            """);
        var fbd = controller.Descendants("FBDContent").Single();
        var sfc = controller.Descendants("SFCContent").Single();
        var existing = controller.Descendants("Tag").Single().Element("Description")!;
        var revision = controller.Descendants("RevisionNote").Single();
        var originalFbd = new XElement(fbd);
        var originalSfc = new XElement(sfc);
        var originalExisting = new XElement(existing);
        var originalRevision = new XElement(revision);

        LocalizationTools.LocalizeProjectDocuments(controller, "en-US");

        Assert.True(XNode.DeepEquals(originalFbd, fbd));
        Assert.True(XNode.DeepEquals(originalSfc, sfc));
        Assert.True(XNode.DeepEquals(originalExisting, existing));
        Assert.True(XNode.DeepEquals(originalRevision, revision));
        Assert.Equal("Project documentation", controller.Element("Description")!.Element("LocalizedDescription")!.Value);
        Assert.Equal(new[] { "Diagram documentation", "Chart documentation" }, controller.Descendants("Routine")
            .Elements("Description").Elements("LocalizedDescription").Select(e => e.Value));
        var comment = controller.Descendants("LocalizedComment").Single();
        Assert.Equal("en-US", (string?)comment.Attribute("Lang"));
        Assert.Equal("Rung documentation", comment.Value);
    }

    [Fact]
    public async Task FifoSerializesClientsAndSurvivesFaults()
    {
        await using var queue = new FifoExecutor();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<int>();
        var a = queue.Enqueue(async () => { order.Add(1); entered.SetResult(); await release.Task; return null; }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var b = queue.Enqueue(() => { order.Add(2); throw new UserError("intentional sentinel"); }, default);
        var c = queue.Enqueue(() => { order.Add(3); return Task.FromResult<object?>("last"); }, default);
        Assert.Equal(2, queue.Queued);
        Assert.False(c.IsCompleted);
        release.SetResult();
        await a;
        await Assert.ThrowsAsync<UserError>(() => b);
        Assert.Equal("last", await c);
        Assert.Equal(new[] { 1, 2, 3 }, order);
    }

    [Fact]
    public async Task TimeoutNeverReleasesExecutingSdkCall()
    {
        await using var queue = new FifoExecutor();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var active = queue.Enqueue(async () => { entered.SetResult(); await release.Task; return null; }, cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(cancel.Token));
        var next = queue.Enqueue(() => Task.FromResult<object?>(123), default);
        Assert.False(next.IsCompleted);
        Assert.True(queue.Running);
        release.SetResult();
        await active;
        Assert.Equal(123, await next);
    }

    [Fact]
    public async Task CancelledQueuedWriteNeverExecutes()
    {
        await using var queue = new FifoExecutor();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = queue.Enqueue(async () => { entered.SetResult(); await release.Task; return null; }, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        bool mutated = false;
        using var cancel = new CancellationTokenSource();
        var write = queue.Enqueue(() => { mutated = true; return Task.FromResult<object?>(null); }, cancel.Token);
        cancel.Cancel(); release.SetResult();
        await first;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        Assert.False(mutated);
    }

    [Theory]
    [InlineData(-1)] [InlineData(0)] [InlineData(Wire.MaxBytes + 1)]
    public async Task RejectsInvalidFrameBeforeAllocatingPayload(int length)
    {
        var header = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, length);
        await Assert.ThrowsAsync<IOException>(() => Wire.ReadAsync<Request>(new MemoryStream(header)));
    }

    [Fact]
    public async Task FramingHandlesUnicodeAndDetectsTruncation()
    {
        using var stream = new MemoryStream();
        var req = new Request("r1", "call", "GetTag", new() { ["name"] = JsonSerializer.SerializeToElement("合成测试") });
        await Wire.WriteAsync(stream, req);
        stream.Position = 0;
        var decoded = await Wire.ReadAsync<Request>(stream);
        Assert.Equal("合成测试", decoded.Arguments!["name"].GetString());
        await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync<Request>(new MemoryStream(stream.ToArray()[..^1])));
    }

    [Fact]
    public void CatalogDoesNotAdvertiseInjectedSession()
    {
        var catalog = new ToolCatalog();
        var open = Assert.Single(catalog.Tools, t => t.Name == "OpenProject");
        Assert.False(open.InputSchema.GetProperty("properties").TryGetProperty("s", out _));
        Assert.Contains(catalog.Tools, t => t.Name == "ServerStatus");
    }

    [Fact]
    public void ServiceCatalogIncludesEveryInProcessMcpTool()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Session>();
        services.AddMcpServer().WithToolsFromAssembly(typeof(Session).Assembly);
        using var provider = services.BuildServiceProvider();
        var original = provider.GetServices<McpServerTool>().Select(t => t.ProtocolTool.Name).ToArray();
        Assert.Contains("OpenProject", original);
        var served = new ToolCatalog().Tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Empty(original.Except(served));
        var attributed = typeof(Session).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.IsDefined(typeof(McpServerToolAttribute), false))
            .Select(m => McpServerTool.Create(m, options: new() { Services = provider }).ProtocolTool.Name);
        Assert.Empty(attributed.Except(served));
    }

    [Fact]
    public async Task UnknownToolAndExtraArgumentsAreRejectedBeforeSdk()
    {
        var catalog = new ToolCatalog();
        await using var session = new Session();
        await Assert.ThrowsAsync<UserError>(() => catalog.InvokeAsync(session, "NoSuchTool", null));
        await Assert.ThrowsAsync<UserError>(() => catalog.InvokeAsync(session, "OpenProject", new() { ["bogus"] = JsonSerializer.SerializeToElement(1) }));
    }

    [Fact]
    public async Task Batch3CompareProjectsDispatchesThroughCatalogWithoutSdk()
    {
        await using var session = new Session();
        string left = session.NewWorkFile("left");
        string right = session.NewWorkFile("right");
        await File.WriteAllTextAsync(left,
            """<RSLogix5000Content><Controller Name="Probe" ProcessorType="5069-L330ER" /></RSLogix5000Content>""");
        await File.WriteAllTextAsync(right,
            """<RSLogix5000Content><Controller Name="Probe" ProcessorType="5069-L320ER" /></RSLogix5000Content>""");

        var result = await new ToolCatalog().InvokeAsync(session, "CompareProjects", new()
        {
            ["leftPath"] = JsonSerializer.SerializeToElement(left),
            ["rightPath"] = JsonSerializer.SerializeToElement(right),
        });

        Assert.NotEqual(true, result.IsError);
        using var payload = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Equal(1, payload.RootElement.GetProperty("result").GetProperty("totalDiffs").GetInt32());
    }

    [Fact]
    public async Task L5kOpenPreflightsExistingAcdBeforeCallingSdk()
    {
        await using var session = new Session();
        string source = session.NewWorkFile("input", ".L5K");
        string target = session.NewWorkFile("output", ".ACD");
        await File.WriteAllTextAsync(source, "local synthetic preflight input");
        await File.WriteAllTextAsync(target, "existing synthetic output");

        var result = await new ToolCatalog().InvokeAsync(session, "OpenProject", new()
        {
            ["path"] = JsonSerializer.SerializeToElement(source),
            ["acdPath"] = JsonSerializer.SerializeToElement(target),
        });

        Assert.True(result.IsError);
        using var payload = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
        Assert.Contains("目标 ACD 已存在", payload.RootElement.GetProperty("error").GetString()!);
        Assert.Equal("existing synthetic output", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public void AoiDescriptionUsesProjectLanguageAndKeepsOtherTranslations()
    {
        var model = ProjectModel.Load(XDocument.Parse("""
            <RSLogix5000Content><Controller CurrentProjectLanguage="en-US" DefaultProjectLanguage="zh-CN" /></RSLogix5000Content>
            """));
        var aoi = XElement.Parse("""
            <AddOnInstructionDefinition Name="Probe">
              <Description>
                <LocalizedDescription Lang="zh-CN">Chinese</LocalizedDescription>
                <LocalizedDescription Lang="en-US">English</LocalizedDescription>
              </Description>
            </AddOnInstructionDefinition>
            """, LoadOptions.PreserveWhitespace);
        var language = AoiBuilder.DocumentLanguage(model);
        var before = JsonSerializer.SerializeToElement(AbMcp.Server.Tools.AoiTools.Describe(aoi, language), J.Opt);
        Assert.Equal("English", before.GetProperty("description").GetString());
        AoiBuilder.SetDescription(model, aoi, "Updated");
        Assert.Equal("Updated", AoiBuilder.ReadDocumentText(aoi.Element("Description"), language));
        Assert.Equal("Chinese", AoiBuilder.ReadDocumentText(aoi.Element("Description"), "zh-CN"));
        Assert.Equal(2, aoi.Element("Description")!.Elements("LocalizedDescription").Count());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("en-US")]
    public void AoiRungCommentUsesTheExpectedSdkExportShape(string? language)
    {
        var comment = AoiBuilder.RungComment("AOI comment", language);
        Assert.Equal(language, (string?)comment.Element("LocalizedComment")?.Attribute("Lang"));
        Assert.Equal("AOI comment", AoiBuilder.ReadDocumentText(comment, language));
    }

    [Fact]
    public void WarmStateStorePersistsRecentAndConfiguredProcessorsWithPriority()
    {
        var dir = Path.Combine(Path.GetTempPath(), "abmcp_warm_test_" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "warm_state.json");
        try
        {
            var s1 = new WarmStateStore(file);
            Assert.Equal(["5069-L330ER"], s1.GetTargetProcessors(2));

            s1.RecordUsed("5069-L320ER");
            s1.RecordUsed("1756-L85E");
            Assert.Equal(["1756-L85E", "5069-L320ER"], s1.GetTargetProcessors(2));

            // 显式配置优先于最近使用
            s1.Configure(["5069-L320ER", "1756-L85E"], "MyWarm");
            var s2 = new WarmStateStore(file);
            Assert.Equal(["5069-L320ER", "1756-L85E"], s2.GetTargetProcessors(2));
            Assert.Equal("MyWarm", s2.SavedWarmName);

            // 传空列表恢复自动按最近使用
            s2.Configure([], null);
            Assert.Equal(["1756-L85E", "5069-L320ER"], s2.GetTargetProcessors(2));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task ConfigureWarmTemplatesToolUpdatesTargetsAndStatus()
    {
        var dir = Path.Combine(Path.GetTempPath(), "abmcp_slots_test_" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "warm_state.json");
        try
        {
            var slots = new ProjectSlots(2, "AbMcp_Template", warmStatePath: file);
            var peer = slots.Register();
            var req = new Request(
                Id: "cfg1",
                Op: "call",
                Name: nameof(ControlTools.ConfigureWarmTemplates),
                Arguments: new()
                {
                    ["processors"] = JsonSerializer.SerializeToElement("""["5069-L320ER","1756-L85E"]"""),
                    ["warmName"] = JsonSerializer.SerializeToElement("WarmCtrl"),
                },
                SessionId: peer.Id,
                Secret: peer.Secret);
            var res = Assert.IsType<CallToolResult>(await slots.InvokeAsync(peer, req));
            Assert.True(res.IsError != true);
            using var doc = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(res.Content)).Text);
            var targets = doc.RootElement.GetProperty("result").GetProperty("warmTargets").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Assert.Equal(["5069-L320ER", "1756-L85E"], targets);
            Assert.Equal("WarmCtrl", doc.RootElement.GetProperty("result").GetProperty("warmName").GetString());

            // 队列有待处理真实请求时 WarmAsync 必须立即让路不抢 SDK
            Assert.Null(await slots.WarmAsync(() => true));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void AuthoringGuideHasAllSixNewTopicsAndValidExecutableExampleCalls()
    {
        string[] expectedNew = ["fbd", "sfc", "alarm", "motion", "safety", "bulk"];
        using var topicListDoc = JsonDocument.Parse(GuideTools.GetAuthoringGuide(null));
        var topics = topicListDoc.RootElement.GetProperty("topics").EnumerateArray().Select(e => e.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var t in expectedNew)
        {
            Assert.Contains(t, topics);
            var body = GuideTools.GetAuthoringGuide(t);
            Assert.Contains("【何时用】", body);
            Assert.Contains("【调用顺序】", body);
            Assert.Contains("【最小可用示例】", body);
            Assert.Contains("【常见报错及处理】", body);
        }

        var catalog = new ToolCatalog();
        var toolsByName = catalog.Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        foreach (var (topic, toolName, argsJson) in GuideTools.GuideExampleCalls)
        {
            Assert.True(toolsByName.TryGetValue(toolName, out var tool), $"指南 {topic} 示例引用了不存在的工具 {toolName}");
            var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(argsJson)!;
            var schema = tool.InputSchema;
            var props = schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var key in args.Keys)
                Assert.Contains(key, props);
            if (schema.TryGetProperty("required", out var req))
                foreach (var r in req.EnumerateArray().Select(x => x.GetString()!))
                    Assert.True(args.ContainsKey(r), $"指南 {topic} 示例调用 {toolName} 缺少必填参数 {r}");

            // 示例原文必须与指南正文一致，防止文档与测试漂移
            var guideText = GuideTools.GetAuthoringGuide(topic);
            Assert.Contains(toolName, guideText);
        }
    }
    [Fact]
    public void InstructionInfoCompactHidesResearchPaths()
    {
        var compact = string.Concat(InstructionTools.GetInstructionInfo("TON").Content.OfType<TextContentBlock>().Select(c => c.Text));
        var verbose = string.Concat(InstructionTools.GetInstructionInfo("TON", verbose: true).Content.OfType<TextContentBlock>().Select(c => c.Text));
        Assert.Contains("TON", compact);
        Assert.DoesNotContain("evidence", compact);
        Assert.DoesNotContain("runDirectory", compact);
        Assert.DoesNotContain("dirSource", compact);
        Assert.Contains("evidence", verbose); // 哨兵：verbose 仍带来源，证明精简是有意去掉而不是目录没数据
        Assert.True(compact.Length < verbose.Length);
    }

    [Fact]
    public void LocalToolsAnswerReadOnlyQueriesWithoutService()
    {
        var guide = LocalTools.TryCall("GetAuthoringGuide", new Dictionary<string, JsonElement> { ["topic"] = JsonSerializer.SerializeToElement("aoi") });
        Assert.NotNull(guide);
        Assert.Contains("MotorBlk", ((TextContentBlock)guide!.Content[0]).Text);
        var info = LocalTools.TryCall("GetInstructionInfo", new Dictionary<string, JsonElement> { ["mnemonic"] = JsonSerializer.SerializeToElement("MOVE") });
        Assert.NotNull(info);
        Assert.Null(LocalTools.TryCall("CreateProject", null)); // 哨兵：要工程的工具必须走服务
    }

    [Fact]
    public void GetExampleRejectsEmptyAmbiguousIncompleteAndMalformed()
    {
        var root = Directory.CreateTempSubdirectory("abmcp-examples-").FullName;
        var old = Environment.GetEnvironmentVariable("ABMCP_EXAMPLES");
        try
        {
            void Case(string name, string? calls = "[]", bool caseMd = true)
            {
                var d = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
                if (caseMd) File.WriteAllText(Path.Combine(d, "case.md"), "# " + name);
                if (calls is not null) File.WriteAllText(Path.Combine(d, "calls.json"), calls);
                File.WriteAllText(Path.Combine(d, "program.L5X"), "<x/>");
            }
            Case("C01_Motor"); Case("C02_Motor"); Case("C99_Wip", caseMd: false); Case("C03_Bad", "{broken");
            Environment.SetEnvironmentVariable("ABMCP_EXAMPLES", root);
            JsonElement Get(string n) => JsonDocument.Parse(ExampleTools.GetExample(n)).RootElement;
            Assert.False(Get("").GetProperty("ok").GetBoolean());
            var amb = Get("Motor");
            Assert.False(amb.GetProperty("ok").GetBoolean());
            Assert.Equal(2, amb.GetProperty("candidates").GetArrayLength());
            Assert.False(Get("C99_Wip").GetProperty("ok").GetBoolean());
            var bad = Get("C03_Bad");
            Assert.False(bad.GetProperty("ok").GetBoolean());
            Assert.Contains("calls.json", bad.GetProperty("problems")[0].GetString());
            var good = Get("C01_Motor"); // 哨兵：完整案例必须照常返回
            Assert.True(good.GetProperty("ok").GetBoolean());
            Assert.True(Path.IsPathFullyQualified(good.GetProperty("l5x")[0].GetString()!));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ABMCP_EXAMPLES", old);
            Directory.Delete(root, true);
        }
    }
}
