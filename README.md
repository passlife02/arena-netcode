# Arena Netcode · Unity 2 人联机竞技场

<p align="center">
<b>一个只做网络同步的 Unity 联机示例：服务器权威 + 客户端输入预测 + 服务器回滚重放，附 12 个可批处理运行的 EditMode 测试。</b>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/license-MIT-blue.svg" alt="License">
  <img src="https://img.shields.io/badge/version-1.0.0-green.svg" alt="Version">
  <img src="https://img.shields.io/badge/status-active-brightgreen.svg" alt="Status">
  <img src="https://img.shields.io/badge/tests-12%20passed-brightgreen.svg" alt="Tests">
  <img src="https://img.shields.io/badge/Unity-2022.3-000000.svg" alt="Unity">
  <img src="https://img.shields.io/badge/deps-none-success.svg" alt="No dependencies">
</p>

## 项目是什么

一个 16×9 的俯视角竞技场，两名玩家、子弹对射，**代码只围绕网络同步这一层展开**：没有美术资源、没有匹配服、没有账号系统。

面向两类使用者：

- **学习网络同步的开发者** —— 协议编解码、输入缓冲、预测回滚、插值、命中回溯都在 `Assets/Scripts/Net` 与 `Assets/Scripts/Game` 两个目录里，可以按顺序读完。
- **需要验证 netcode 行为的团队** —— 12 个 EditMode 用例 + `NetSim` 离线模拟，不依赖真 socket，可在 CI 里跑。

## 为什么开发这个项目

市面上的联机方案大多以框架形式提供（Netcode for GameObjects、Mirror、Photon），开箱即用，但把**回滚、插值、命中判定**这些细节封装进了黑盒。想弄清「为什么客户端要预测」「为什么要回滚重放」「冗余到底有没有用」时，读框架源码的成本很高。

这个项目反其道而行：**手写不到 200 行的 UDP 字节流协议**，把每一步都摊开，并且给每个设计决定配一个可复核的数字。例如「输入冗余」这个常见做法，在 0% 丢包下收益是 0，只有到 5% 丢包才从 26 次修正降到 1 次——这类对照结论只能靠自己搭环境量出来。

## 项目目标

1. **讲清楚**：服务器权威 + 客户端预测 + 回滚重放 + 远端插值，四个部件各自解决什么问题、边界在哪。
2. **量出来**：修正次数、输入缺口、饥饿 tick、命中数、上行带宽，四个网络条件一组对照。
3. **测得动**：全部逻辑与 Unity 视图解耦，12 个用例在无场景、无真实网络的情况下跑通。

## ✨ 核心功能

| 功能 | 描述 |
|---|---|
| 服务器权威模拟 | 20 tick/s 固定步长，只接受最新输入；旧包按 `Seq` 丢弃，防倒退 |
| 客户端输入预测 | 输入发出即本地推进，按键零延迟；快照到达后回滚并重放未确认输入 |
| 服务器命中回溯 | 按客户端上报的 `ViewLagMs` 从 2 秒位置环形缓冲回溯判定，解决「打不中移动目标」 |
| 远端插值 | 按 `当前时间 - 100 ms` 在最近两帧间插值，画面连续不抖 |
| 输入冗余 + 输入缓冲 | 每包携带最近 3 帧，服务器按 `Seq` 逐帧消费，丢包场景下输入缺口 38 → 0 |
| 本机虚拟网络 | `LoopbackHub` 纯内存总线，可注入延迟/抖动/丢包，测试与双开试玩都不占端口 |
| 链路损伤模拟 | `SimulatedTransport` 包装真实 UDP，可模拟单向延迟与丢包，HUD 实时显示丢包数 |
| 离线网络基准 | `NetSim` 命令行跑 20 秒双客户端，输出快照数/修正/缺口/带宽表格 |

## 网络模型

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

## 设计要点

**1. 服务器只认最新输入。** 每个输入带自增 `Seq`，`Seq <= 已应用` 直接丢弃。网络乱序、重复包不会让角色倒退。

**2. 客户端预测 + 回滚重放。** 输入发出后立即在本地推进；快照到达时把状态回滚到服务器位置，再把**尚未被 ACK 的输入**重放一遍。预测准确时重放结果与本地一致，不产生任何修正。

