using System.ComponentModel;
using ModelContextProtocol.Server;

namespace AbMcp.Server.Tools;

[McpServerToolType]
public static class GuideTools
{
    internal static IEnumerable<string> TopicNames => Topics.Keys;

    static readonly Dictionary<string, string> Topics = new(StringComparer.OrdinalIgnoreCase)
    {
        ["instructions"] = "V37 指令目录：GetInstructionInfo(mnemonic) 返回操作数、结构类型、语言状态及真编译样例（含标签）。ListSupportedInstructions(source=rockwell-logix,target=rockwell-logix) 查看覆盖统计。pending 表示未测；pass 只证明样例的具体类型组合通过编译。",
        ["rung"] = """
            写指令前先 GetInstructionInfo(mnemonic) 查询 V37 已验证写法。
            梯级中性文本（WriteRungs 的 text）：
            - 指令串联直接相连：XIC(Start)XIO(Stop)OTE(Motor);  结尾分号可省，工具会补。
            - 并联分支用 [ , ]：[XIC(Start),XIC(Motor)]XIO(Stop)OTE(Motor);  分支可嵌套。
            - 操作数：标签、成员（Tmr.DN）、数组（Arr[3]、Arr[Idx]）、位（Word.5）、常量（10、1.5、16#FF）、程序标签不加前缀。
            - 定时器：TON(Tmr,5000,0)  ←（TIMER 标签, 预设 ms, 累计）；计数器 CTU(Cnt,10,0)。WriteRungs 会把预设和累计写进标签的 PRE/ACC 初值，CreateTags 建 TIMER/COUNTER 时不用另给值；ReadRoutine 回读时这两个操作数显示为 ?，用 GetTag 看 PRE。
            - 运算：ADD(A,B,Dest) MOVE(Src,Dest) CPT(Dest,A*2+B) CMP(A>B) EQ(A,B) GT(A,B) LT(A,B)。
            - 子程序：JSR(Routine,0)；带参数时 JSR(Routine,1,In1,Out1)，被调例程首条用 SBR、末尾用 RET。
            - 空梯级不行，占位用 NOP();
            - WriteRungs 先做语法和 V37 助记符预检，例如新写梯级用 MOVE 而非 MOV。用 CheckProject 检查引用与常见操作数错误，并用 VerifyProject 确认真编译结果。编写固定数组下标时核对标签维度。
            """,
        ["st"] = """
            写指令前先查询目录，区分原生调用与等效 ST 表达式。
            Logix ST（WriteStRoutine 的 code）：
            - 赋值 :=，每条语句以 ; 结尾；比较 = 和 <>；逻辑 AND OR NOT XOR；取模 MOD。
            - IF c THEN ... ELSIF c THEN ... ELSE ... END_IF;  CASE x OF 1: ...; 2,3: ...; ELSE ... END_CASE;
            - FOR i := 0 TO 9 BY 1 DO ... END_FOR;  WHILE c DO ... END_WHILE;  REPEAT ... UNTIL c END_REPEAT;
            - 没有 DINT_TO_REAL / INT_TO_REAL 之类转换函数（编译报 RxSTX_E_INSTR_NOT_ALLOWED），数值类型自动转换；取整用 TRUNC(x)。
            - 定时器在 ST 里用 TONR/TOFR（FBD_TIMER 类型）或在 RLL 里用 TON；ST 里调用指令写法：TONR(MyFbdTimer);
            - 注释：// 行注释，(* 块注释 *)，/* */ 也行。
            - ST 语法错（如 IF 缺 END_IF）导入不报，编译才报；本工具导入前做块配对预检。
            """,
        ["tags"] = """
            标签：
            - 名字：字母/下划线开头，≤40 字符，不能连续两个下划线、不能以下划线结尾；不区分大小写。
            - 作用域：程序标签只在本程序可见并遮蔽同名控制器标签；跨程序共享用控制器标签。
            - CreateTags 一次可建多个。tags 是 JSON 数组字符串。value 支持标量、字符串、数组和结构，例如 [{"name":"Offsets","dataType":"DINT","dimensions":"3","value":[1,2,3]}]。
            - GetTag 返回整棵值树。改标量或字符串用 SetTagValue，改结构或数组成员用 SetTagStructureValue。SaveProject 将离线初值写入 ACD。
            - 删除被引用的标签 SDK 也会照删（留下悬空引用）；DeleteComponents 默认先查引用再删。
            """,
        ["udt"] = """
            UDT：
            - CreateDataType 成员类型可以是基本类型、其他 UDT、TIMER 等内置结构；BOOL 自动打包（每 8 个一个隐藏 SINT 宿主）。
            - 被标签使用的 UDT 不能直接改结构；先建新 UDT 或删标签。
            """,
        ["verify"] = """
            校验与定位：
            - VerifyProject 调用 SDK Build；看 result.built、result.realCompile 和错误码。
            - 普通控制器（5069/1756 等）返回 realCompile=true, proxyCompile=false。
            - 1769（CompactLogix 5370）原生 SDK Build 为空操作；VerifyProject 默认（proxyOn1769=true）自动通过 5069-L330ER 代理工程执行「必错哨兵 + 真编译」并返回 proxyCompile=true；若传 proxyOn1769=false 则明确返回 realCompile=false 及原因。
            - SDK 编译失败只给错误码（如 RxCMP_E_OPERAND_TAGNOTFOUND），没有位置；本工具补两层：
              ① CheckProject 静态检查（毫秒级，给梯级号/行号）；② LocateBuildError 用真编译器二分（例程清空/梯级换 NOP 再编译，结束恢复原样并回读核对）。
            - 编译失败约 0.2 秒，通过约 1~5 秒；二分一般 5~15 次编译。
            - 常见码：OPERAND_TAGNOTFOUND 未定义标签；AUDIT_INVALIDOPTYPE 操作数类型错；RxSTX_E_TAG_NOT_FOUND ST 未定义；RxSTX_E_INSTR_NOT_ALLOWED ST 不支持的函数。
            """,
        ["limits"] = """
            已知限制（SDK 2.0.861 + V37）：
            - 冷建或冷开可能需要数分钟。默认 stdio 连接共用常驻服务，每个客户端有独立工程租约，服务最多保留两个 SDK 工程句柄。可用 ServerStatus 查看状态，用 ConfigureWarmTemplates 配置空闲预热型号。
            - 只有离线功能在本服务里开放；下载/在线/切模式需要控制器或 Logix Echo，后续再接。
            - 用 WriteFbdRoutine / WriteSfcRoutine 提交 graph JSON 创建图形例程。replace=true 整体替换已有图；用 ReadRoutine 回读结构。
            - 编译错误没有原生位置信息，靠静态检查 + 二分补齐；ST 只能定位到例程（再配合静态诊断给行号）。
            - 用 SearchModuleCatalog 查可用型号，AddModule 建目录模块，AddGenericEthernetModule 建通用以太网模块。用 GetModule 核对模块和生成的 I/O 标签。
            - 一切改动在 SaveProject 前只在内存里；关闭时有未保存改动会拒绝。
            """,
        ["aoi"] = """
            CreateAoi 中 parameters、localTags、routines 均为 JSON 数组字符串，字段名不区分大小写。先建它依赖的 UDT/AOI。
            - 参数：{name, dataType, usage: Input|Output|InOut, required, visible, defaultData, description}；InOut 不能给默认值。
            - 本地标签：{name, dataType, dimensions, defaultData, description}；defaultData 为 JSON 初值，TIMER 写 {"PRE":2000}。
            - 例程：{name: Logic|Prescan|Postscan|EnableInFalse, type: RLL|ST, rungs:[{text,comment}] 或 code: ST 原文}。EnableIn/EnableOut 自动补。
            - 梯形图调用：实例在前，再按定义顺序列全部 Required 参数，例如 MotorBlk(Blk1,StartBit,RunBit);  实例标签类型就是 AOI 名。Visible 的可选参数经实例成员访问（Blk1.Param）。
            - GetAois 回读接口、本地标签和缺省值。
            最小完整示例（真编译通过）：
            1) CreateAoi:
            {"name":"MotorBlk","parameters":"[{\"name\":\"Start\",\"dataType\":\"BOOL\",\"usage\":\"Input\",\"required\":true},{\"name\":\"Run\",\"dataType\":\"BOOL\",\"usage\":\"Output\",\"required\":true}]","localTags":"[{\"name\":\"T_Fb\",\"dataType\":\"TIMER\",\"defaultData\":{\"PRE\":2000}}]","routines":"[{\"name\":\"Logic\",\"type\":\"RLL\",\"rungs\":[{\"text\":\"XIC(Start)OTE(Run);\"},{\"text\":\"XIC(Run)TON(T_Fb,2000,0);\"}]}]"}
            2) CreateTags（程序 MainProgram）: [{"name":"Blk1","dataType":"MotorBlk"},{"name":"StartBit","dataType":"BOOL"},{"name":"RunBit","dataType":"BOOL"}]
            3) WriteRungs: MotorBlk(Blk1,StartBit,RunBit);
            """,
        ["fbd"] = """
            【何时用】
            用功能块图（FBD）表达连续过程控制、模拟量运算、锁存/限幅或 AOI 图形化连线。

            【调用顺序】
            1. CreateProgram（若空白新工程尚未建程序，先建如 MainProgram）。
            2. CreateTags：先创建输入/输出标签以及每个 Block 对应的结构实例标签（如 FBD_MATH / FBD_TIMER / FBD_COMPARE 等）。
            3. WriteFbdRoutine：提交 graph JSON（sheets/nodes/wires）写入 FBD 例程；覆盖已有例程传 replace=true。
            4. WriteRungs / WriteStRoutine：在主例程中用 JSR 调用该 FBD 例程（否则静态检查可能提示未调用）。
            5. CheckProject → VerifyProject：静态检查并真编译确认。

            【最小可用示例】
            1) CreateTags:
            {"tags":"[{\"name\":\"FbdInA\",\"dataType\":\"DINT\"},{\"name\":\"FbdInB\",\"dataType\":\"DINT\"},{\"name\":\"FbdOut\",\"dataType\":\"DINT\"},{\"name\":\"AddBlk\",\"dataType\":\"FBD_MATH\"}]"}
            2) WriteFbdRoutine:
            {"program":"MainProgram","name":"FbdDemo","replace":true,"graph":"{\"sheets\":[{\"name\":\"Calc\",\"nodes\":[{\"key\":\"a\",\"kind\":\"IRef\",\"operand\":\"FbdInA\"},{\"key\":\"b\",\"kind\":\"IRef\",\"operand\":\"FbdInB\"},{\"key\":\"add\",\"kind\":\"Block\",\"type\":\"ADD\",\"operand\":\"AddBlk\"},{\"key\":\"out\",\"kind\":\"ORef\",\"operand\":\"FbdOut\"}],\"wires\":[{\"from\":\"a\",\"to\":\"add\",\"toPin\":\"SourceA\"},{\"from\":\"b\",\"to\":\"add\",\"toPin\":\"SourceB\"},{\"from\":\"add\",\"fromPin\":\"Dest\",\"to\":\"out\"}]}]}"}

            【常见报错及处理】
            - 「例程已存在」：改写已有 FBD 例程必须显式传 replace=true。
            - Block 引脚名或实例类型不匹配（编译报 RxCMP_E_*）：先用 GetInstructionInfo 查指令支持的 FBD 结构类型（如 ADD 对应 FBD_MATH，引脚 SourceA/SourceB/Dest）。
            - 反馈回路报环路错误：在闭合回线的 wire 上加 "feedback": true。
            """,
        ["sfc"] = """
            【何时用】
            用顺序功能图（SFC）表达步进工艺流程、状态机、条件跳转及并发/选择分支。

            【调用顺序】
            1. CreateProgram（若空白新工程尚未建程序，先建如 MainProgram）。
            2. CreateTags：创建动作与转换条件引用的业务标签（SFC 的 Step/Action/Transition 结构标签会由 WriteSfcRoutine 自动生成在程序作用域）。
            3. WriteSfcRoutine：提交 graph JSON（steps/transitions/stops/branches/links），至少包含一个 initial=true 的初始步。
            4. WriteRungs / WriteStRoutine：在主例程用 JSR 调用该 SFC 例程。
            5. CheckProject → VerifyProject：静态检查并真编译确认。

            【最小可用示例】
            1) CreateTags:
            {"tags":"[{\"name\":\"SfcGo\",\"dataType\":\"BOOL\"},{\"name\":\"SfcStepVal\",\"dataType\":\"DINT\"}]"}
            2) WriteSfcRoutine:
            {"program":"MainProgram","name":"SfcDemo","replace":true,"graph":"{\"steps\":[{\"name\":\"S0_Init\",\"initial\":true,\"actions\":[{\"name\":\"Act0\",\"qualifier\":\"N\",\"st\":\"SfcStepVal := 1;\"}]}],\"transitions\":[{\"name\":\"T0_Start\",\"condition\":\"SfcGo\"}],\"stops\":[{\"name\":\"Done\"}],\"links\":[{\"from\":\"S0_Init\",\"to\":\"T0_Start\"},{\"from\":\"T0_Start\",\"to\":\"Done\"}]}"}

            【常见报错及处理】
            - 缺少初始步或 links 端点名拼错：必须恰好指定初始步（initial=true），links 的 from/to 必须严格匹配 step/transition/stop/branch 的 name。
            - Action ST 语法错误（如缺少分号或用了不支持的转换函数）：ST 动作内每条语句以分号结尾，转换条件是布尔表达式（不要写分号或赋值 :=）。
            - 覆盖已有 SFC 例程失败：传 replace=true。
            """,
        ["alarm"] = """
            【何时用】
            需要离散/模拟量报警配置：
            - 5069/1756（5380/5580）：支持 Tag-Based Alarm（ConfigureTagAlarm）、UDT 级报警（ConfigureDataTypeAlarm）以及指令报警 ALMD/ALMA（ConfigureInstructionAlarm）。
            - 1769（CompactLogix 5370）：SDK 拒绝配置型 Tag-Based Alarm，改用 ConfigureInstructionAlarm 建立 ALARM_DIGITAL（ALMD）或 ALARM_ANALOG（ALMA）并在逻辑中调用指令。

            【调用顺序】
            1. 空白新工程先 CreateProgram("MainProgram", mainRoutine="MainRoutine") + CreateTask("MainTask", "CONTINUOUS", programs="[\"MainProgram\"]")。
            2. Tag-Based Alarm：CreateTags → ConfigureTagAlarm → GetAlarms 回读 → VerifyProject。
            3. 指令报警（ALMD/ALMA）：ConfigureInstructionAlarm → WriteRungs（写入 ALMD/ALMA 指令）→ VerifyProject。
            4. UDT 报警：CreateDataType → ConfigureDataTypeAlarm → CreateTags（实例化 UDT）→ VerifyProject。

            【最小可用示例】
            1) CreateTags:
            {"tags":"[{\"name\":\"MotorTrip\",\"dataType\":\"BOOL\"}]"}
            2) ConfigureTagAlarm:
            {"tagName":"MotorTrip","alarmName":"MotorTripAlarm","conditionType":"TRIP","severity":800,"message":"Motor tripped"}
            3) ConfigureInstructionAlarm:
            {"name":"PumpAlmd","alarmType":"ALARM_DIGITAL","parameters":"{\"Severity\":\"800\",\"AckRequired\":\"true\",\"Latched\":\"true\"}"}
            4) WriteRungs（调用 ALMD 指令）:
            {"program":"MainProgram","routine":"MainRoutine","mode":"append","rungs":"[{\"text\":\"XIC(MotorTrip)ALMD(PumpAlmd,0,0,0,0);\"}]"}

            【常见报错及处理】
            - 1769 调 ConfigureTagAlarm 被 SDK 拒绝：1769 硬件不支持 Tag-Based Alarm，改用 ConfigureInstructionAlarm(ALARM_DIGITAL) + ALMD 指令。
            - UDT 报警报错「成员不存在」：input 必须以成员名匹配 UDT 非隐藏成员（如 .Fault）。
            - 严重度越界：severity 必须在 1..1000 之间。
            """,
        ["motion"] = """
            【何时用】
            配置运动控制组（MOTION_GROUP）、虚拟轴（AXIS_VIRTUAL）、CIP 伺服轴（AXIS_CIP_DRIVE）及笛卡尔坐标系（COORDINATE_SYSTEM），并在逻辑中使用运动指令（MSO/MSF/MAJ/MAM/MAS）。

            【调用顺序】
            1. 空白新工程先 CreateProgram("MainProgram", mainRoutine="MainRoutine") + CreateTask("MainTask", "CONTINUOUS", programs="[\"MainProgram\"]")。
            2. ConfigureMotionGroup：先建立运动组（每个控制器只能有一个 MOTION_GROUP）。
            3. CreateAxis：创建 AXIS_VIRTUAL（纯离线可真编译）或 AXIS_CIP_DRIVE（需先用 AddModule 添加 CIP Motion 驱动器并提供匹配通道的 V37 单轴导出 axisTemplate）。
            4. CreateCoordinateSystem（可选）：把同组 1..3 根轴组合成笛卡尔坐标系。
            5. CreateTags（创建 MOTION_INSTRUCTION 控制字标签）→ WriteRungs（写入 MAJ/MAM/MAS/MSO 等运动指令）→ VerifyProject。

            【最小可用示例】
            1) ConfigureMotionGroup:
            {"name":"MotionGrp","coarseUpdateUs":4000}
            2) CreateAxis:
            {"name":"VirtAxis1","group":"MotionGrp","axisType":"AXIS_VIRTUAL","conversionConstant":10000,"maximumSpeed":100,"maximumAcceleration":500,"maximumDeceleration":500}
            3) CreateTags（运动指令控制字）:
            {"tags":"[{\"name\":\"JogCmd\",\"dataType\":\"BOOL\"},{\"name\":\"JogCtrl\",\"dataType\":\"MOTION_INSTRUCTION\"}]"}
            4) WriteRungs（虚拟轴点动 MAJ，枚举项用 V37 数值码）:
            {"program":"MainProgram","routine":"MainRoutine","mode":"append","rungs":"[{\"text\":\"XIC(JogCmd)MAJ(VirtAxis1,JogCtrl,0,10.0,1,100.0,0,100.0,0,0,0,0,2,0,1,0,0);\"}]"}

            【常见报错及处理】
            - 「已有运动组」：控制器只允许一个 MOTION_GROUP，修改周期请传 replace=true。
            - AXIS_CIP_DRIVE 报错「缺 driveModule / axisTemplate」：CIP 轴必须绑定已添加的 2198 CIP 驱动模块；离线创建的 CIP 轴默认未选电机且速度/减速限值为 0，在 Studio 5000 GUI 里还要选电机和设限值。
            - MSO/MSF 用于 AXIS_VIRTUAL 编译失败：虚拟轴无需伺服使能，MSO/MSF 仅适用于物理/CIP 驱动轴，虚拟轴直接用 MAJ/MAM/MAS。
            - MAJ/MAM 编译报 RxCMP_E_OPERAND_TAGNOTFOUND：L5X 中性文本里 MAJ/MAM 的单位、曲线、合并等枚举参数必须写数字码（不要写 "Units per sec" 等英文文本），用 GetInstructionInfo("MAJ") 查已验证写法。
            """,
        ["safety"] = """
            【何时用】
            使用 GuardLogix 安全控制器（如 5069-L320ERS2、1756-L83ES 等）创建安全任务、安全程序、安全标签，或查询/管理安全锁定、安全签名与 SNN。

            【调用顺序】
            1. CreateProject：选择 GuardLogix 型号（如 5069-L320ERS2，可通过 ListProcessorTypes(filter="ERS") 查询）。
            2. CreateSafetyProgram：新建安全程序（若尚无安全任务则自动建 SafetyTask）、主 RLL 例程与初始 BOOL 安全标签。
            3. WriteRungs：在安全程序主例程中编写安全梯级逻辑。
            4. GetSafetyLockState / GetSafetySignature / GetSafetyNetworkNumber：查询安全状态。
            5. CheckProject → VerifyProject：静态检查并真编译确认。

            【最小可用示例】
            1) CreateProject:
            {"path":"C:\\\\ab_work\\\\SafetyDemo.ACD","processorType":"5069-L320ERS2","name":"SafetyDemo","revision":37}
            2) CreateSafetyProgram:
            {"name":"SafetyProg","tags":"[\"EStopOk\",\"SafeOut\"]","task":"SafetyTask","periodMs":20,"priority":10}
            3) WriteRungs:
            {"program":"SafetyProg","routine":"MainRoutine","mode":"replace","rungs":"[{\"text\":\"XIC(EStopOk)OTE(SafeOut);\"}]"}

            【常见报错及处理】
            - 「当前控制器不支持安全功能」：必须使用 GuardLogix 型号（型号含 S，如 5069-L320ERS2 / 1756-L83ES），普通 5069-L330ER 不支持。
            - GenerateSafetySignature 报需在线：V37 SDK 规定生成安全签名要求控制器处于 Online 状态，离线仅可查询或删除已有签名（DeleteSafetySignature 需传 confirm=true）。
            - 安全任务周期/优先级越界：periodMs 须在 1..500 ms，priority 须在 1..15。
            """,
        ["bulk"] = """
            【何时用】
            需要从零批量装配大量 L5X 片段（如 UDT + AOI + 标签 + 多程序 + 任务）生成完整 ACD 并真编译，且希望逐片段拿到带行列号的导入错误报告与二分定位。

            【调用顺序】
            1. 准备各分类 L5X 片段文件（按依赖顺序编号：01_types.L5X → 02_aois.L5X → 03_tags.L5X → 04_programs.L5X → 05_tasks.L5X）。
            2. 编写 manifest.json（指定 acd、processor、name、revision、overwrite、steps、build、locate、fastVerify）。
            3. 调用 AssembleProgram(manifest)（常驻服务自动使用独立工作槽，并可配合 fastVerify=true 复用同句柄省去 330s 重开）。
            4. 检查返回的 importFailed、built、code、located；全部通过后产出即目标 ACD。

            【最小可用示例】
            1) manifest.json 内容:
            {"acd":"C:\\\\ab_work\\\\BulkDemo.ACD","processor":"5069-L330ER","name":"BulkDemo","revision":37,"overwrite":true,"build":true,"locate":true,"fastVerify":true,"steps":[{"file":"C:\\\\ab_work\\\\01_tags.L5X","collision":"overwrite"},{"file":"C:\\\\ab_work\\\\02_prog.L5X","collision":"overwrite"}]}
            2) AssembleProgram:
            {"manifest":"C:\\\\ab_work\\\\manifest.json","proxy":true,"sentinel":true}

            【常见报错及处理】
            - 「目标 ACD 已存在」：在 manifest.json 中设 "overwrite": true 或更换 acd 路径。
            - 「装配需要独立的服务内工作槽 / project_busy」：常驻服务最多 2 个句柄，装配需预留 2 个空槽，请先 CloseProject 释放其他会话占用的工程。
            - 某片段报 XMLSrv_E_IMPORT_ABORTED：直接查看返回项中的 importLog（含具体 Line/Column 和原因），修正该片段后重跑。
            """,
    };

