# C04_AnalogAlarm：模拟量标定 + 四级液位报警（带回差与延时确认）

## 功能需求
1. 将模拟量原始通道值 `AI_Raw`（0..27648）线性标定为工程量液位 `Level_m`（0.0..5.0 m）。
2. 检测通道断线或严重超量程（`AI_Raw < -500` 或 `AI_Raw > 29000`），置位 `AI_Fault` 并抑制误报警。
3. 提供高高（4.5 m）、高（4.0 m）、低（1.0 m）、低低（0.5 m）四级报警，所有报警均带回差（默认 0.1 m）防止边界抖动，并带延时确认（默认 500 ms）消除瞬时毛刺。

## 标签表
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `AI_Raw` | DINT | 0 | 模拟量原始值（0..27648） |
| `Raw_Min` / `Raw_Max` | REAL | 0.0 / 27648.0 | 原始量程上下限 |
| `Eng_Min` / `Eng_Max` | REAL | 0.0 / 5.0 | 工程量上下限(m) |
| `Level_m` | REAL | 0.0 | 标定后液位(m) |
| `HH_Lim` / `H_Lim` / `L_Lim` / `LL_Lim` | REAL | 4.5 / 4.0 / 1.0 / 0.5 | 四级报警阈值(m) |
| `Deadband` | REAL | 0.1 | 报警回差(m) |
| `Delay_Ms` | DINT | 500 | 报警延时确认(ms) |
| `AI_Fault` | BOOL | 0 | 通道断线/超量程故障 |
| `HH_Cond` / `H_Cond` / `L_Cond` / `LL_Cond` | BOOL | 0 | 四级带回差条件锁存 |
| `T_HH` / `T_H` / `T_L` / `T_LL` | TIMER | PRE=500 | 四级报警延时定时器 |
| `Alm_HH` / `Alm_H` / `Alm_L` / `Alm_LL` | BOOL | 0 | 四级报警最终输出 |

## 写法要点
- 线性标定前用 `GT(Raw_Max,Raw_Min)` 防除零。
- 高类报警采用 `Level_m >= Lim` 置位、`Level_m <= Lim - Deadband` 复位；低类报警反之。

## 踩坑与解决
- 本案例一次性通过静态检查与真编译。