**3. 子弹不预测。** 客户端只预测自己的移动，子弹完全听服务器。少一层复杂度，代价是高延迟下开火到看到弹道有半程延迟。

**4. 远端插值而非外推。** 画面比服务器晚 100 ms，换来连续不抖；外推在丢包时会瞬移。

**5. 命中判定按「射击者看到的世界」算。** 每条输入携带 `ViewLagMs = RTT/2 + 插值延迟`，服务器把目标从环形缓冲回溯若干 tick 再判命中。不回滚时，120 ms 往返下对手在你屏幕上比服务器上落后 0.25 s，5 m/s 即 1.25 m，远超 0.47 m 的命中半径，打移动目标必空。

**6. 冗余与缓冲必须配套。** 每个 Input 包带最近 3 帧（`Wire.InputRedundancy`），但服务器不是「取最新一帧」，而是排进 `Seq` 缓冲、每 tick 只消费该消费的那帧，未到则用上一帧顶一次并记一次「饥饿 tick」。只有冗余，中间帧虽到但已被新帧顶掉，位置照样偏；只有缓冲，帧一丢就永远补不回来。

**7. 逻辑与视图分离。** `ArenaSim` 不读 `deltaTime`、不用物理引擎、不产生随机数，输入固定即结果固定——这是回滚能重放出同样结果的前提。

## 实测数据

`Arena/Net Simulation`（`NetSim.RunHeadless`，20 秒 × 2 客户端，Unity 2022.3.62f3c1 批处理运行）。同一份代码只改一个开关：每包携带几帧输入。

| 网络条件 | 每包帧数 | 快照数 | 修正次数 | 输入缺口 | 饥饿 tick | 命中 | 服务器上行 |
|---|---|---|---|---|---|---|---|
| 60 ms / 0% | 1 | 398 | **0** | 0 | 4 | 5 | 2.1 KB/s |
| 60 ms / 0% | 3 | 398 | **0** | 0 | 4 | 5 | 2.1 KB/s |
| 120 ms / 5% 丢包 | 1 | 385 | 26 | 38 | 738 | 1 | 1.5 KB/s |
| 120 ms / 5% 丢包 | 3 | 385 | **1** | **0** | **8** | **6** | 2.1 KB/s |

怎么读这张表：

- **60 ms 组，冗余收益为 0**：网络不丢包，多发两帧纯属浪费。冗余不是越多越好，是按丢包率配。
- **120 ms + 5% 丢包才是收益所在**：修正 26 → 1，输入缺口 38 → 0，饥饿 tick 738 → 8，命中 1 → 6。
- **代价是上行 1.5 → 2.1 KB/s**（每包多两帧、每帧 25 字节）。弱网下划算，好网下不划算。

回滚深度实测：60 ms 下 4 tick（200 ms），120 ms + 5% 丢包下 5 tick（250 ms）。

> 日志中的「位置差 50 cm」不是误差，而是客户端比服务器超前约 0.1 秒（RTT/2 + 一个 tick）的位移差：5 m/s × 0.1 s ≈ 50 cm。衡量预测质量看**回滚次数**，不看这个位置差。

## 技术栈

| 技术 | 用途 |
|---|---|
| Unity 2022.3 / Built-in 管线 | 运行环境与场景 |
| C# | 全部逻辑 |
| `System.Net.Sockets.UdpClient` | 传输层，无第三方网络库 |
| `System.IO.BinaryWriter` | 报文编解码，协议自描述、逐字段手写 |
| Unity Test Framework | 12 个 EditMode 用例，可 headless 运行 |

## 环境要求

- Unity Hub + **Unity 2022.3.x**（实测 2022.3.62f3c1）
- 无需安装任何 Package 或第三方库
- 跑测试需要能调用 `Unity.exe -batchmode`（命令行）或直接在编辑器 Test Runner 里点

## 安装与运行

```bash
git clone https://github.com/passlife02/arena-netcode.git
cd arena-netcode
```

1. Unity Hub 用 2022.3.x 打开 `arena-netcode` 目录
2. 菜单 **Arena ▸ Build Scene** 生成场景（自动写入 Build Settings）
3. 打一次包，开两个实例：一个选 `Host`，一个选 `Client`（默认连 `127.0.0.1:7777`）
4. 操作：`WASD` 移动 · 鼠标瞄准 · 左键开火 · `空格` 冲刺

