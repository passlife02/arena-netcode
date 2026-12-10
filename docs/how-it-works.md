# 这一层到底是怎么跑的

## 1. 报文

四种包，全部小端、`BinaryWriter` 手写，没有用 JSON（每帧都要发的东西不划算）。

| 包 | 方向 | 字段 |
|---|---|---|
| `Hello (1)` | C → S | 无 |
| `Welcome (2)` | S → C | `playerId` |
| `Input (3)` | C → S | `playerId` · `Seq` · `moveX/moveY` · `dash` · `aimX/aimY` · `fire` · `viewLagMs` |
| `Snapshot (4)` | S → C | `tick` · 2×`PlayerState` · `bullet[]` |

`PlayerState` 里带 `ackSeq`：服务器告诉客户端"你第 N 帧的输入我收到了、也用上了"。
一个快照约 60~90 字节，20 Hz 下就是 1.2~1.8 KB/s，实测 2.1 KB/s（含包头与 UDP 封装开销）。

## 2. 服务器

固定步长 0.05 s，`Update` 里累加时间、够一个 tick 才推进一次（不跟渲染帧率走）。

```
Pump()       收包：Hello → 回 Welcome；Input → ApplyInput
ApplyInput   如果 input.Seq <= 已应用序号，直接丢（乱序/重复都不怕）
             同时把 input.ViewLagMs 折成回溯 tick 数存进 _rewind
Tick()       用"每个玩家最后一次输入"推进模拟 → 写 ackSeq → 广播快照
```

## 3. 客户端

```
Frame(dt, input)
  1. 20 Hz 采样一次输入，塞进 pending 队列，发出去（带上 ViewLagMs）
  2. 立刻用这条输入在本地预测推进（按键零延迟的手感来源）
  3. 收到快照 → Reconcile
```

`Reconcile` 三步：

1. 把本地状态**回滚**到快照里的服务器状态；
2. 丢掉 `Seq <= ackSeq` 的输入（服务器已经算过了）；
3. 把剩下的输入**按顺序重放**一遍。

重放后如果位置和预测位置差得远，就记一次修正。预测准的时候这一步的结果几乎和预测一致，
所以 60 ms 下 20 秒跑出 **0 次修正** —— 这就是"预测对了"的证据。

**为什么日志里还有 50 cm 位置差？** 因为客户端比服务器超前约 0.1 秒（RTT/2 + 一个 tick），
5 m/s × 0.1 s ≈ 50 cm。这个差值是**时间差**不是误差，衡量预测好坏要看回滚次数与回滚幅度。

## 4. 远端插值

远端玩家不预测，只回放：每个快照存成 `(时间, 位置)` 样本，渲染时取
`当前时间 - 100ms` 落在哪两个样本之间，线性插值。所以画面里对方比你晚 100 ms，但不抖、不瞬移。
测试 `RemoteEntity_InterpolatesWithoutJumps` 就是在守这条：单帧位移超过速度上限就当失败。

## 5. 确定性

`ArenaSim` 不读 `Time.deltaTime`、不用随机数、不用物理引擎，`Step(inputs, dt)` 只依赖输入与固定 dt。
这条约束是回滚重放能对上的前提 —— 一旦模拟里掺进随机数或引擎物理，重放就必然漂移。

## 6. 命中回滚

每条 `Input` 带 `ViewLagMs`，客户端自己算：`RTT/2 + 插值延迟`（RTT 由「发出第 N 帧 → 收到
ackSeq=N 的快照」这段本地时间差平滑得到）。服务器把它折算成 tick 数（除以 50 ms），
判定子弹命中时用 `HistoryPos(目标, 回溯 tick)` 而不是当前帧位置。

历史位置是 40 tick 的环形缓冲，每 tick 记一次两人坐标。回溯超过 2 秒就钳到最旧一帧——
再久就没有意义了，那时早该判定为掉线。

一个容易忽略的点：**回滚补的是「我看到的」与「服务器上的」之间的时间差，不是子弹飞行时间。**
子弹飞 0.4 秒、目标在飞的时间里横移 2 m，回滚再多也打不中。要彻底解决只能做 hitscan：
开火瞬间回溯判定，命中再补一条视觉弹道。

## 7. LoopbackHub

纯内存总线：每个 `Link` 是实现 `ITransport` 的端点，`Send` 把包广播给其它所有 Link，
按 `LatencyMs + Jitter` 排序后到点投递，`LossRate` 按概率丢。

好处有三个：测试不用 socket、不用起进程；能精确复现弱网；本机双开试玩也不占端口。
