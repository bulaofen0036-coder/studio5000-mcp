# C07_MotorArray：电机 UDT 数组 + ST FOR 循环批量处理 8 台电机

## 功能需求
1. 定义通用电机结构体 `UDT_Motor`（含命令、反馈、故障输入、复位、输出、故障锁存及运行毫秒/秒/小时统计）。
2. 实例化 8 台电机数组 `Motors[0..7]`，在 ST 例程中使用 `FOR` 循环统一执行故障锁存、单台/全局复位、运行输出与运行时间累加。
3. 实时汇总当前运行台数 `Running_Count`、故障台数 `Fault_Count`、任意故障标志 `Any_Fault`、8 位故障掩码 `Fault_Mask` 及 8 台累计总运行秒数 `Total_RunSec`。

## 标签表（程序 `C07_MotorArray`）
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `Motors` | UDT_Motor[8] | - | 8 台电机控制结构数组 |
| `EStop_OK` | BOOL | 1 | 全局急停正常 |
| `Reset_All` | BOOL | 0 | 一键复位全部故障 |
| `Scan_Ms` | DINT | 10 | 任务扫描周期(ms) |
| `Running_Count` | DINT | 0 | 当前运行电机数 |
| `Fault_Count` | DINT | 0 | 当前故障电机数 |
| `Any_Fault` | BOOL | 0 | 任意电机故障汇总 |
| `Fault_Mask` | DINT | 0 | 8 位故障掩码（Bit 0..7 对应电机 0..7） |
| `Total_RunSec` | DINT | 0 | 8 台累计运行总秒数 |
| `i` / `bitVal` | DINT | 0 / 1 | 循环索引与位掩码移位临时变量 |

## 写法要点
- Logix ST 没有 `DINT_TO_REAL` 等类型转换函数，写 `Motors[i].RunSec / 3600.0` 会自动按 REAL 运算。
- 用 `bitVal := 1` 每轮乘 2 构造位掩码，避免动态位索引兼容问题。

## 踩坑与解决
- 本案例与 `udt_UDT_Motor.L5X` 一次性通过真编译。
