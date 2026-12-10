# C05_PID：液位 PID 控制（手动/自动无扰切换、输出限幅与急停保护）

## 功能需求
1. 使用 Logix 标准 `PID` 指令对 0.0..5.0 m 液位进行闭环调节，输出 0.0..100.0% 阀门开度。
2. 支持手动/自动无扰切换：自动运行期间持续将 `Man_Out_Pct` 跟踪到当前实际输出，切回手动时输出不跳变；手动切自动时以当前 `SO` 为起点无扰切入。
3. 对手动给定及最终阀门开度执行上下限幅（默认 0.0..100.0%）。
4. 急停拍下（`EStop_OK = 0`）时强制切至手动模式并将阀门开度清零。

## 标签表
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `LevelCtrl` | PID | - | 液位 PID 控制结构 |
| `MasterDummy` | PID | - | 级联主环占位（未用） |
| `PV_Level` | REAL | 0.0 | 当前液位测量值(m) |
| `SP_Level` | REAL | 2.5 | 液位设定值(m) |
| `Tieback_Pct` | REAL | 0.0 | 手动跟踪回授值(%) |
| `CV_Raw` | REAL | 0.0 | PID 原始控制输出(%) |
| `InHold_Bit` / `InHold_Val` | BOOL / REAL | 0 / 0.0 | 保持位与保持值 |
| `Auto_Mode` | BOOL | 0 | 自动模式选择（1=自动，0=手动） |
| `EStop_OK` | BOOL | 1 | 急停正常 |
| `Man_Out_Pct` | REAL | 0.0 | 手动输出给定(%) |
| `Out_Min_Pct` / `Out_Max_Pct` | REAL | 0.0 / 100.0 | 输出限幅下/上限(%) |
| `Kp` / `Ki` / `Kd` | REAL | 2.0 / 0.2 / 0.0 | PID 增益参数 |
| `Valve_Out_Pct` | REAL | 0.0 | 调节阀最终开度输出(%) |
| `Is_Auto` / `Is_Manual` | BOOL | 0 / 0 | 当前自动/手动状态 |
| `Prev_Auto` | BOOL | 0 | 上周期自动记忆（无扰切换） |

## 写法要点
- `PID` 指令配置为 10 ms 刷新周期（`LevelCtrl.UPD := 0.01`），与 `MainTask` 周期严格一致。
- ST 中同样支持 `S:FS` 首扫描系统位，用于上电安全初始化。

## 踩坑与解决
- **坑**：最初尝试使用 `PIDE` 指令并建 `PID_ENHANCED` 类型标签时，`abmcp` 的 `CreateTags` 预检报 `数据类型 PID_ENHANCED 在工程里不存在`（白名单遗漏该内置类型，已上报改进）。
- **解决**：改用 `PID` 指令 + `PID` 内置类型（白名单已收录）并在 ST 中调用，真编译一次性通过。
