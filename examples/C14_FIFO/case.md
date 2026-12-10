# C14_FIFO：FFL/FFU 先进先出队列 + COP 数组快照拷贝

## 功能需求
1. 使用 `FFL` / `FFU` 指令及共用 `CONTROL` 结构管理容量为 8 的工件编号先进先出队列 `FIFO_Queue[0..7]`。
2. `Load_PB` 上升沿且队列未满（`XIO(FIFO_Ctl.DN)`）时，将 `Part_ID_In` 入队；`Unload_PB` 上升沿且队列非空（`XIO(FIFO_Ctl.EM)`）时，将队首工件编号出队至 `Part_ID_Out`。
3. `Snapshot_PB` 上升沿触发 `COP(FIFO_Queue[0], Queue_Snapshot[0], 8)`，将当前队列完整拷贝至备份快照数组。
4. `Clear_PB` 上升沿或首扫描清空队列、控制字和出队值；实时输出队列长度 `Queue_Count`、满标志 `Queue_Full`、空标志 `Queue_Empty`。

## 标签表
| 标签名 | 数据类型 | 初值 | 说明 |
|---|---|---|---|
| `Part_ID_In` | DINT | 0 | 待入队工件编号 |
| `Load_PB` / `Unload_PB` / `Snapshot_PB` / `Clear_PB` | BOOL | 0 | 入队 / 出队 / 快照 / 清空触发命令 |
| `FIFO_Queue` | DINT[8] | 0 | FIFO 工件编号队列数组 |
| `Queue_Snapshot` | DINT[8] | 0 | COP 拷贝的快照数组 |
| `FIFO_Ctl` | CONTROL | LEN=8 | FFL/FFU 共用控制结构 |
| `Part_ID_Out` | DINT | 0 | 最近出队工件编号 |
| `Queue_Count` | DINT | 0 | 当前队列元素个数 |
| `Queue_Full` / `Queue_Empty` | BOOL | 0 / 0 | 队列满 / 空状态 |
| `ONS_Load` / `ONS_Unload` / `ONS_Snap` / `ONS_Clear` | BOOL | 0 | 上升沿存储位 |

## 写法要点
- `FFL` 和 `FFU` 必须共用同一个 `CONTROL` 标签，数组操作数必须写首元素 `FIFO_Queue[0]` 而非 `FIFO_Queue[FIFO_Ctl.POS]`。
- 入队前判 `XIO(FIFO_Ctl.DN)`、出队前判 `XIO(FIFO_Ctl.EM)`，防止满队覆盖或空队读旧值。

## 踩坑与解决
- 本案例一次性通过静态检查与真编译。
