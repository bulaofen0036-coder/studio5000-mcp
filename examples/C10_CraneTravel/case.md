# C10_CraneTravel：天车大车行走控制

## 功能需求
1. 支持正反向点动手柄控制，双向互锁，仅在急停正常、变频器就绪、无故障锁存且未触及对应方向终点限位时输出变频器启动信号。
2. 开闸延时保护：变频器启动信号发出后，经 `Brake_Open_Dly_Ms`（默认 300 ms）建立励磁转矩后再打开机械抱闸 `Brake_Release`；停机或故障时立即抱闸。
3. 两档速度给定：运行时默认给出一档低速 `Speed1_Hz`（15 Hz）；当二档命令 `Cmd_Spd2 = 1` 且未触及对应方向减速限位时给出二档高速 `Speed2_Hz`（45 Hz）；触及减速限位强制降回一档。
4. 故障字按位锁存：`Fault_Word.0`=急停、`.1`=变频器故障、`.2`=未就绪时给行走命令、`.3`=正反命令同时有效。所有故障源恢复且手柄回零后，按复位清零整个故障字。

## 标签表
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `EStop_OK` / `VFD_Ready` / `VFD_Fault` | BOOL | 1 / 1 / 0 | 急停 / 变频器就绪 / 变频器故障 |
| `Cmd_Fwd` / `Cmd_Rev` / `Cmd_Spd2` | BOOL | 0 | 正向 / 反向 / 二档手柄命令 |
| `Limit_Fwd_Slow` / `Limit_Fwd_Stop` | BOOL | 0 | 正向减速 / 终点停止限位 |
| `Limit_Rev_Slow` / `Limit_Rev_Stop` | BOOL | 0 | 反向减速 / 终点停止限位 |
| `Reset_PB` | BOOL | 0 | 故障复位按钮 |
| `Speed1_Hz` / `Speed2_Hz` | REAL | 15.0 / 45.0 | 一档 / 二档频率给定(Hz) |
| `Brake_Open_Dly_Ms` | DINT | 300 | 开闸延时(ms) |
| `VFD_Run_Fwd` / `VFD_Run_Rev` | BOOL | 0 | 变频器正/反转启动输出 |
| `Brake_Release` | BOOL | 0 | 抱闸打开输出 |
| `Freq_Ref_Hz` | REAL | 0.0 | 输出频率给定(Hz) |
| `T_BrakeOpen` | TIMER | PRE=300 | 开闸延时定时器 |
| `Fault_Word` | DINT | 0 | 按位故障锁存字（Bit0..3） |
| `Any_Fault` | BOOL | 0 | 任意故障汇总标志 |

## 写法要点
- 起重机行走安全要求：复位前必须确认手柄已回零（`XIO(Cmd_Fwd)XIO(Cmd_Rev)`），防止复位瞬间飞车。
- 频率给定采用“先赋一档、条件满足再覆盖二档”的梯级顺序，结构清晰无竞争。

## 踩坑与解决
- 本案例一次性通过静态检查与真编译。
