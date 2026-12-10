# C06_ValveAOI：标准开关阀 AOI（手自动、到位反馈、动作超时故障）

## 功能需求
1. 封装可复用阀门控制功能块 `AOI_Valve`，支持自动/手动切换（`AutoMode = 1` 走自动命令，否则走手动命令）。
2. 根据开到位限位 `FbOpened` 与关到位限位 `FbClosed` 输出互斥的 `IsOpened` / `IsClosed` 状态。
3. 动作超时检测：发开阀命令后在 `TimeoutMs` 内未收到 `FbOpened`，或发关阀命令后在 `TimeoutMs` 内未收到 `FbClosed`，锁存 `FaultTimeout` 并切断开阀输出。
4. 反馈异常检测：`FbOpened` 与 `FbClosed` 同时为 1 时立即锁存故障。
5. 故障锁存后需通过 `ResetFault` 复位，且 AOI 带 `Prescan` 首扫描例程清零输出与锁存。

## 标签表（程序 `C06_ValveAOI`）
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `Valve_Inlet` | AOI_Valve | - | 进料阀 AOI 实例 |
| `V1_AutoMode` | BOOL | 1 | 自动模式（1=自动，0=手动） |
| `V1_AutoOpenCmd` | BOOL | 0 | 自动开阀命令 |
| `V1_ManOpenCmd` | BOOL | 0 | 手动开阀命令 |
| `V1_FbOpened` | BOOL | 0 | 开到位限位反馈 |
| `V1_FbClosed` | BOOL | 1 | 关到位限位反馈 |
| `V1_ResetFault` | BOOL | 0 | 故障复位 |
| `V1_TimeoutMs` | DINT | 3000 | 动作超时时间(ms) |
| `V1_OutOpen` | BOOL | 0 | 开阀线圈输出 |
| `V1_IsOpened` / `V1_IsClosed` | BOOL | 0 / 0 | 开到位/关到位状态 |
| `V1_Fault` | BOOL | 0 | 超时或双限位故障锁存 |

## 写法要点
- AOI 内部严格不访问控制器标签，全部通过参数接口传递；定时器和中间标志放 `localTags`。
- `CreateAoi` 必须先于引用该 AOI 的程序标签创建。

## 踩坑与解决
- 本案例与 `aoi_AOI_Valve.L5X` 一次性通过真编译。