## 项目结构

```
arena-netcode/
├── Assets/
│   ├── Scripts/
│   │   ├── Net/          # Nets.cs 协议编解码 · Session.cs 服务器/客户端 · LoopbackHub.cs 本机总线
│   │   │                 # SimulatedTransport.cs 链路损伤模拟
│   │   ├── Game/         # ArenaSim.cs 确定性模拟：移动/冲刺/开火/子弹/命中回溯
│   │   └── UnityView/    # ArenaBootstrap.cs 会话接入 Unity，Host / Client 双模式 + HUD
│   ├── Editor/           # SceneBuilder.cs 一键建场景 · NetSim.cs 离线网络基准
│   └── Tests/            # LoopbackTests.cs（12 个 EditMode 用例）+ 三个 asmdef
├── docs/                 # how-it-works.md 实现说明 · demo-output.txt 运行输出
├── .github/workflows/    # CI 配置
└── README.md
```

## ⚙️ 配置说明

`ArenaBootstrap`（挂在场景里的 `Arena` 物体上）暴露以下字段：

| 字段 | 默认值 | 说明 |
|---|---|---|
| `Mode` | Host | `Host` 起服务器 + 本地客户端，`Client` 只连远程 |
| `serverPort` | 7777 | 服务器监听端口，客户端连接端口自动 +1 |
| `serverAddress` | 127.0.0.1 | 客户端连接地址 |
| `simulateLatencyMs` | 0 | 单向延迟（两端各包一层，实际往返 = 2×） |
| `simulateLossPercent` | 0 | 发包丢弃百分比，HUD 显示已丢包数 |

`Wire.InputRedundancy`（`Assets/Scripts/Net/Nets.cs`）控制每包携带的输入帧数，默认 3。

## 运行测试

```bash
Unity.exe -batchmode -nographics \
  -projectPath . \
  -runTests -testPlatform EditMode \
  -testResults test-results.xml -logFile unity-test.log
```

12 个用例覆盖协议往返、乱序丢弃、收敛、插值连续性、命中回溯、冗余与输入缺口：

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
| `Wire_InputCarriesMultipleFrames` | 一个包带 3 帧，顺序与取值都还原 |
| `Server_AppliesRedundantFrames_WithoutGap` | 连续帧逐帧进缓冲，不记输入缺口 |
| `LossyHub_HasNoInputGap_WhenRedundant` | 5% 丢包 + 3 帧冗余：15 秒内零输入缺口 |

## 已知限制

- 命中回溯只补**观感延迟**这一段，补不了子弹飞行时间：当前仍是飞行子弹，打移动目标仍需自行预判。彻底解决需要 hitscan 判定 + 仅表现层弹道。
- 没有断线重连、房间/匹配、观战。
- 服务器单线程轮询，按 2 人设计，未做扩展。
- 子弹不预测，高延迟下开火反馈偏慢。

## 路线图

**已完成**

- 服务器权威模拟 + 客户端预测 + 回滚重放 + 远端插值
- 命中回溯（`ViewLagMs` 驱动）
- 输入冗余 + 服务器输入缓冲
- 12 个 EditMode 用例 + `NetSim` 离线基准
- 链路损伤模拟（`SimulatedTransport`）

**计划中**

- hitscan 判定 + 仅表现层弹道，去掉子弹飞行时间这一层延迟
- 快照压缩（Delta + 位压缩），把 2.1 KB/s 再压一半
- 自适应冗余：按观测丢包率动态调整 `InputRedundancy`

## 贡献指南

欢迎提交 Issue 与 Pull Request。提交前请：

1. 在本地跑通 12 个 EditMode 用例
2. 涉及网络行为的改动，附上 `NetSim` 前后对照数据
3. 提交信息使用 `feat:` / `fix:` / `docs:` / `chore:` 前缀

## License

[MIT](LICENSE) © 2026 passlife02

## ⭐ 支持项目

如果这个项目对你有帮助，欢迎 Star、分享或提交改进建议。

- **Issues**：报告 bug、提出改进
- **Discussions**：讨论网络同步的取舍与实现方式
