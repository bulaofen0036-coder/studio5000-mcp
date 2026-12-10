# abmcp：Studio 5000 Logix Designer V37 的 MCP 服务

abmcp 把 Rockwell Logix Designer SDK 2.0 封装成一组 MCP（Model Context Protocol）工具，让 AI 助手离线新建、读取、修改、编译和保存 Studio 5000 Logix Designer V37 工程（ControlLogix / CompactLogix / GuardLogix）。

- 工程常驻内存：打开一次之后，每个读写操作和真编译只要几毫秒到几秒。
- 写入后可以用 SDK 真编译验证，编译失败时自动定位到出错的例程和梯级。
- 覆盖梯形图（RLL）、结构化文本（ST）、功能块图（FBD）、顺序功能图（SFC）、UDT、AOI、I/O 模块、报警、运动、安全程序等常用工程对象。
- 自带 14 个典型工程案例和编写指南，AI 可以照着写。

范围：离线工程编辑。下载、上载和在线监控由 Studio 5000 自己完成。

## 环境要求

| 项 | 要求 |
|---|---|
| 操作系统 | Windows 10/11 x64 |
| Studio 5000 Logix Designer | V37，已激活授权 |
| Logix Designer SDK | 2.0（随 Studio 5000 安装或单独安装，默认路径 `C:\Users\Public\Documents\Studio 5000\Logix Designer SDK\`） |
| .NET | .NET 8 SDK（构建）；32 位 .NET 运行时（SDK 拉起的 32 位 `LdSdkServer.exe` 需要） |

SDK 属于 Rockwell Automation，本仓库不包含也不分发 SDK 的任何文件。构建时 `nuget.config` 从本机 SDK 安装目录还原 `RockwellAutomation.LogixDesigner.CSClient` 包，其余依赖走 nuget.org。

## 构建

```powershell
git clone <本仓库地址> abmcp
cd abmcp
dotnet build src/AbMcp.Server/AbMcp.Server.csproj -c Release -o bin
dotnet test tests/AbMcp.Analysis.Tests -c Release
dotnet test tests/AbMcp.Serve.Tests -c Release
```

SDK 装在别的目录时，改 `nuget.config` 里 `rockwell-local` 的路径。

## 接入 MCP 客户端

abmcp 走 stdio。以 Claude Code 为例：

```powershell
claude mcp add abmcp -- <abmcp 目录>\bin\abmcp.exe
```

其他客户端（Codex、Cursor、Claude Desktop 等）在各自的 MCP 配置里把命令指向 `bin\abmcp.exe` 即可。客户端连上后先调 `Bootstrap`：它报告环境、当前打开的工程和推荐的下一步。

## 运行模式

| 命令 | 说明 |
|---|---|
| `abmcp.exe` | 默认。作为 stdio MCP 服务，自动连接或拉起本机常驻服务 |
| `abmcp.exe serve [--idle-hours=8] [--warm-name=名称] [--no-warm]` | 手动运行常驻服务 |
| `abmcp.exe --in-process` | 单进程模式，直接在 MCP 进程里调用 SDK |
| `abmcp.exe assemble <manifest.json>` | 命令行按清单整批装配并编译 |
| `abmcp.exe export <ACD> <xpath> <输出.L5X> …` | 只读打开工程，局部导出 |

常驻服务：
- 按当前 Windows 用户的命名管道通信，默认最多同时持有两个工程，FIFO 串行执行 SDK 调用；同一工程重复打开会复用句柄。
- 空闲时预热一个 V37 `5069-L330ER` 模板，`CreateProject` 命中模板时不到 1 秒。
- 冷开或冷建一次工程约 330 秒。客户端单次调用超时短于这个时间时，服务端照常完成并保持工程打开，稍后调 `Bootstrap` 看 `project` 字段即可接着用。
- 工程所有者可用 `ShareProject` 生成邀请，另一个会话用 `AttachProject` 加入。

环境变量：

| 变量 | 作用 | 默认 |
|---|---|---|
| `ABMCP_WORK` | 工作区（导出快照、导入片段） | `%LOCALAPPDATA%\abmcp\work` |
| `ABMCP_EXAMPLES` | 案例库目录 | 程序目录旁的 `examples` |
| `ABMCP_MODULE_CATALOG` | 外部模块目录 XML，扩充 `SearchModuleCatalog`（可指向开源项目 L5Sharp 的 `ModuleDefinitions.xml`） | 内置目录 |

服务日志：`%LOCALAPPDATA%\abmcp\serve.log`。

## 工具

| 类 | 工具 |
|---|---|
| 环境与指南 | `Bootstrap`、`Doctor`、`GetAuthoringGuide`、`GetInstructionInfo`、`ListSupportedInstructions`、`ListExamples`、`GetExample` |
| 工程 | `ListProcessorTypes`、`CreateProject`、`OpenProject`（ACD/L5X/L5K）、`SaveProject`、`SaveProjectAs`、`CloseProject`、`ConvertProject`（旧版本升到 V37）、`ChangeControllerType`、`CommPath`、`GetControllerProperties`、`SetControllerProperties` |
| 读 | `GetProjectOverview`、`ListTags`、`GetTag`、`ReadRoutine`、`GetDataTypes`、`GetAois`、`ListModules`、`SearchLogic`、`FindTagUsages`、`ExportComponent`、`GetCallTree`、`FindUnusedComponents`、`CompareProjects` |
| 写 | `CreateTags`、`UpdateTag`、`SetTagValue`、`SetTagDescription`、`SetTagStructureValue`、`SetTagMemberComments`、`CreateStringType`、`CreateDataType`、`UpdateDataType`、`CreateTask`、`UpdateTask`、`CreateProgram`、`UpdateProgram`、`ScheduleProgram`、`CreateRoutine`、`SetProgramMainRoutine`、`WriteRungs`、`WriteStRoutine`、`WriteStLines`、`WriteFbdRoutine`、`WriteSfcRoutine`、`ImportL5X`、`DeleteComponents` |
| AOI | `CreateAoi`、`UpdateAoi`、`WriteAoiRungs`、`SetRungComment` |
| 程序参数 | `ListProgramParameters`、`CreateProgramParameters`、`DeleteProgramParameters`、`ListParameterConnections`、`CreateParameterConnection`、`DeleteParameterConnection` |
| I/O | `SearchModuleCatalog`、`GetModule`、`AddModule`、`AddGenericEthernetModule`、`UpdateModule`、`ReadEquipment`、`ImportEquipment` |
| 通讯 | `ConfigureMessageTag`、`GetMessageConfig` |
| 报警与趋势 | `ListAlarms`、`ConfigureTagAlarm`、`ConfigureDataTypeAlarm`、`ConfigureInstructionAlarm`、`ListTrends`、`CreateTrend` |
| 运动 | `GetMotionConfig`、`ConfigureMotionGroup`、`CreateAxis`、`CreateCoordinateSystem`、`WriteCamProfile` |
| 安全（GuardLogix） | `CreateSafetyProgram`、`GetSafetySignature`、`GenerateSafetySignature`、`DeleteSafetySignature`、`GetSafetyLockState`、`SafetyLock`、`SafetyUnlock`、`SetSafetyPassword`、`GetSafetyNetworkNumber` |
| 多语言 | `GetLocalizedDocs`、`SetLocalizedDocs` |
| 批量与工程化 | `AssembleProgram`、`ImportPointList`、`ImportTagsCsv`、`ExportTagsCsv`、`RenameTag`、`ReplaceInLogic`、`ExportProjectReport`、`CheckProjectHealth` |
| 校验 | `CheckProject`（静态检查，毫秒级）、`VerifyProject`（SDK 真编译，失败自动定位）、`LocateBuildError` |
| 常驻服务（仅默认常驻模式） | `ServerStatus`、`ConfigureWarmTemplates`、`ResetProject`、`ShareProject`、`AttachProject` |

推荐流程：`Bootstrap` → `OpenProject` / `CreateProject` → `GetProjectOverview`、`ReadRoutine` → 写入 → `CheckProject` → `VerifyProject` → `SaveProject`。写之前先看 `GetAuthoringGuide(topic)` 和 `GetInstructionInfo`。`RenameTag`、`ReplaceInLogic` 默认只预览，核对后再执行。

## 已完成的能力

- **工程生命周期**：新建空工程（可选预热模板秒建）、打开 ACD/L5X/L5K、另存、换控制器型号、旧版本工程升级到 V37。
- **读模型**：工程总览、标签（含离线值树）、例程逻辑、UDT、AOI、模块、交叉引用、调用树、未使用对象、两个工程逐项对比。
- **写入**：标签、字符串类型、UDT、任务、程序、例程；梯形图按位置追加 / 插入 / 替换 / 删除；ST 整段或按行写；FBD 图页与 SFC 步/转移由结构化描述生成；删除前先查引用。
- **AOI**：定义参数和本地标签、写 AOI 梯形图、梯级注释；梯形图里调用 AOI 时按定义顺序检查操作数。
- **I/O 与通讯**：模块目录检索、添加和修改本地/以太网模块、通用以太网模块、设备清单导入导出、MSG 标签配置。
- **报警、趋势、运动、安全**：标签报警与指令报警（ALMD/ALMA）、UDT 报警定义、趋势；运动组、轴、坐标系、凸轮曲线；安全程序、安全签名、安全锁、安全网络号。
- **批量与工程化**：按清单整批导入片段并真编译（可选当次必错哨兵确认是真编译）、点表 / CSV 批量建标签、全工程改名与替换（默认预览）、工程报告与健康检查。
- **校验与定位**：静态检查（V37 指令目录、操作数类型、旧助记符、未索引数组等）在毫秒级给出问题；真编译失败时用二分法定位到例程和梯级，定位在工程副本上进行，原工程不受影响。
- **1769（CompactLogix 5370）**：SDK 对这一系列的编译不产生代码，`AssembleProgram` 可同时装配 5069 代理工程（清单同目录的 `manifest.proxy.json`）做真编译。
- **指南与案例**：`GetAuthoringGuide` 按主题给出语法、调用顺序、最小示例和常见报错（梯形图、ST、标签、UDT、AOI、FBD、SFC、报警、运动、安全、批量装配等）；`examples/` 里 14 个案例（启停、正反转、星三角、模拟量报警、PID、阀门 AOI、电机数组、顺序控制、产量统计、行走机构、MSG、报警、时钟定时、FIFO）都经真编译，附建出它们的 MCP 调用序列。

## 编写要点（V37）

- 梯形图用新助记符 `MOVE`、`EQ/NE/LT/LE/GT/GE`、`LIMIT`、`TRUNC`；旧名 `MOV`、`EQU`、`GRT`、`LIM` 在 V37 编译失败。
- 分支写成 `[A,B]`；调用 AOI 时操作数为实例加全部 Required 参数，按定义顺序。
- 新建的工程是空的，先 `CreateTask` 再 `CreateProgram`。
- 改完先 `VerifyProject` 再 `SaveProject`；`SaveProject` 之前改动只在内存里。

## 目录

| 路径 | 内容 |
|---|---|
| `src/AbMcp.Analysis/` | L5X 读模型、静态检查、交叉引用、梯级解析、工程对比（不依赖 SDK） |
| `src/AbMcp.Server/` | MCP 服务：工程会话、局部导入片段生成、全部工具、常驻服务 |
| `data/` | V37 指令目录、内置结构类型表、FBD 引脚表 |
| `examples/` | 14 个典型工程案例 |
| `tests/` | 静态分析与常驻服务的单元测试、stdio 协议冒烟脚本 |

## 依赖说明

`Microsoft.Extensions.Hosting` 和 `System.Text.Json` 固定在 10.x：升到 11.x 后服务启动即报 `MissingMethodException`。

## 许可证

MIT，见 [LICENSE](LICENSE)。