    /// <summary>供单元测试校验的 6 个新增主题代表性工具调用参数 JSON（与上面指南原文保持一致）。</summary>
    internal static readonly IReadOnlyList<(string Topic, string ToolName, string ArgsJson)> GuideExampleCalls =
    [
        ("fbd", "CreateTags", """{"tags":"[{\"name\":\"FbdInA\",\"dataType\":\"DINT\"},{\"name\":\"FbdInB\",\"dataType\":\"DINT\"},{\"name\":\"FbdOut\",\"dataType\":\"DINT\"},{\"name\":\"AddBlk\",\"dataType\":\"FBD_MATH\"}]"}"""),
        ("fbd", "WriteFbdRoutine", """{"program":"MainProgram","name":"FbdDemo","replace":true,"graph":"{\"sheets\":[{\"name\":\"Calc\",\"nodes\":[{\"key\":\"a\",\"kind\":\"IRef\",\"operand\":\"FbdInA\"},{\"key\":\"b\",\"kind\":\"IRef\",\"operand\":\"FbdInB\"},{\"key\":\"add\",\"kind\":\"Block\",\"type\":\"ADD\",\"operand\":\"AddBlk\"},{\"key\":\"out\",\"kind\":\"ORef\",\"operand\":\"FbdOut\"}],\"wires\":[{\"from\":\"a\",\"to\":\"add\",\"toPin\":\"SourceA\"},{\"from\":\"b\",\"to\":\"add\",\"toPin\":\"SourceB\"},{\"from\":\"add\",\"fromPin\":\"Dest\",\"to\":\"out\"}]}]}"}"""),
        ("sfc", "CreateTags", """{"tags":"[{\"name\":\"SfcGo\",\"dataType\":\"BOOL\"},{\"name\":\"SfcStepVal\",\"dataType\":\"DINT\"}]"}"""),
        ("sfc", "WriteSfcRoutine", """{"program":"MainProgram","name":"SfcDemo","replace":true,"graph":"{\"steps\":[{\"name\":\"S0_Init\",\"initial\":true,\"actions\":[{\"name\":\"Act0\",\"qualifier\":\"N\",\"st\":\"SfcStepVal := 1;\"}]}],\"transitions\":[{\"name\":\"T0_Start\",\"condition\":\"SfcGo\"}],\"stops\":[{\"name\":\"Done\"}],\"links\":[{\"from\":\"S0_Init\",\"to\":\"T0_Start\"},{\"from\":\"T0_Start\",\"to\":\"Done\"}]}"}"""),
        ("alarm", "ConfigureTagAlarm", """{"tagName":"MotorTrip","alarmName":"MotorTripAlarm","conditionType":"TRIP","severity":800,"message":"Motor tripped"}"""),
        ("alarm", "ConfigureInstructionAlarm", """{"name":"PumpAlmd","alarmType":"ALARM_DIGITAL","parameters":"{\"Severity\":\"800\",\"AckRequired\":\"true\",\"Latched\":\"true\"}"}"""),
        ("motion", "ConfigureMotionGroup", """{"name":"MotionGrp","coarseUpdateUs":4000}"""),
        ("motion", "CreateAxis", """{"name":"VirtAxis1","group":"MotionGrp","axisType":"AXIS_VIRTUAL","conversionConstant":10000,"maximumSpeed":100,"maximumAcceleration":500,"maximumDeceleration":500}"""),
        ("safety", "CreateSafetyProgram", """{"name":"SafetyProg","tags":"[\"EStopOk\",\"SafeOut\"]","task":"SafetyTask","periodMs":20,"priority":10}"""),
        ("aoi", "CreateAoi", """{"name":"MotorBlk","parameters":"[{\"name\":\"Start\",\"dataType\":\"BOOL\",\"usage\":\"Input\",\"required\":true},{\"name\":\"Run\",\"dataType\":\"BOOL\",\"usage\":\"Output\",\"required\":true}]","localTags":"[{\"name\":\"T_Fb\",\"dataType\":\"TIMER\",\"defaultData\":{\"PRE\":2000}}]","routines":"[{\"name\":\"Logic\",\"type\":\"RLL\",\"rungs\":[{\"text\":\"XIC(Start)OTE(Run);\"},{\"text\":\"XIC(Run)TON(T_Fb,2000,0);\"}]}]"}"""),
        ("bulk", "AssembleProgram", """{"manifest":"C:\\ab_work\\manifest.json","proxy":true,"sentinel":true}"""),
    ];

    [McpServerTool(Name = "GetAuthoringGuide", ReadOnly = true), Description("编写指南与实测坑：topic = instructions / rung / st / tags / udt / aoi / verify / limits / fbd / sfc / alarm / motion / safety / bulk / convert；空=列出主题。")]
    public static string GetAuthoringGuide([Description("主题，可空")] string? topic = null)
    {
        if (string.IsNullOrWhiteSpace(topic)) return J.S(new { topics = Topics.Keys });
        return Topics.TryGetValue(topic.Trim(), out var t) ? t : J.S(new { error = $"没有主题 {topic}", topics = Topics.Keys });
    }
}
