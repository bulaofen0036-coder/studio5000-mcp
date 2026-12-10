// Batch 2 扩展：I/O 模块、MSG 通讯配置、Program Parameters & ParameterConnections 的 L5X 片段生成。
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using AbMcp.Analysis;

namespace AbMcp.Server;

public sealed record GenericEthernetSpec(
    string Name,
    string Ip,
    string CommFormat,
    int InputInstance,
    int InputSize,       // 元素个数
    int OutputInstance,
    int OutputSize,      // 元素个数
    int ConfigInstance,
    int ConfigSize,      // 字节数
    double RpiMs,
    string ParentModule,
    int ParentPortId,
    bool Inhibited = false,
    bool MajorFault = false,
    string EKey = "Disabled",
    string? Description = null);

public sealed record MessageConfigSpec(
    string Name,
    string MessageType,
    string ConnectionPath,
    string? LocalElement = null,
    string? RemoteElement = null,
    string? DestinationTag = null,
    int RequestedLength = 1,
    bool Connected = true,
    bool CacheConnections = true,
    int CommTypeCode = 0,
    int LocalIndex = 0,
    string? ServiceCode = null,
    string? ObjectType = null,
    int? TargetObject = null,
    string? AttributeNumber = null,
    string? Description = null);

public sealed record ProgramParamSpec(
    string Name,
    string DataType,
    string Usage,            // Input / Output / InOut / Public
    string? Dimensions = null,
    string? Description = null,
    string? Radix = null,
    bool Constant = false,
    string ExternalAccess = "Read/Write");

public sealed partial class L5xBuilder
{
    public static readonly HashSet<string> ValidEKeys = new(StringComparer.OrdinalIgnoreCase)
        { "Disabled", "CompatibleModule", "ExactMatch" };

    public static readonly HashSet<string> ValidProgramParamUsages = new(StringComparer.OrdinalIgnoreCase)
        { "Input", "Output", "InOut", "Public" };

    public static string NormalizeEKey(string? ekey)
    {
        if (string.IsNullOrWhiteSpace(ekey)) return "Disabled";
        var hit = ValidEKeys.FirstOrDefault(x => x.Equals(ekey.Trim(), StringComparison.OrdinalIgnoreCase));
        return hit ?? throw new UserError($"非法 EKey「{ekey}」，允许：Disabled / CompatibleModule / ExactMatch");
    }

    public static (long commMethod, string dataType, int elemBytes, string radix) ParseGenericCommFormat(string commFormat)
    {
        var norm = commFormat.Trim().ToUpperInvariant().Replace(" ", "");
        return norm switch
        {
            "DATA-SINT" or "SINT" => (536870913L, "SINT", 1, "Decimal"),
            "DATA-INT" or "INT" => (536870915L, "INT", 2, "Decimal"),
            "DATA-DINT" or "DINT" => (536870914L, "DINT", 4, "Decimal"),
            "DATA-REAL" or "REAL" => (536870916L, "REAL", 4, "Float"),
            _ => throw new UserError($"不支持的 commFormat「{commFormat}」，允许：Data - SINT / Data - INT / Data - DINT / Data - REAL"),
        };
    }

