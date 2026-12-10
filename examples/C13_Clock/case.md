# C13_Clock：GSV 读 WallClockTime 定时启停泵

## 功能需求
1. 使用 `GSV(WallClockTime,,LocalDateTime,Clock_Local[0])` 读取控制器本地年/月/日/时/分/秒/微秒（7 个 DINT），提取小时 `Clock_Local[3]` 和分钟 `Clock_Local[4]`。
2. 按设定的启动时间（默认 08:30）与停止时间（默认 17:00）自动启停水泵 `Pump_Run`；支持日内窗口（如 08:30–17:00）与跨午夜窗口（如 22:00–06:00）。
3. 串接定时总使能 `Schedule_Enable` 与急停保护 `EStop_OK`。
4. 预留离线测试开关 `Use_Sim_Time`：默认 0 走实时 `GSV`；置 1 时改读 `Sim_Hour`/`Sim_Minute`，便于离线回归测试时间窗判定逻辑。

## 标签表
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `Clock_Local` | DINT[7] | 0 | WallClockTime.LocalDateTime 数组 |
| `Use_Sim_Time` | BOOL | 0 | 离线测试开关（0=GSV实时, 1=模拟时钟） |
| `Sim_Hour` / `Sim_Minute` | DINT | 0 / 0 | 离线测试用时/分 |
| `Schedule_Enable` / `EStop_OK` | BOOL | 1 / 1 | 定时总使能 / 急停正常 |
| `Start_Hour` / `Start_Min` | DINT | 8 / 30 | 启动时刻（默认 08:30） |
| `Stop_Hour` / `Stop_Min` | DINT | 17 / 0 | 停止时刻（默认 17:00） |
| `Cur_Hour` / `Cur_Min` | DINT | 0 / 0 | 当前有效时/分 |
| `Cur_Total_Min` / `Start_Total_Min` / `Stop_Total_Min` | DINT | 0 | 换算后的当日总分钟数(0..1439) |
| `In_Window` | BOOL | 0 | 处于定时运行窗口内 |
| `Pump_Run` | BOOL | 0 | 泵运行输出 |

## 写法要点
- 将“时:分”统一换算为 `Hour * 60 + Min` 再比较，既简洁又能优雅支持跨午夜窗口。

## 踩坑与解决
- 本案例一次性通过静态检查与真编译。
