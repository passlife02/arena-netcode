# Arena Netcode · Unity 2 人联机竞技场

一个**只做网络同步**的 Unity 小项目：16×9 竞技场、两名玩家、子弹对射。
服务器权威模拟，客户端做**输入预测 + 服务器回滚重放**，远端实体做**插值**。

不是完整的游戏（没有美术、没有 UI 框架、没有匹配服），目标是**把 netcode 这一层讲清楚、测出来**。

```
输入 20Hz ──► 服务器 20 tick/s（0.05s 固定步长）
                    │
                    ├─ 应用最新输入（旧包直接丢）
                    ├─ 推进确定性模拟（命中按射击者看到的位置回溯判定）
                    └─ 广播快照（含两名玩家 + 全部子弹 + ACK 序号）
                    │
客户端 ── 预测：本地立刻按输入推进  ◄── 快照到达：回滚到服务器状态，重放未确认输入
                                └─ 远端玩家：延迟 100ms 取两帧之间插值
```

## 目录

```
Assets/
  Scripts/
    Net/      Nets.cs（协议编解码）· Session.cs（服务器/客户端）· LoopbackHub.cs（本机总线）
    Game/     ArenaSim.cs（确定性模拟：移动/冲刺/开火/子弹/命中回滚）
    UnityView/ArenaBootstrap.cs（把会话接进 Unity，Host / Client 双模式）
  Editor/     SceneBuilder.cs（一键建场景）· NetSim.cs（离线网络模拟，输出统计）
  Tests/      LoopbackTests.cs（9 个 EditMode 用例）
```

## 关键设计

**1. 服务器只认最新输入。** 输入带自增 `Seq`，`Seq <= 已应用` 的直接丢弃 —— 网络乱序、重复包不会让角色倒退。

**2. 客户端预测 + 回滚重放。** 输入发出去立即在本地推进（所以按键零延迟）；快照到达后，把本地状态回滚到服务器位置，再把**还没被 ACK 的输入**重新跑一遍。预测准的时候重放结果和预测结果一致，**不产生任何修正**。

**3. 子弹不预测。** 客户端只预测自己角色的移动，子弹完全听服务器。少一层复杂度，代价是开火后到看到弹道有半程延迟 —— 这类项目里这个取舍是划算的。

**4. 远端插值而不是外推。** 远端玩家按 `当前时间 - 100ms` 在最近两个快照之间插值：画面比服务器晚 100ms，但连续、不抖。

**5. 命中判定按「射击者看到的世界」算。** 每条输入带一个 `ViewLagMs = RTT/2 + 插值延迟`，
服务器据此把目标从最近 2 秒的位置环形缓冲里回溯若干 tick 再判命中。不回滚的话，120 ms 往返下实测回滚深度 5 tick（250 ms），对手在我屏幕上比服务器上「落后」0.25 秒，
5 m/s 就是 1.25 m —— 远超 0.47 m 的命中半径，所以打移动目标必空。

**6. 本机总线。** `LoopbackHub` 是一个纯内存的虚拟网络，多个 Link 共享总线，能注入**延迟 / 抖动 / 丢包**。测试和"单机双开试玩"都不需要开两个进程或占用端口。

## 实测数据

`Arena/Net Simulation`（`NetSim.RunHeadless`，20 秒 × 2 个客户端，Unity 2022.3.62f3c1 批处理跑出来的）：

| 网络条件 | 快照数 | 回滚次数 | 命中 | 最大回滚 | 服务器上行 |
|---|---|---|---|---|---|
| 60 ms / 0% 丢包 | 398 | **0** | 5 | 4 tick | 2.1 KB/s |
| 120 ms / 5% 丢包 | 385 | 39 | 4 | 5 tick | 2.1 KB/s |

- 60 ms 下**一次回滚都没有**：说明预测与服务器重放完全一致，客户端看到的自己就是服务器算出来的自己。
- 120 ms + 5% 丢包时有 39 次回滚 —— 丢掉的输入服务器没收到，客户端预测自然偏，回滚把它拉回来。
- 带宽 2.1 KB/s：20 Hz 快照、每帧两名玩家 + 少量子弹，报文都在几十字节量级；加了 `ViewLagMs` 后没变，说明回滚只改判定口径、不加流量。

回滚深度实测：60 ms 下 4 tick（200 ms），120 ms + 5% 丢包下 5 tick（250 ms）。

> 注意：日志里的"位置差 50 cm"**不是误差**，是客户端比服务器超前约 0.1 秒（RTT/2 + 一个 tick）造成的位移差，5 m/s × 0.1 s ≈ 50 cm。判断预测好不好看**回滚次数**，不是看这个位置差。

## 测试

9 个 EditMode 用例（不需要开场景、不需要真 socket）：

| 用例 | 验证什么 |
|---|---|
| `Input_Roundtrip_PreservesFields` | 协议编解码往返不丢字段 |
| `Snapshot_Roundtrip_PreservesPlayersAndBullets` | 快照报文往返（含子弹、ACK 序号） |
| `Server_DropsOutOfOrderInput` | 迟到的旧输入不能把角色拽回去 |
| `Client_ConvergesToServer_Under60msLatency` | 60 ms 延迟下客户端与服务器收敛 |
| `RemoteEntity_InterpolatesWithoutJumps` | 远端单帧位移不超上限（没有瞬移） |
| `Bullet_DamagesOpponent` | 开火真的能打到并掉血 |
| `Input_Roundtrip_PreservesViewLag` | 观感延迟随输入上传，不丢字段 |
| `Server_RewindsByClientViewLag` | 200 ms 延迟被折成 4 tick 回溯，关掉开关则为 0 |
| `LagCompensation_HitsWhereTargetWasSeen` | 同一枪：不回滚判空，回滚 18 tick 判中 |

跑法（无需打开编辑器）：

```bash
Unity.exe -batchmode -nographics \
  -projectPath . \
  -runTests -testPlatform EditMode \
  -testResults test-results.xml -logFile unity-test.log
```

## 试玩

1. Unity Hub 用 **2022.3.x** 打开工程
2. 菜单 **Arena ▸ Build Scene** 生成场景（会写进 Build Settings）
3. 出一次包，开两个实例：一个选 `Host`，一个选 `Client`（默认连 `127.0.0.1:7777`）
4. 操作：`WASD` 移动 · 鼠标瞄准 · 左键开火 · `空格` 冲刺

## 已知限制（面试可以直接讲）

- 命中回滚只补**观感延迟**这一段，补不了子弹飞行时间：现在仍然是飞行子弹，所以打移动目标还得自己预判。
  真要做干净得上 hitscan 判定 + 只画表现层弹道。
- 没有断线重连、没有房间/匹配、没有观战。
- 服务器是单线程轮询，玩家数上限很低（2 人设计，没做扩展）。
- 子弹不预测，所以高延迟下开火反馈会肉。

## 下一步

1. 输入冗余：每个包带最近 3 帧输入，把 5% 丢包的影响直接吃掉（现在丢一帧就少一帧输入）。
2. hitscan + 只画表现层弹道：把「子弹飞行时间」这一层延迟也去掉。
3. 快照压缩：Delta + 位压缩，把 2.1 KB/s 再压一半。
