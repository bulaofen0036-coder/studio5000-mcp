# Studio 5000 V37 典型工程案例库（5069-L330ER）

本案例库共包含 14 个典型工业 PLC 工程案例，全部在同一工程 `AbCases.ACD`（控制器 `5069-L330ER`，Studio 5000 V37，10 ms 周期任务 `MainTask`）中完成静态检查（0 错误）与 SDK 真编译验证。

每个案例目录均包含：
- `case.md`：功能需求、标签表、写法要点与踩坑记录
- `calls.json`：通过 `abmcp` 重建该案例的实际成功 MCP 调用序列
- `program.L5X`：导出的程序 L5X（涉及 UDT/AOI 的另附 `udt_*.L5X` / `aoi_*.L5X`）

## 案例一览表

| 编号 | 名称 | 语言 | 用到的指令 / 特性 | 难度 |
|---|---|---|---|---|
| C01 | [C01_StartStop](./C01_StartStop/case.md) — 电机启保停 + 急停 + 过载锁存 + 复位 | RLL | XIC, XIO, OTE, OTL, OTU, S:FS | 入门 |
| C02 | [C02_FwdRev](./C02_FwdRev/case.md) — 正反转互锁 + 前后限位 + 换向延时 | RLL | XIC, XIO, OTE, OTL, OTU, TON, GT, MOVE | 入门 |
| C03 | [C03_StarDelta](./C03_StarDelta/case.md) — 星三角启动（星→间隔→角，互锁） | RLL | XIC, XIO, OTE, OTL, OTU, TON, GT, MOVE | 入门 |
| C04 | [C04_AnalogAlarm](./C04_AnalogAlarm/case.md) — 模拟量标定 + 高高/高/低/低低报警（回差+延时确认） | RLL | CPT, CMP, LT, GT, MOVE, TON, OTL, OTU, OTE | 中级 |
| C05 | [C05_PID](./C05_PID/case.md) — 液位 PID 控制（手动/自动无扰切换、输出限幅、急停保护） | ST | PID (ST), IF/ELSIF/ELSE, S:FS | 中级 |
| C06 | [C06_ValveAOI](./C06_ValveAOI/case.md) — 阀门 AOI（开/关命令、到位反馈、超时故障、手动/自动） | RLL | AOI (AOI_Valve), Prescan, TON, GT, MOVE, OTL, OTU | 中级 |
| C07 | [C07_MotorArray](./C07_MotorArray/case.md) — 电机 UDT 数组 + ST FOR 循环批量处理 8 台电机 | ST | UDT (UDT_Motor), ST FOR..TO..BY..DO, ARRAY[8], OR | 中级 |
| C08 | [C08_Sequence](./C08_Sequence/case.md) — 混料罐顺序控制（进料A→进料B→搅拌→排料→回初始） | RLL | EQ, CMP, MOVE, TON, RES, OTL, OTU, OTE | 中级 |
| C09 | [C09_Production](./C09_Production/case.md) — 计件 + 批次 + 班次产量统计（上升沿、批次清零、按小时累计） | RLL | ONS, ADD, CMP, GT, MOVE, FLL | 入门 |
| C10 | [C10_CraneTravel](./C10_CraneTravel/case.md) — 天车大车行走（正反/变频器/开闸延时/两档速度/限位/故障字） | RLL | XIC, XIO, OTE, OTL, OTU, TON, MOVE, CMP, Bit Access | 高级 |
| C11 | [C11_Message](./C11_Message/case.md) — MSG 读另一台 PLC 数组（CIP Data Table Read） | RLL | MSG (MESSAGE), TON, ONS, ADD, MOVE | 高级 |
| C12 | [C12_Alarm](./C12_Alarm/case.md) — ALMD 数字报警 + 确认/复位 | RLL | ALMD (ALARM_DIGITAL), ConfigureInstructionAlarm | 中级 |
| C13 | [C13_Clock](./C13_Clock/case.md) — GSV 读 WallClockTime，按设定时:分定时启停泵 | RLL | GSV (WallClockTime.LocalDateTime), CPT, CMP, MOVE | 中级 |
| C14 | [C14_FIFO](./C14_FIFO/case.md) — FFL/FFU 先进先出队列 + COP 数组拷贝 | RLL | FFL, FFU, COP, FLL, RES, ONS, CONTROL | 中级 |
