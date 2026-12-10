# C09_Production：计件 + 批次 + 班次产量统计

## 功能需求
1. 工件传感器 `Part_Sensor` 每次上升沿触发计件 +1，同时累加当前批次 `Batch_Count`、当班产量 `Shift_Count`、历史总产量 `Total_Count` 以及对应当前小时（`Current_Hour` 0..23）的分时产量 `Hourly_Count[Current_Hour]`。
2. 当 `Batch_Count >= Batch_Target` 时置位批次达标标志 `Batch_Full`。
3. 按下 `Batch_Reset_PB`（上升沿）清零当前批次计数与达标标志，不影响当班产量。
4. 按下 `Shift_Reset_PB`（上升沿）换班清零当班产量、当前批次计数并用 `FLL` 清零 24 小时数组。

## 标签表
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `Part_Sensor` | BOOL | 0 | 工件光电传感器 |
| `Batch_Target` | DINT | 10 | 单批次目标件数 |
| `Current_Hour` | DINT | 0 | 当前小时索引(0..23) |
| `Batch_Reset_PB` / `Shift_Reset_PB` | BOOL | 0 / 0 | 批次清零 / 换班清零按钮 |
| `Batch_Count` / `Shift_Count` / `Total_Count` | DINT | 0 | 批次 / 当班 / 总产量 |
| `Batch_Full` | BOOL | 0 | 批次达标标志 |
| `Hourly_Count` | DINT[24] | 0 | 24 小时分时产量数组 |
| `ONS_Part` / `ONS_BatchRst` / `ONS_ShiftRst` | BOOL | 0 | 上升沿存储位 |
| `Part_Pulse` | BOOL | 0 | 单扫描计件脉冲 |

## 写法要点
- 数组下标写入前必须做 `0 <= Current_Hour <= 23` 边界保护，防止控制器运行时报数组越界主故障（Major Fault）。
- 换班清空 24 元素数组使用 `FLL(0,Hourly_Count[0],24)` 一步清零。

## 踩坑与解决
- 本案例一次性通过静态检查与真编译。
