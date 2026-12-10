using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Xml.Linq;
using AbMcp.Analysis;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RockwellAutomation.LogixDesigner;
using static RockwellAutomation.LogixDesigner.LogixProject;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class IoTools
{
    [McpServerTool(Name = "SearchModuleCatalog", ReadOnly = true), Description("检索可用 I/O 模块目录（内置 5069/1734/1756/ETHERNET-MODULE + 本机可选扩展目录）。query 按型号或说明过滤，family 按系列（5069/1734/1756/Ethernet）过滤。")]
    public static Task<CallToolResult> SearchModuleCatalog(Session s,
        [Description("型号或说明关键字，可空")] string? query = null,
        [Description("系列过滤：5069 / 1734 / 1756 / Ethernet，可空")] string? family = null,
        [Description("最多返回条数")] int limit = 50) => Tool.Run(s, nameof(SearchModuleCatalog), _ =>
    {
        IEnumerable<ModuleCatalogEntry> list = ModuleCatalog.All();
        if (!string.IsNullOrWhiteSpace(family))
            list = list.Where(x => x.Family.Equals(family.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(query))
        {
            var q = query.Trim();
            list = list.Where(x => x.CatalogNumber.Contains(q, StringComparison.OrdinalIgnoreCase)
                || x.Description.Contains(q, StringComparison.OrdinalIgnoreCase)
                || x.Category.Contains(q, StringComparison.OrdinalIgnoreCase));
        }
        var items = list.ToList();
        return Task.FromResult<object?>(new
        {
            total = items.Count,
            truncated = items.Count > limit,
            modules = items.Take(limit).Select(x => new
            {
                x.CatalogNumber, x.Family, x.Category, x.Description,
                x.Vendor, x.ProductType, x.ProductCode, x.Major, x.Minor, x.Source,
                ports = x.Ports.Select(p => new { p.Id, p.Type, p.Upstream, p.BusSize }),
            }),
        });
    }, needProject: false);

    [McpServerTool(Name = "GetModule", ReadOnly = true), Description("读取指定 I/O 模块的完整属性（Vendor/ProductType/ProductCode/Major/Minor/EKey、Ports、Connections/RPI/CommFormat、IP/槽号）以及该模块生成的 I/O 标签路径树。")]
    public static Task<CallToolResult> GetModule(Session s, [Description("模块名")] string name) => Tool.Run(s, nameof(GetModule), async _ =>
    {
        var m = await s.ModelAsync();
        var mod = m.Modules.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, name))
            ?? throw new UserError($"找不到模块 {name}（用 ListModules 查现有模块）");
        var e = mod.Element;
        var ports = e.Elements("Ports").Elements("Port").Select(p => new
        {
            id = (string?)p.Attribute("Id"),
            address = (string?)p.Attribute("Address"),
            type = (string?)p.Attribute("Type"),
            upstream = string.Equals((string?)p.Attribute("Upstream"), "true", StringComparison.OrdinalIgnoreCase),
            busSize = (string?)p.Element("Bus")?.Attribute("Size"),
        }).ToList();

        var comm = e.Element("Communications");
        var commMethod = (string?)comm?.Attribute("CommMethod");
        var connections = comm?.Elements("Connections").Elements("Connection").Select(c =>
        {
            long.TryParse((string?)c.Attribute("RPI"), out var rpiUs);
            return new
            {
                name = (string?)c.Attribute("Name"),
                type = (string?)c.Attribute("Type"),
                rpiUs,
                rpiMs = rpiUs > 0 ? rpiUs / 1000.0 : (double?)null,
                inputCxnPoint = (string?)c.Attribute("InputCxnPoint"),
                outputCxnPoint = (string?)c.Attribute("OutputCxnPoint"),
                inputSize = (string?)c.Attribute("InputSize"),
                outputSize = (string?)c.Attribute("OutputSize"),
                inputDataType = (string?)c.Element("InputTag")?.Elements("Data").FirstOrDefault(d => (string?)d.Attribute("Format") == "Decorated")?.Elements().FirstOrDefault()?.Attribute("DataType"),
                outputDataType = (string?)c.Element("OutputTag")?.Elements("Data").FirstOrDefault(d => (string?)d.Attribute("Format") == "Decorated")?.Elements().FirstOrDefault()?.Attribute("DataType"),
            };
        }).ToList();

        // 计算该模块生成的 I/O 标签前缀与路径树
        var tagPrefix = ComputeModuleTagPrefix(m, mod);
        var ioTagTree = BuildModuleIoTagTree(e, tagPrefix);

        return new
        {
            mod.Name,
            mod.CatalogNumber,
            vendor = (string?)e.Attribute("Vendor"),
            productType = (string?)e.Attribute("ProductType"),
            productCode = (string?)e.Attribute("ProductCode"),
            major = (string?)e.Attribute("Major"),
            minor = (string?)e.Attribute("Minor"),
            ekey = (string?)e.Element("EKey")?.Attribute("State"),
            mod.ParentModule,
            mod.ParentPortId,
            address = mod.Address,
            mod.Inhibited,
            majorFault = string.Equals((string?)e.Attribute("MajorFault"), "true", StringComparison.OrdinalIgnoreCase),
            description = e.Element("Description")?.Value.Trim(),
            commFormat = DecodeCommMethod(commMethod),
            commMethod,
            ports,
            connections,
            tagPrefix,
            ioTags = ioTagTree,
        };
    });

    internal static string ComputeModuleTagPrefix(ProjectModel m, ModuleDef mod)
    {
        // 本地机架模块（父模块是 Local 且上行非 Ethernet）→ Local:<Slot>；其余（远程适配器、远程模块、以太网模块）→ <Parent>:<Slot> 或 <ModuleName>
        var up = mod.Element.Elements("Ports").Elements("Port").FirstOrDefault(p => (string?)p.Attribute("Upstream") == "true");
        var upType = (string?)up?.Attribute("Type") ?? "";
        if (!upType.Equals("Ethernet", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(mod.ParentModule) && !string.IsNullOrEmpty(mod.Address))
        {
            // 若直接挂在背板/远程适配器上，Logix 默认 I/O 标签名为 Parent:Slot:I / O / C（除非给模块命名？在 5069/1756 中本地与远程背板模块标签均按 Parent:Slot 规则，5069 本地为 Local:1:I，远程为 AdapterName:1:I）
            return $"{mod.ParentModule}:{mod.Address}";
        }
        return mod.Name;
    }

    static List<object> BuildModuleIoTagTree(XElement modEl, string prefix)
    {
        var result = new List<object>();
        void AddTagBlock(string suffix, XElement? holder)
        {
            if (holder is null) return;
            var dec = holder.Elements("Data").FirstOrDefault(d => (string?)d.Attribute("Format") == "Decorated");
            var root = dec?.Elements().FirstOrDefault();
            var paths = new List<string>();
            if (root is not null) CollectPaths(root, $"{prefix}:{suffix}", paths, 0);
            result.Add(new
            {
                tag = $"{prefix}:{suffix}",
                dataType = (string?)root?.Attribute("DataType"),
                samplePaths = paths.Take(64).ToList(),
                totalPaths = paths.Count,
            });
        }
        var comm = modEl.Element("Communications");
        AddTagBlock("C", comm?.Element("ConfigTag"));
        var conns = comm?.Elements("Connections").Elements("Connection").ToList() ?? [];
        bool multi = conns.Count > 1;
        foreach (var conn in conns)
        {
            var connName = (string?)conn.Attribute("Name");
            var inSuffix = !multi || string.IsNullOrEmpty(connName) || connName.Equals("Standard", StringComparison.OrdinalIgnoreCase) ? "I" : $"{connName}:I";
            var outSuffix = !multi || string.IsNullOrEmpty(connName) || connName.Equals("Standard", StringComparison.OrdinalIgnoreCase) ? "O" : $"{connName}:O";
            AddTagBlock(inSuffix, conn.Element("InputTag"));
            AddTagBlock(outSuffix, conn.Element("OutputTag"));
        }
        return result;
    }

    static void CollectPaths(XElement el, string current, List<string> outPaths, int depth)
    {
        if (depth > 6 || outPaths.Count >= 128) return;
        switch (el.Name.LocalName)
        {
            case "DataValue":
            case "DataValueMember":
                outPaths.Add($"{current} ({(string?)el.Attribute("DataType")})");
                break;
            case "Array":
            case "ArrayMember":
                var dim = (string?)el.Attribute("Dimensions");
                var dt = (string?)el.Attribute("DataType");
                outPaths.Add($"{current}[0..{dim}] ({dt}[{dim}])");
                break;
            case "Structure":
            case "StructureMember":
                foreach (var ch in el.Elements())
                {
                    var mn = (string?)ch.Attribute("Name");
                    if (mn is not null) CollectPaths(ch, $"{current}.{mn}", outPaths, depth + 1);
                }
                break;
        }
    }

    static string? DecodeCommMethod(string? method) => method switch
    {
        "536870913" => "Data - SINT",
        "536870915" => "Data - INT",
        "536870914" => "Data - DINT",
        "536870916" => "Data - REAL",
        _ => null,
    };

    static int ResolveParentPort(ProjectModel m, string parentModule, int? explicitPortId, string requiredPortType)
    {
        var parent = m.Modules.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, parentModule))
            ?? throw new UserError($"找不到父模块 {parentModule}（用 ListModules 查现有模块）");
        var ports = parent.Element.Elements("Ports").Elements("Port").ToList();
        if (explicitPortId is not null)
        {
            var hit = ports.FirstOrDefault(p => (string?)p.Attribute("Id") == explicitPortId.Value.ToString(CultureInfo.InvariantCulture))
                ?? throw new UserError($"父模块 {parentModule} 没有端口 Id={explicitPortId}");
            var pt = (string?)hit.Attribute("Type") ?? "";
            if (!string.IsNullOrEmpty(requiredPortType) && !pt.Equals(requiredPortType, StringComparison.OrdinalIgnoreCase))
                throw new UserError($"父模块 {parentModule} 的端口 Id={explicitPortId} 类型是 {pt}，与所需端口类型 {requiredPortType} 不匹配");
            return explicitPortId.Value;
        }
        // 自动选下行端口（Upstream=false 且匹配类型）
        var match = ports.FirstOrDefault(p => string.Equals((string?)p.Attribute("Upstream"), "false", StringComparison.OrdinalIgnoreCase)
            && string.Equals((string?)p.Attribute("Type"), requiredPortType, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new UserError($"父模块 {parentModule} 上没有类型为 {requiredPortType} 的下行端口（可用端口：{string.Join(", ", ports.Select(p => $"Id={p.Attribute("Id")?.Value}:{p.Attribute("Type")?.Value}(Up={p.Attribute("Upstream")?.Value})"))}）");
        return int.Parse((string)match.Attribute("Id")!, CultureInfo.InvariantCulture);
    }

    static void ValidateIp(string ip)
    {
        if (!IPAddress.TryParse(ip.Trim(), out var addr) || addr.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new UserError($"非法 IPv4 地址「{ip}」");
    }

    [McpServerTool(Name = "AddGenericEthernetModule"), Description("""
        添加通用以太网模块（ETHERNET-MODULE，适用于第三方 EtherNet/IP 变频器、激光、编码器、网关等）。
        commFormat：Data - SINT / Data - INT（默认）/ Data - DINT / Data - REAL。
        inputSize / outputSize 是元素个数；configSize 是字节数（常为 0）。parentPortId 可空（自动选父模块的 Ethernet 下行端口）。
        """)]
    public static Task<CallToolResult> AddGenericEthernetModule(Session s,
        [Description("模块名（Logix 标识符）")] string name,
        [Description("IPv4 地址，如 192.168.1.51")] string ip,
        [Description("Data - SINT / Data - INT / Data - DINT / Data - REAL")] string commFormat = "Data - INT",
        [Description("Input 装配实例号")] int inputInstance = 100,
        [Description("Input 元素个数（≥1）")] int inputSize = 1,
        [Description("Output 装配实例号")] int outputInstance = 150,
        [Description("Output 元素个数（≥1）")] int outputSize = 1,
        [Description("Config 装配实例号")] int configInstance = 1,
        [Description("Config 字节数（≥0）")] int configSize = 0,
        [Description("RPI 毫秒（默认 20.0）")] double rpiMs = 20.0,
        [Description("父模块名，默认 Local")] string parentModule = "Local",
        [Description("父模块端口 Id，可空（自动选 Ethernet 端口）")] int? parentPortId = null,
        [Description("是否禁用连接")] bool inhibited = false,
        [Description("Disabled / CompatibleModule / ExactMatch")] string ekey = "Disabled",
        [Description("描述，可空")] string? description = null,
        [Description("同名时覆盖")] bool overwrite = false) => Tool.Run(s, nameof(AddGenericEthernetModule), async _ =>
    {
        Ops.RequireName(name, "模块名");
        ValidateIp(ip);
        if (inputInstance < 1 || outputInstance < 1 || configInstance < 0) throw new UserError("装配实例号非法（input/output 必须 ≥ 1，config ≥ 0）");
        if (inputSize < 1 || outputSize < 1 || configSize < 0) throw new UserError("inputSize/outputSize 必须 ≥ 1，configSize ≥ 0");
        if (rpiMs < 1.0 || rpiMs > 750000.0) throw new UserError($"rpiMs={rpiMs} 越界（允许 1..750000 ms）");

        var m = await s.ModelAsync();
        if (m.Modules.Any(x => ProjectModel.Cmp.Equals(x.Name, name)) && !overwrite)
            throw new UserError($"模块 {name} 已存在（overwrite=true 覆盖）");
        var portId = ResolveParentPort(m, parentModule, parentPortId, "Ethernet");
        var b = await Ops.Builder(s);
        var spec = new GenericEthernetSpec(name, ip.Trim(), commFormat, inputInstance, inputSize, outputInstance, outputSize,
            configInstance, configSize, rpiMs, parentModule, portId, inhibited, false, ekey, description);
        var r = await Ops.ImportFragment(s, b.GenericEthernetModule(spec), "geneth");
        s.MarkChanged("addModule", null, null, name);

        var m2 = await s.ModelAsync();
        var mod = m2.Modules.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, name))
            ?? throw new UserError($"导入报成功但回读找不到模块 {name}");
        return new { created = mod.Name, mod.CatalogNumber, ip = mod.Address, parentModule = mod.ParentModule, parentPortId = mod.ParentPortId, rpiMs, commFormat, ioTagPrefix = ComputeModuleTagPrefix(m2, mod), r };
    });

    [McpServerTool(Name = "AddModule"), Description("""
        从模块目录添加标准 I/O 模块（本地机架模块、远程 EtherNet/IP 适配器、远程机架模块）。
        catalogNumber 用 SearchModuleCatalog 查（如 5069-IB16、5069-OB16、5069-AEN2TR、1734-AENT、1734-IB8）。
        address：机架模块填槽号（如 "1"），以太网适配器填 IPv4（如 "192.168.1.54"）。parentPortId 可空（自动匹配父模块对应类型下行端口）。
        """)]
    public static Task<CallToolResult> AddModule(Session s,
        [Description("模块名（Logix 标识符）")] string name,
        [Description("模块型号，如 5069-IB16、5069-AEN2TR")] string catalogNumber,
        [Description("槽号（如 1）或 IPv4（以太网适配器）")] string address,
        [Description("父模块名，默认 Local")] string parentModule = "Local",
        [Description("父模块端口 Id，可空（自动匹配）")] int? parentPortId = null,
        [Description("主固件版本，可空=目录默认")] int? major = null,
        [Description("次固件版本，可空=目录默认")] int? minor = null,
        [Description("适配器下行背板槽数（如 32），可空=目录默认")] int? busSize = null,
        [Description("是否禁用连接")] bool inhibited = false,
        [Description("连接故障是否触发主故障")] bool majorFault = false,
        [Description("Disabled / CompatibleModule / ExactMatch")] string ekey = "Disabled",
        [Description("描述，可空")] string? description = null,
        [Description("同名时覆盖")] bool overwrite = false) => Tool.Run(s, nameof(AddModule), async _ =>
    {
        Ops.RequireName(name, "模块名");
        if (string.IsNullOrWhiteSpace(address)) throw new UserError("address 不能为空（机架模块填槽号，适配器填 IP）");
        if (catalogNumber.Trim().Equals("ETHERNET-MODULE", StringComparison.OrdinalIgnoreCase))
            throw new UserError("通用以太网模块请用 AddGenericEthernetModule");

        var entry = ModuleCatalog.Find(catalogNumber)
            ?? throw new UserError($"目录里找不到型号 {catalogNumber}（先用 SearchModuleCatalog 查询支持的型号）");

        var m = await s.ModelAsync();
        if (m.Modules.Any(x => ProjectModel.Cmp.Equals(x.Name, name)) && !overwrite)
            throw new UserError($"模块 {name} 已存在（overwrite=true 覆盖）");

        var upPort = entry.Ports.FirstOrDefault(p => p.Upstream)
            ?? entry.Ports.FirstOrDefault(p => p.Type.Equals("Ethernet", StringComparison.OrdinalIgnoreCase))
            ?? throw new UserError($"目录项 {entry.CatalogNumber} 缺少上行端口定义");

        var addrTrim = address.Trim();
        if (upPort.Type.Equals("Ethernet", StringComparison.OrdinalIgnoreCase))
        {
            ValidateIp(addrTrim);
        }
        else
        {
            if (!int.TryParse(addrTrim, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot) || slot < 1)
                throw new UserError($"机架模块 {name} 的槽号 address 必须是 ≥ 1 的整数，实际「{address}」");
            var clash = m.Modules.FirstOrDefault(x => !ProjectModel.Cmp.Equals(x.Name, name)
                && ProjectModel.Cmp.Equals(x.ParentModule, parentModule)
                && string.Equals(x.Address, addrTrim, StringComparison.OrdinalIgnoreCase));
            if (clash is not null)
                throw new UserError($"父模块 {parentModule} 的槽位 {addrTrim} 已被模块 {clash.Name} 占用");
        }

        var portId = ResolveParentPort(m, parentModule, parentPortId, upPort.Type);
        var b = await Ops.Builder(s);
        var r = await Ops.ImportFragment(s, b.StandardModule(name, entry, addrTrim, parentModule, portId, major, minor, busSize, inhibited, majorFault, ekey, description), "mod");
        s.MarkChanged("addModule", null, null, name);

        var m2 = await s.ModelAsync();
        var mod = m2.Modules.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, name))
            ?? throw new UserError($"导入报成功但回读找不到模块 {name}");
        return new
        {
            created = mod.Name, mod.CatalogNumber, address = mod.Address, parentModule = mod.ParentModule, parentPortId = mod.ParentPortId,
            tagPrefix = ComputeModuleTagPrefix(m2, mod), ioTagSuffixes = mod.ConnectionTagSuffixes, r,
        };
    });

    [McpServerTool(Name = "UpdateModule"), Description("修改已有 I/O 模块属性（导出→原位改→覆盖导入→回读）：address（IP 或槽号）、rpiMs（修改所有 Connection 的 RPI 毫秒）、inhibited、ekey（Disabled/CompatibleModule/ExactMatch）、majorFault、description（空串=清除）。")]
    public static Task<CallToolResult> UpdateModule(Session s,
        [Description("模块名")] string name,
        [Description("新 IPv4 或新槽号，可空")] string? address = null,
        [Description("新 RPI 毫秒（1..750000），可空")] double? rpiMs = null,
        [Description("是否禁用连接，可空")] bool? inhibited = null,
        [Description("Disabled / CompatibleModule / ExactMatch，可空")] string? ekey = null,
        [Description("连接故障触发主故障，可空")] bool? majorFault = null,
        [Description("新描述；空串=清除，可空")] string? description = null) => Tool.Run(s, nameof(UpdateModule), async p =>
    {
        var m = await s.ModelAsync();
        var mod = m.Modules.FirstOrDefault(x => ProjectModel.Cmp.Equals(x.Name, name))
            ?? throw new UserError($"找不到模块 {name}");
        if (ProjectModel.Cmp.Equals(mod.Name, "Local")) throw new UserError("不能修改控制器本体 Local 模块");
        if (rpiMs is < 1.0 or > 750000.0) throw new UserError($"rpiMs={rpiMs} 越界（允许 1..750000 ms）");
        string? normEKey = ekey is null ? null : L5xBuilder.NormalizeEKey(ekey);

        var upType = (string?)mod.Element.Elements("Ports").Elements("Port").FirstOrDefault(pt => (string?)pt.Attribute("Upstream") == "true")?.Attribute("Type") ?? "";
        if (address is not null)
        {
            if (upType.Equals("Ethernet", StringComparison.OrdinalIgnoreCase)) ValidateIp(address);
            else
            {
                if (!int.TryParse(address.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot) || slot < 1)
                    throw new UserError($"机架模块 {name} 的槽号必须是 ≥ 1 的整数，实际「{address}」");
                var clash = m.Modules.FirstOrDefault(x => !ProjectModel.Cmp.Equals(x.Name, mod.Name)
                    && ProjectModel.Cmp.Equals(x.ParentModule, mod.ParentModule)
                    && string.Equals(x.Address, address.Trim(), StringComparison.OrdinalIgnoreCase));
                if (clash is not null) throw new UserError($"父模块 {mod.ParentModule} 的槽位 {address.Trim()} 已被模块 {clash.Name} 占用");
            }
        }

        var file = s.NewWorkFile("modupd");
        await p!.PartialExportToXmlFileAsync($"Controller/Modules/Module[@Name='{mod.Name}']", file);
        var d = XDocument.Load(file);
        var me = d.Descendants("Module").First(x => ProjectModel.Cmp.Equals((string?)x.Attribute("Name"), mod.Name) && (string?)x.Attribute("Use") != "Reference");

        if (inhibited is not null) me.SetAttributeValue("Inhibited", inhibited.Value ? "true" : "false");
        if (majorFault is not null) me.SetAttributeValue("MajorFault", majorFault.Value ? "true" : "false");
        if (description is not null)
        {
            me.Elements("Description").Remove();
            if (description.Length > 0) me.AddFirst(L5xBuilder.Cdata("Description", description));
        }
        if (normEKey is not null)
        {
            var ek = me.Element("EKey");
            if (ek is null) me.AddFirst(new XElement("EKey", new XAttribute("State", normEKey)));
            else ek.SetAttributeValue("State", normEKey);
        }
        if (address is not null)
        {
            var up = me.Elements("Ports").Elements("Port").FirstOrDefault(pt => (string?)pt.Attribute("Upstream") == "true")
                ?? throw new UserError($"模块 {mod.Name} 没有 Upstream 端口，无法修改 address");
            up.SetAttributeValue("Address", address.Trim());
        }
        if (rpiMs is not null)
        {
            var conns = me.Descendants("Connection").ToList();
            if (conns.Count == 0) throw new UserError($"模块 {mod.Name} 没有可修改 RPI 的 Connection 节点");
            long rpiUs = (long)Math.Round(rpiMs.Value * 1000.0);
            foreach (var c in conns) c.SetAttributeValue("RPI", rpiUs);
        }

        L5xBuilder.Save(d, file);
        await p.PartialImportFromXmlFileAsync("Controller", file, ImportCollisionOptions.OverwriteOnColl);
        s.MarkChanged("updateModule", null, null, mod.Name);

        var m2 = await s.ModelAsync();
        var mod2 = m2.Modules.First(x => ProjectModel.Cmp.Equals(x.Name, mod.Name));
        var rpis = mod2.Element.Descendants("Connection").Select(c => long.TryParse((string?)c.Attribute("RPI"), out var u) ? u / 1000.0 : (double?)null).ToList();
        return new
        {
            updated = mod2.Name,
            address = mod2.Address,
            inhibited = mod2.Inhibited,
            ekey = (string?)mod2.Element.Element("EKey")?.Attribute("State"),
            majorFault = string.Equals((string?)mod2.Element.Attribute("MajorFault"), "true", StringComparison.OrdinalIgnoreCase),
            description = mod2.Element.Element("Description")?.Value.Trim(),
            rpiMs = rpis,
        };
    });
}
