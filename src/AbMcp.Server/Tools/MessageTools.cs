using System.ComponentModel;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class MessageTools
{
    static string NormalizeMessageType(string raw)
    {
        var t = raw.Trim();
        if (t.Equals("CIP Data Table Read", StringComparison.OrdinalIgnoreCase)) return "CIP Data Table Read";
        if (t.Equals("CIP Data Table Write", StringComparison.OrdinalIgnoreCase)) return "CIP Data Table Write";
        if (t.Equals("CIP Generic", StringComparison.OrdinalIgnoreCase)) return "CIP Generic";
        throw new UserError($"不支持的 messageType「{raw}」，允许：CIP Data Table Read / CIP Data Table Write / CIP Generic");
    }

    static string? NormalizeHexAttr(string? v, string field)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        var s = v.Trim();
        if (s.StartsWith("16#", StringComparison.OrdinalIgnoreCase)) return "16#" + s[3..].ToLowerInvariant();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return "16#" + s[2..].ToLowerInvariant();
        if (int.TryParse(s, out var n) && n >= 0) return "16#" + n.ToString("x4");
        throw new UserError($"{field}「{v}」格式非法（可用 16#000e、0x0e 或非负整数）");
    }

    [McpServerTool(Name = "ConfigureMessageTag"), Description("""
        新建或配置 MESSAGE 类型控制器标签（支持 CIP Data Table Read / CIP Data Table Write / CIP Generic）。
        - CIP Data Table Read：remoteElement（远程源标签，可用 sourceTag 传）→ localElement（本地目标标签，可用 destinationTag 传，会预检存在）。
        - CIP Data Table Write：localElement（本地源标签，可用 sourceTag 传，会预检存在）→ remoteElement（远程目标标签，可用 destinationTag 传）。
        - CIP Generic：需 serviceCode（如 16#000e）、objectType（如 16#0001）、targetObject（整数实例号）、attributeNumber（如 16#0001），可选 sourceTag / destinationTag。
        connectionPath 例："1, 2"、"2, 192.168.1.20" 或模块名。Logix 要求 MESSAGE 标签位于控制器作用域。
        """)]
    public static Task<CallToolResult> ConfigureMessageTag(Session s,
        [Description("MESSAGE 标签名")] string name,
        [Description("CIP Data Table Read / CIP Data Table Write / CIP Generic")] string messageType,
        [Description("通信路径，如 1, 2 或模块名")] string connectionPath,
        [Description("源标签（Read=远程标签，Write/Generic=本地标签）")] string? sourceTag = null,
        [Description("目标标签（Read/Generic=本地标签，Write=远程标签）")] string? destinationTag = null,
        [Description("元素个数（Read/Write ≥ 1；Generic ≥ 0）")] int requestedLength = 1,
        [Description("是否缓存连接（Read/Write 默认 true）")] bool cacheConnections = true,
        [Description("是否使用连接报文（默认 true）")] bool connected = true,
        [Description("CIP Generic 服务码，如 16#000e")] string? serviceCode = null,
        [Description("CIP Generic 对象类，如 16#0001")] string? objectType = null,
        [Description("CIP Generic 实例号，如 1")] int? targetObject = null,
        [Description("CIP Generic 属性号，如 16#0001")] string? attributeNumber = null,
        [Description("描述，可空")] string? description = null,
        [Description("已有同名 MESSAGE 标签时覆盖")] bool overwrite = true) => Tool.Run(s, nameof(ConfigureMessageTag), async _ =>
    {
        Ops.RequireName(name, "MESSAGE 标签名");
        var mt = NormalizeMessageType(messageType);
        if (string.IsNullOrWhiteSpace(connectionPath)) throw new UserError("connectionPath 不能为空");
        if (mt is "CIP Data Table Read" or "CIP Data Table Write" && requestedLength < 1)
            throw new UserError($"{mt} 的 requestedLength 必须 ≥ 1");
        if (requestedLength < 0) throw new UserError("requestedLength 不能为负");

        var m = await s.ModelAsync();
        var existing = m.FindControllerTag(name);
        if (existing is not null)
        {
            if (!existing.DataType.Equals("MESSAGE", StringComparison.OrdinalIgnoreCase))
                throw new UserError($"控制器标签 {name} 已存在且类型为 {existing.DataType}（不是 MESSAGE）");
            if (!overwrite) throw new UserError($"MESSAGE 标签 {name} 已存在（overwrite=true 覆盖）");
        }

        string? localEl = null, remoteEl = null, destEl = null;
        string? svc = null, obj = null, attr = null;
        int? inst = null;

        if (mt == "CIP Data Table Read")
        {
            remoteEl = !string.IsNullOrWhiteSpace(sourceTag) ? sourceTag.Trim() : throw new UserError("CIP Data Table Read 必须提供 sourceTag（远程控制器标签名）");
            localEl = !string.IsNullOrWhiteSpace(destinationTag) ? destinationTag.Trim() : throw new UserError("CIP Data Table Read 必须提供 destinationTag（本控制器接收标签名）");
            var err = CrossReference.ValidateAliasTarget(m, localEl, null);
            if (err is not null) throw new UserError($"本地接收标签 {localEl} 校验失败：{err}");
        }
        else if (mt == "CIP Data Table Write")
        {
            localEl = !string.IsNullOrWhiteSpace(sourceTag) ? sourceTag.Trim() : throw new UserError("CIP Data Table Write 必须提供 sourceTag（本控制器源标签名）");
            remoteEl = !string.IsNullOrWhiteSpace(destinationTag) ? destinationTag.Trim() : throw new UserError("CIP Data Table Write 必须提供 destinationTag（远程控制器目标标签名）");
            var err = CrossReference.ValidateAliasTarget(m, localEl, null);
            if (err is not null) throw new UserError($"本地源标签 {localEl} 校验失败：{err}");
        }
        else // CIP Generic
        {
            svc = NormalizeHexAttr(serviceCode, "serviceCode") ?? throw new UserError("CIP Generic 必须提供 serviceCode（如 16#000e）");
            obj = NormalizeHexAttr(objectType, "objectType") ?? throw new UserError("CIP Generic 必须提供 objectType（如 16#0001）");
            inst = targetObject ?? throw new UserError("CIP Generic 必须提供 targetObject（整数实例号）");
            if (inst < 0) throw new UserError("targetObject 不能为负");
            attr = NormalizeHexAttr(attributeNumber ?? "16#0000", "attributeNumber");
            if (!string.IsNullOrWhiteSpace(sourceTag))
            {
                localEl = sourceTag.Trim();
                var err = CrossReference.ValidateAliasTarget(m, localEl, null);
                if (err is not null) throw new UserError($"本地源标签 {localEl} 校验失败：{err}");
            }
            if (!string.IsNullOrWhiteSpace(destinationTag))
            {
                destEl = destinationTag.Trim();
                var err = CrossReference.ValidateAliasTarget(m, destEl, null);
                if (err is not null) throw new UserError($"本地目标标签 {destEl} 校验失败：{err}");
            }
        }

        var b = await Ops.Builder(s);
        var spec = new MessageConfigSpec(name, mt, connectionPath.Trim(), localEl, remoteEl, destEl,
            requestedLength, connected, cacheConnections, 0, 0, svc, obj, inst, attr, description);
        var r = await Ops.ImportFragment(s, b.MessageTag(spec, null), "msg");
        s.MarkChanged("message", null, null, $"{name}:{mt}");

        var m2 = await s.ModelAsync();
        var cfg = ReadMessageConfig(m2, name) ?? throw new UserError($"导入报成功但回读找不到 MESSAGE 标签 {name} 的配置");
        return new { configured = name, config = cfg, r };
    });

    [McpServerTool(Name = "GetMessageConfig", ReadOnly = true), Description("读取 MESSAGE 标签的完整 MessageParameters 配置（MessageType、源/目标标签、路径、长度、缓存连接、CIP Generic 服务/类/实例/属性）。")]
    public static Task<CallToolResult> GetMessageConfig(Session s, [Description("MESSAGE 标签名")] string name) => Tool.Run(s, nameof(GetMessageConfig), async _ =>
    {
        var m = await s.ModelAsync();
        var t = m.FindControllerTag(name) ?? throw new UserError($"找不到控制器标签 {name}");
        if (!t.DataType.Equals("MESSAGE", StringComparison.OrdinalIgnoreCase))
            throw new UserError($"标签 {name} 类型是 {t.DataType}，不是 MESSAGE");
        var cfg = ReadMessageConfig(m, t.Name);
        return new { tag = t.Name, t.Description, configured = cfg is not null, config = cfg };
    });

    static Dictionary<string, string>? ReadMessageConfig(ProjectModel m, string name)
    {
        var tagEl = m.Doc.Root!.Element("Controller")?.Element("Tags")?.Elements("Tag")
            .FirstOrDefault(e => ProjectModel.Cmp.Equals((string?)e.Attribute("Name"), name));
        var mp = tagEl?.Elements("Data").FirstOrDefault(d => (string?)d.Attribute("Format") == "Message")?.Element("MessageParameters");
        return mp?.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value);
    }
}
