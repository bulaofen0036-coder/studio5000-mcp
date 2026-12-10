# C03_StarDelta：星三角降压启动（星→间隔→角，互锁）

## 功能需求
1. 按下启动按钮后，主接触器 `KM_Main` 与星形接触器 `KM_Star` 立即吸合，开始星形降压启动定时（默认 3000 ms）。
2. 星形定时到达后，立即断开 `KM_Star`，进入灭弧死区间隔定时（默认 100 ms），期间 `KM_Star` 和 `KM_Delta` 均断开。
3. 死区间隔结束后且确认 `KM_Star` 已断开，吸合三角形接触器 `KM_Delta` 进入全压运行。
4. `KM_Star` 与 `KM_Delta` 双向软件互锁；过载或急停触发时立即断开全部接触器并锁存故障，需故障消除后手动复位。

## 标签表
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `Start_PB` | BOOL | 0 | 启动按钮 |
| `Stop_NC` | BOOL | 1 | 停止按钮（常闭，1=正常） |
| `EStop_OK` | BOOL | 1 | 急停正常（1=正常） |
| `Overload_Trip` | BOOL | 0 | 过载热继跳闸 |
| `Reset_PB` | BOOL | 0 | 故障复位按钮 |
| `Star_Time_Ms` | DINT | 3000 | 星形运行时间(ms) |
| `Switch_Gap_Ms` | DINT | 100 | 星→角切换死区间隔(ms) |
| `Fault_Latched` | BOOL | 0 | 故障锁存 |
| `Run_Cmd` | BOOL | 0 | 运行保持标志 |
| `KM_Main` | BOOL | 0 | 主接触器 |
| `KM_Star` | BOOL | 0 | 星形接触器 |
| `KM_Delta` | BOOL | 0 | 三角形接触器 |
| `T_Star` | TIMER | PRE=3000 | 星形运行定时器 |
| `T_Gap` | TIMER | PRE=100 | 切换间隔定时器 |

## 写法要点
- 死区间隔定时器 `T_Gap` 串接 `XIC(T_Star.DN)XIO(KM_Star)`，确保星形接触器先断开再计时，杜绝相间短路。
- 星形/间隔时间通过 `MOVE` 实时同步到 `T_Star.PRE` / `T_Gap.PRE`，现场调试可直接改设定值。

## 踩坑与解决
- 本案例一次性通过静态检查与真编译。