    public static string BuildGenericConfigHex(int configInstance)
    {
        var bytes = new byte[408];
        bytes[0] = 0x04;
        BitConverter.GetBytes(configInstance).CopyTo(bytes, 4);
        var sb = new StringBuilder(bytes.Length * 3);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>生成通用以太网模块 ETHERNET-MODULE 局部导入片段。</summary>
    public XDocument GenericEthernetModule(GenericEthernetSpec s)
    {
        var (commMethod, elemType, elemBytes, radix) = ParseGenericCommFormat(s.CommFormat);
        var ekey = NormalizeEKey(s.EKey);
        int inBytes = s.InputSize * elemBytes;
        int outBytes = s.OutputSize * elemBytes;
        long rpiUs = (long)Math.Round(s.RpiMs * 1000.0);
        if (rpiUs < 1000 || rpiUs > 750_000_000) throw new UserError($"rpiMs={s.RpiMs} 越界（允许 1..750000 ms）");

        var mod = new XElement("Module",
            new XAttribute("Use", "Target"),
            new XAttribute("Name", s.Name),
            new XAttribute("CatalogNumber", "ETHERNET-MODULE"),
            new XAttribute("Vendor", 1),
            new XAttribute("ProductType", 0),
            new XAttribute("ProductCode", 18),
            new XAttribute("Major", 1),
            new XAttribute("Minor", 1),
            new XAttribute("ParentModule", s.ParentModule),
            new XAttribute("ParentModPortId", s.ParentPortId),
            new XAttribute("Inhibited", s.Inhibited ? "true" : "false"),
            new XAttribute("MajorFault", s.MajorFault ? "true" : "false"));

        if (!string.IsNullOrEmpty(s.Description)) mod.Add(Cdata("Description", s.Description));
        mod.Add(new XElement("EKey", new XAttribute("State", ekey)));
        mod.Add(new XElement("Ports",
            new XElement("Port", new XAttribute("Id", 2), new XAttribute("Address", s.Ip), new XAttribute("Type", "Ethernet"), new XAttribute("Upstream", "true"))));

        XElement BuildIoArray(string suffix, int count, int totalBytes)
        {
            var zeroVal = elemType == "REAL" ? "0.0" : "0";
            var arr = new XElement("ArrayMember",
                new XAttribute("Name", "Data"),
                new XAttribute("DataType", elemType),
                new XAttribute("Dimensions", count),
                new XAttribute("Radix", radix));
            for (int i = 0; i < count; i++)
                arr.Add(new XElement("Element", new XAttribute("Index", $"[{i}]"), new XAttribute("Value", zeroVal)));
            return new XElement(suffix == "I" ? "InputTag" : "OutputTag",
                new XElement("Data", new XAttribute("Format", "Decorated"),
                    new XElement("Structure", new XAttribute("DataType", $"AB:ETHERNET_MODULE_{elemType}_{totalBytes}Bytes:{suffix}:0"), arr)));
        }

        var conn = new XElement("Connection",
            new XAttribute("Name", "Standard"),
            new XAttribute("RPI", rpiUs),
            new XAttribute("Type", "Output"),
            new XAttribute("InputCxnPoint", s.InputInstance),
            new XAttribute("OutputCxnPoint", s.OutputInstance),
            new XAttribute("OutputSize", outBytes),
            new XAttribute("InputSize", inBytes),
            new XAttribute("EventID", 0),
            new XAttribute("ProgrammaticallySendEventTrigger", "false"),
            BuildIoArray("I", s.InputSize, inBytes),
            BuildIoArray("O", s.OutputSize, outBytes));

        var comm = new XElement("Communications",
            new XAttribute("CommMethod", commMethod),
            new XAttribute("PrimCxnInputSize", inBytes),
            new XAttribute("PrimCxnOutputSize", outBytes),
            new XElement("ConfigTag", new XAttribute("ConfigSize", s.ConfigSize),
                new XElement("Data", BuildGenericConfigHex(s.ConfigInstance))),
            new XElement("Connections", conn));

        mod.Add(comm);
        return Doc("Controller", Ctx("Modules", mod));
    }

    /// <summary>生成标准机架模块或远程以太网适配器局部导入片段。</summary>
    public XDocument StandardModule(
        string name,
        ModuleCatalogEntry entry,
        string address,
        string parentModule,
        int parentPortId,
        int? major,
        int? minor,
        int? busSize,
        bool inhibited,
        bool majorFault,
        string ekey,
        string? description)
    {
        var mod = new XElement("Module",
            new XAttribute("Use", "Target"),
            new XAttribute("Name", name),
            new XAttribute("CatalogNumber", entry.CatalogNumber),
            new XAttribute("Vendor", entry.Vendor),
            new XAttribute("ProductType", entry.ProductType),
            new XAttribute("ProductCode", entry.ProductCode),
            new XAttribute("Major", major ?? entry.Major),
            new XAttribute("Minor", minor ?? entry.Minor),
            new XAttribute("ParentModule", parentModule),
            new XAttribute("ParentModPortId", parentPortId),
            new XAttribute("Inhibited", inhibited ? "true" : "false"),
            new XAttribute("MajorFault", majorFault ? "true" : "false"));

        if (!string.IsNullOrEmpty(description)) mod.Add(Cdata("Description", description));
        mod.Add(new XElement("EKey", new XAttribute("State", NormalizeEKey(ekey))));

        var portsEl = new XElement("Ports");
        // 适配器（如 5069-AEN2TR / 1734-AENT）：Ethernet 端口为 Upstream=true 填 IP，背板端口为 Upstream=false 带 Bus
        bool hasUpstream = entry.Ports.Any(p => p.Upstream);
        foreach (var pt in entry.Ports)
        {
            bool isUp = pt.Upstream || (!hasUpstream && pt.Type.Equals("Ethernet", StringComparison.OrdinalIgnoreCase));
            var pel = new XElement("Port",
                new XAttribute("Id", pt.Id),
                new XAttribute("Address", isUp ? address : "0"),
                new XAttribute("Type", pt.Type),
                new XAttribute("Upstream", isUp ? "true" : "false"));
            var bs = !isUp ? (busSize ?? pt.BusSize) : null;
            if (bs is not null) pel.Add(new XElement("Bus", new XAttribute("Size", bs.Value)));
            else if (!isUp && pt.Type.Equals("Ethernet", StringComparison.OrdinalIgnoreCase)) pel.Add(new XElement("Bus"));
            portsEl.Add(pel);
        }
        mod.Add(portsEl);
        if (CipMotionTemplates.IsKinetix5500(entry.CatalogNumber))
        {
            mod.Add(CipMotionTemplates.BuildKinetix5500Communications());
            mod.Add(CipMotionTemplates.BuildKinetix5500ExtendedProperties(entry.CatalogNumber));
        }
        return Doc("Controller", Ctx("Modules", mod));
    }

    /// <summary>生成带 MessageParameters 的 MESSAGE 标签片段。</summary>
    public XDocument MessageTag(MessageConfigSpec s, string? program)
    {
        var tag = new XElement("Tag",
            new XAttribute("Use", "Target"),
            new XAttribute("Name", s.Name),
            new XAttribute("TagType", "Base"),
            new XAttribute("DataType", "MESSAGE"),
            new XAttribute("ExternalAccess", "Read/Write"));
        if (!string.IsNullOrEmpty(s.Description)) tag.Add(Cdata("Description", s.Description));

        var mp = new XElement("MessageParameters",
            new XAttribute("MessageType", s.MessageType),
            new XAttribute("RequestedLength", s.RequestedLength),
            new XAttribute("ConnectedFlag", s.Connected ? (s.MessageType == "CIP Generic" ? 2 : 1) : 2),
            new XAttribute("ConnectionPath", s.ConnectionPath),
            new XAttribute("CommTypeCode", s.CommTypeCode),
            new XAttribute("LocalIndex", s.LocalIndex));

        if (!string.IsNullOrWhiteSpace(s.RemoteElement)) mp.Add(new XAttribute("RemoteElement", s.RemoteElement.Trim()));
        if (!string.IsNullOrWhiteSpace(s.LocalElement)) mp.Add(new XAttribute("LocalElement", s.LocalElement.Trim()));
        if (!string.IsNullOrWhiteSpace(s.DestinationTag)) mp.Add(new XAttribute("DestinationTag", s.DestinationTag.Trim()));
        if (!string.IsNullOrWhiteSpace(s.ServiceCode)) mp.Add(new XAttribute("ServiceCode", s.ServiceCode.Trim()));
        if (!string.IsNullOrWhiteSpace(s.ObjectType)) mp.Add(new XAttribute("ObjectType", s.ObjectType.Trim()));
        if (s.TargetObject is not null) mp.Add(new XAttribute("TargetObject", s.TargetObject.Value));
        if (!string.IsNullOrWhiteSpace(s.AttributeNumber)) mp.Add(new XAttribute("AttributeNumber", s.AttributeNumber.Trim()));
        if (s.MessageType is "CIP Data Table Read" or "CIP Data Table Write")
            mp.Add(new XAttribute("CacheConnections", s.CacheConnections ? "TRUE" : "FALSE"));

        tag.Add(new XElement("Data", new XAttribute("Format", "Message"), mp));
        var list = new XElement("Tags", new XAttribute("Use", "Context"), tag);
        return Doc("Controller", program is null ? list : Ctx("Programs", Ctx("Program", new XAttribute("Name", program), list)));
    }

    /// <summary>生成 Program Parameters（Input / Output / InOut / Public）局部导入片段。</summary>
    public XDocument ProgramParameters(string program, IEnumerable<ProgramParamSpec> parameters)
    {
        var tags = new XElement("Tags", new XAttribute("Use", "Context"));
        foreach (var p in parameters)
        {
            var usage = ValidProgramParamUsages.FirstOrDefault(u => u.Equals(p.Usage.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new UserError($"非法程序参数 usage「{p.Usage}」，允许：Input / Output / InOut / Public");
            var ea = NormalizeExternalAccess(p.ExternalAccess);
            var rx = NormalizeRadix(p.Radix) ?? DefaultRadix(p.DataType);
            var el = new XElement("Tag",
                new XAttribute("Use", "Target"),
                new XAttribute("Name", p.Name),
                new XAttribute("TagType", "Base"),
                new XAttribute("DataType", p.DataType),
                new XAttribute("Usage", usage));
            if (!string.IsNullOrWhiteSpace(p.Dimensions) && p.Dimensions.Trim() != "0")
                el.Add(new XAttribute("Dimensions", p.Dimensions.Trim()));
            if (rx is not null) el.Add(new XAttribute("Radix", rx));
            el.Add(new XAttribute("Constant", p.Constant ? "true" : "false"), new XAttribute("ExternalAccess", ea));
            if (!string.IsNullOrEmpty(p.Description)) el.Add(Cdata("Description", p.Description));
            tags.Add(el);
        }
        return Doc("Controller", Ctx("Programs", Ctx("Program", new XAttribute("Name", program), tags)));
    }

    /// <summary>生成 ParameterConnections 局部导入片段（use = Target）。</summary>
    public XDocument ParameterConnection(string endPoint1, string endPoint2, string use = "Target") =>
        Doc("Controller", Ctx("ParameterConnections",
            new XElement("ParameterConnection",
                new XAttribute("Use", use),
                new XAttribute("EndPoint1", endPoint1),
                new XAttribute("EndPoint2", endPoint2))));

    /// <summary>整体替换 ParameterConnections（Use="Target" + OverwriteOnColl）。</summary>
    public XDocument ParameterConnectionsReplace(IEnumerable<(string ep1, string ep2)> remaining) =>
        Doc("Controller", new XElement("ParameterConnections",
            new XAttribute("Use", "Target"),
            remaining.Select(c => new XElement("ParameterConnection",
                new XAttribute("EndPoint1", c.ep1),
                new XAttribute("EndPoint2", c.ep2)))));
}
