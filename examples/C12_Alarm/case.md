# C12_Alarm：ALMD 数字报警 + 确认/复位与声光输出

## 功能需求
1. 使用 `ConfigureInstructionAlarm` 创建控制器级 `ALARM_DIGITAL` 报警实例 `ALMD_HighLevel`（严重度 800、最小持续 500 ms、需确认、锁存型）。
2. 在逻辑中调用 `ALMD(ALMD_HighLevel, Ack_PB, Reset_PB, Disable_Alm, Enable_Alm)`，实现报警触发、确认、复位及禁/使能控制。
3. 映射 `Alm_Active`（激活）与 `Alm_Unacked`（激活且未确认），未确认时驱动蜂鸣器 `Horn_Out`，激活或未确认时点亮指示灯 `Lamp_Out`。

## 标签表
### 控制器级标签
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `ALMD_HighLevel` | ALARM_DIGITAL | Severity=800, MinDurationPRE=500, AckRequired=true, Latched=true | 高液位数字量报警实例 |

### 程序级标签（`C12_Alarm`）
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `Alarm_Input` | BOOL | 0 | 报警触发输入 |
| `Ack_PB` / `Reset_PB` | BOOL | 0 / 0 | 报警确认 / 复位按钮 |
| `Disable_Alm` / `Enable_Alm` | BOOL | 0 / 0 | 报警禁用 / 使能命令 |
| `Alm_Active` / `Alm_Unacked` | BOOL | 0 / 0 | 报警激活 / 未确认状态 |
| `Horn_Out` / `Lamp_Out` | BOOL | 0 / 0 | 蜂鸣器 / 指示灯输出 |

## 写法要点
- RLL 下的 `ALMD` 指令为 5 操作数：`ALMD(Instance, ProgAck, ProgReset, ProgDisable, ProgEnable)`，报警触发条件由梯级前置条件输入。

## 踩坑与解决
- **坑**：初版梯级写了 `ALMD_HighLevel.InAlarmUnacked`，`CheckProject` 未报错，但 `VerifyProject` 真编译报 `RxCMP_E_OPERAND_INVALIDMEMSPEC- 成员指定符无效`。
- **解决**：`ALARM_DIGITAL` 结构中表示确认状态的成员是 `.Acked`（无 `.InAlarmUnacked`），改为 `XIC(ALMD_HighLevel.InAlarm)XIO(ALMD_HighLevel.Acked)OTE(Alm_Unacked);` 后真编译一次性通过。
