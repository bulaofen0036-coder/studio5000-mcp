# C08_Sequence：混料罐顺序控制（RLL 状态机）

## 功能需求
1. 顺序工艺流程：初始态（步 0）→ 按启动进入进料 A（步 10，开 `Valve_A` 至液位 ≥ 1.5 m）→ 进料 B（步 20，开 `Valve_B` 至液位 ≥ 3.0 m）→ 搅拌定时（步 30，开 `Motor_Mixer` 持续 3000 ms）→ 排料（步 40，开 `Valve_Drain` 至液位 ≤ 0.1 m）→ 置位 `Batch_Done` 并回到初始态（步 0）。
2. 任意时刻急停拍下（`EStop_OK = 0`）或按下停止按钮（`Stop_PB = 1`），立即切断所有阀门与搅拌电机，复位搅拌定时器并无条件返回初始步 0。

## 标签表
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `Start_PB` / `Stop_PB` | BOOL | 0 / 0 | 启动 / 停止回初始按钮 |
| `EStop_OK` | BOOL | 1 | 急停正常 |
| `Level_m` | REAL | 0.0 | 混料罐当前液位(m) |
| `Target_A_m` / `Target_B_m` / `Empty_Level_m` | REAL | 1.5 / 3.0 / 0.1 | 各阶段液位阈值(m) |
| `Mix_Time_Ms` | DINT | 3000 | 搅拌定时(ms) |
| `Step_No` | DINT | 0 | 当前步号（0/10/20/30/40） |
| `Batch_Done` | BOOL | 0 | 批次完成标志 |
| `Valve_A` / `Valve_B` / `Motor_Mixer` / `Valve_Drain` | BOOL | 0 | 各阶段执行机构输出 |
| `T_Mix` | TIMER | PRE=3000 | 搅拌定时器 |

## 写法要点
- 步号按 0/10/20/30/40 间隔编号，方便后续插入中间工艺步。
- 状态转移与输出映射分离，每条输出均串接 `XIC(EStop_OK)`，保证急停瞬时安全。

## 踩坑与解决
- 本案例一次性通过静态检查与真编译。
