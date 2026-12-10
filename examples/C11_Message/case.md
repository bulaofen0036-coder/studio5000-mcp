# C11_Message：MSG 读远程 PLC 数组（CIP Data Table Read）

## 功能需求
1. 配置控制器级 `MESSAGE` 标签 `MSG_ReadRemote`，使用 `CIP Data Table Read` 通过以太网路径 `2, 192.168.1.20` 读取远程 PLC 的 `Remote_Send_Buf[0]`（10 个 DINT）至本地控制器级数组 `Remote_Read_Buf[0]`。
2. 支持周期轮询（默认 500 ms）与手动单次触发读取，触发前互锁 `MSG_ReadRemote.EN` 避免重入。
3. 统计读取成功次数 `Done_Count`、失败次数 `Err_Count`、记录最近一次错误码 `Last_Err_Code` 并锁存通信故障 `Comm_Fault`，支持手动复位统计与故障。

## 标签表
### 控制器级标签
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `Remote_Read_Buf` | DINT[10] | 0 | 本地接收远程数组缓冲区 |
| `MSG_ReadRemote` | MESSAGE | CIP Data Table Read | 通信消息控制结构（路径 `2, 192.168.1.20`） |

### 程序级标签（`C11_Message`）
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `Enable_Poll` / `Trigger_Now` / `Reset_Stats` | BOOL | 0 | 周期轮询使能 / 手动触发 / 复位统计 |
| `Poll_Interval_Ms` | DINT | 500 | 轮询周期(ms) |
| `T_Poll` | TIMER | PRE=500 | 轮询周期定时器 |
| `Msg_Trig` | BOOL | 0 | MSG 触发线圈 |
| `Done_Count` / `Err_Count` / `Last_Err_Code` | DINT | 0 | 成功数 / 失败数 / 最近错误码 |
| `Comm_Fault` | BOOL | 0 | 通信故障锁存 |

## 写法要点
- Logix 硬约束：`MESSAGE` 标签及其本地目标数组标签都必须建在**控制器作用域**，不能建在程序作用域。

## 踩坑与解决
- 本案例一次性通过静态检查与真编译。
