# Neow Reroll Mod — 架构与实现说明 (v0.2.0)

本文档说明 `NeowRerollMod` v0.2.0（单人 + 合作多人联机版）的模块划分、单人/多人双轨路由、方案 B（Host 逐玩家仲裁）协议状态机、兼容门禁、原生选择仲裁与动态几何重排机制。

---

## 1. 总体架构与双轨路由

v0.2.0 在保留 v0.1.0 单人直通路径零回归的前提下，引入组合桥接层 `NeowRerollBridge`，按已证实的原生运行模式严格分流：

```text
原生 NEventLayout._Input (Postfix)
  → NeowInputRouter (屏幕门禁 + 业务门禁, 仅依赖 IRerollBridge)
  → NeowRerollBridge (组合路由)
      ├── 单人直通 → LocalRerollBridge
      │     → RerollSession: Reserve → Prepare → Commit (同步)
      │     → NEventRoom.RefreshEventState → NeowInputRouter.AfterNativeRefresh
      │     → SetDialogueLineAndAnimate(0) → NeowMeasuredReflow.Schedule
      └── 新开标准多人 → MultiplayerRerollBridge (绑定独立 MultiplayerRunScope)
            → NeowVisitCoordinator (方案 B: Host 逐 Owner 两阶段提交)
            → 全端无 UI/有 UI 副本同步 Prepare → DigestAck → Commit → AppliedAck → Resume
            → 仅本地 Owner 的 RefreshEventState 触发 AfterNativeRefresh + NeowMeasuredReflow
            → 仅当协议 Resume 与 measured reflow 均完成后解锁该 Owner 交互
```

### 模块清单

| 文件 | 职责 |
| --- | --- |
| `ModEntry.cs` | `[ModInitializer(nameof(Init))]` 入口；读取并冻结一次 gameplay 配置快照，构建 `LocalRerollBridge` / `MultiplayerRerollBridge` / `NeowRerollBridge`，分别挂载核心单人补丁组（`NeowRerollMod`）与独立多人补丁组（`NeowRerollMod.Multiplayer`）。多人补丁失败不影响单人启动。 |
| `NeowNative.cs` | 启动期反射绑定并校验原生事件/UI 成员，以及 `ValidateMultiplayer()` 的 17 个联机与生命周期签名。 |
| `RerollContracts.cs` | 定义 `IRerollBridge`、`RerollBlockReason`、`LocalChoiceTicket`、`RerollUiSettings` 及运行时入口 `NeowRerollRuntime`。 |
| `NeowRerollBridge.cs` | 组合桥接层，按已证实运行模式严格路由至 SP 或已绑定的 MP scope，绝不将多人请求回退至单人逻辑。 |
| `RerollDeterminism.cs` | 保留 v0.1.0 单人逐位一致的 `DeriveSeed` / `OptionDigest`；新增多人 `eventVisitKey` 格式化、配置摘要（`NeowRerollConfig/v1`）与开局基线聚合摘要（`NeowVisit/v1`）。 |
| `RerollSession.cs` | 无 UI 依赖的单 Owner 状态机；多人严格模式校验恰好 3 项标准非锁定非 Proceed 遗物选项、`finally` 双成员独立恢复及主线程 `ForceFault()`。 |
| `LocalRerollBridge.cs` | 单人直通 `IRerollBridge` 实现，保持 v0.1.0 全部单人语义。 |
| `NeowRerollPatches.cs` | 核心模型观察、输入监听、原生刷新后处理、布局退出与 `EventOptionClickPatch`（含 `LocalChoiceTicket` + Finalizer）。 |
| `NeowInputRouter.cs` | 纯托管输入与布局状态控制器，去除具体桥接类型依赖，支持异步多人刷新并同时等待 `Resume` 与 `NeowMeasuredReflow` 收敛。 |
| `NeowMeasuredReflow.cs` | 保持 v0.1.0 不变：`RenderingServer.FramePreDraw` 几何边界测量与底部防裁切修正。 |
| `Multiplayer/NeowRerollProtocolMessageV1.cs` | 主程序集中唯一的公开具体 `INetMessage` / `IRunLocationTargetedMessage` 结构体，含魔数、协议大版本、枚举与变长 `RunLocation` 精确字节长入站校验。 |
| `Multiplayer/NeowMultiplayerCompatibility.cs` | 冻结配置摘要、懒加载校验原生 `MessageTypes` 表与完整 wire-map 哈希、计算 `NeowRerollProtocol-<64HEX>` 兼容标记并执行大厅/开局名单校验。 |
| `Multiplayer/NeowRerollTransaction.cs` | 纯主线程协议状态机 `NeowVisitCoordinator`（无 Godot/Harmony 耦合，可由模拟传输驱动），管理 Visit 握手、逐 Owner 并发事务、幂等重放、超时与硬故障收口。 |
| `Multiplayer/MultiplayerRerollBridge.cs` | 管理 `FreshMultiplayerIntent`、`MultiplayerRunScope`、有界早包暂存、`RunLocation` 冻结、tombstone、主线程校验、延迟断线/注销与原生选择仲裁。 |
| `Multiplayer/NeowMultiplayerPatches.cs` | 显式签名绑定的独立多人 Harmony 补丁组（不使用 `[HarmonyPatch]` 自动扫描），覆盖 17 个原生网络/大厅/同步器挂点。 |

---

## 2. 启动兼容门禁与消息表一致性

1. **自动发现与被动查表**：本程序集仅声明一个公开具体消息类型 `NeowRerollProtocolMessageV1`，由原生 `MessageTypes.Initialize()` 自动发现并排序分配 1 字节类型 ID。Mod 启动期绝不主动重跑或修改 `MessageTypes`，仅在原生初始化完成后（含 `MessageTypes.Initialize()` Postfix 及首次 `PeerVersionInfo.LocalDefault()` 调用）被动校验：
   - `MessageTypes.Count <= 256` 且全表无空洞、无重复身份；
   - `NeowRerollProtocolMessageV1`、`OptionIndexChosenMessage`、`ClientLobbyJoinRequestMessage` 均可逆向回查到精确类型；
   - 本程序集仅贡献 1 个消息类型。
2. **原生握手承载的兼容标记**：通过 `PeerVersionInfo.LocalDefault()` Postfix 复制 `gameplayAffectingMods` 并追加元素 `NeowRerollProtocol-<64 uppercase hex>`（任一检查未就绪或失败时发布 `NeowRerollProtocol-unavailable`）。该 SHA-256 依次编码：
   - 固定标签 `NeowRerollLobby/v1`、协议大版本、游戏 DLL MVID（`Guid.ToString("D")`）、Mod DLL 文件 SHA-256、冻结 gameplay 配置摘要（`NeowRerollConfig/v1`）、完整 `MessageTypes` wire-map 哈希。
3. **三道兼容检查点**：
   - `StartRunLobby.HandleClientLobbyJoinRequestMessage` Prefix（Host 标准大厅）：校验 `versionInfo` 版本/分支/模型库哈希/marker 与完整 `gameplayAffectingMods` 集合双向一致，不符则记录 `lobby-incompatible` 并 `DisconnectClient(senderId, NetError.ModMismatch)`；
   - `StartRunLobby.BeginRunForAllPlayers` Prefix（Host 标准无 Modifier 启动）：对冻结名单 `Players[].versionInfo` 再次全员复核，不符则阻断发包；
   - `RunManager.SetUpNewMultiplayer` Prefix（Host & Client 新局）：再次核对完整名单，标准候选构建不兼容时 fail closed 断开连接；`maxRerolls == 0` 时不建可刷新 scope，直通原生。

---

## 3. 方案 B Wire 格式与两阶段协议

### 3.1 `NeowRerollProtocolMessageV1`

- 传输属性：`ShouldBroadcast = false`、`Mode = NetTransferMode.Reliable`、`ShouldBuffer = true`、`LogLevel = LogLevel.VeryDebug`。
- 路由方式：Host 点对点 `SendMessage(msg, peerId)` 发给冻结名单中的各远端 peer，本端直接走同一状态机；Client 仅 `SendMessage(msg, hostNetId)` 上送 Host。
- 长度与入站校验：`NetMessageBus` 头部 9 字节 + 固定负载 87 字节 + 变长 `RunLocation`（6..26 bit），整包严格落在 **97–100 字节**。Host/Client 在 `OnPacketReceived` Prefix 中先校验魔数（`0x3157524E`）、协议版本、枚举合法性、按 `hasRoom`/`hasCoord` 精确计算的字节长度、角色允许的 `Kind` 以及真实 transport sender 与嵌入头部 sender 一致性，之后才进入原生反序列化。

### 3.2 阶段流转与独立 Owner 并发

1. **开局基线握手**：在 `EventSynchronizer.BeginEvent`（仅首开 Act 0、标准、无 Modifier、非共享、非 prefinished、无 debugOnStart 的 Neow）建立 staging，等待全体 roster 副本完成 `SetInitialEventState` 且 `RunLocationTargetedMessageBuffer.OnLocationChanged` 冻结有效 `RunLocation`（且通过原生 round-trip 验证）后收敛：
   - `VisitOpen`（H→C，非零 64-bit `Epoch` + `NeowVisit/v1` 聚合摘要）→ `VisitAck`（C→H）→ `VisitReady`（H→C）。
2. **单 Owner 刷新事务（按 Owner 独立并发，A 刷新不阻塞 B）**：
   - `Request`（C→H，本地先 `Reserve` 进入 `RequestPending`）
   - `Prepare`（H→C，Host 分配单调 `HostTxnId`，派生确定性 `RngSeed`，本地先 `Prepare` 并将候选摘要下发全员；每端独立派生校验 `RngSeed` 并同步 `Prepare`）
   - `DigestAck`（C→H，全员回显候选摘要；Host 逐 peer 一票，任一差异即触发 `Fault(CandidateMismatch)`，绝不发 `Commit`）
   - `Commit`（H→C，Host 先进入不可回滚屏障 `CommitIssued` 并本地 `Commit` 成功后再下发；每端执行 `Commit` 更新 `_generatedOptions` 与 `CurrentOptions` 后进入 `AppliedAwaitResume`）
   - `AppliedAck`（C→H，全员确认实际发布成功）
   - `Resume`（H→C，Host 收齐全部 `AppliedAck` 置 `AllApplied` 后下发；仅本地 Owner 在收到 `Resume` 且本地 `NeowMeasuredReflow` 收敛后重新开放交互）
3. **硬故障收口（`Fault`）**：配置/基线/候选摘要不符、非法阶段、原生发布异常、单调时钟超时（`Stopwatch`）或活跃访问期间 roster peer 断线，立即冻结全部门禁，发送尽力而为的 `Fault`，并在 `NetService.Update()` 安全点调度原生 `Disconnect`（共识错误用 `NetError.StateDivergence`，执行/超时错误用 `NetError.InternalError`，兼容失败用 `NetError.ModMismatch`）。绝不伪造回滚，不干涉原生 `ChecksumTracker`。

---

## 4. 多副本无 UI 提交与原生选择仲裁

1. **全副本维护**：每端为冻结名单中的每位玩家维护独立的 `(SlotIndex, Neow, RerollSession, OwnerState)`。远端副本没有 Godot 布局订阅者，调用原生 `GenerateInitialOptionsWrapper()` 与 `SetEventState()` 同步更新模型与 `_generatedOptions`，不在本机触发任何重排。
2. **三层选择门禁**：
   - `NEventRoom.OptionButtonClicked` Prefix + Finalizer（Pre-Clear 门禁）：校验测量非 pending、对象引用与 `CurrentOptions[index]` 一致、协议已 `VisitReady/Resume` 且 Owner 处于 `Idle`，锁定 `ChoiceSubmitted` 并签发单次同步 `LocalChoiceTicket`；Finalizer 清理未消费票据并在异常/未消费时触发 MP Fault。
   - `EventSynchronizer.ChooseLocalOption(int)` Prefix + Finalizer：消费匹配票据；若绕过 UI 直调，仍强制校验本地 reflow、范围与协议锁。
   - `EventSynchronizer.HandleEventOptionChosenMessage` Prefix + Finalizer：仅拦截命中受控活跃 Neow 位置或已知 tombstone 位置的 `OptionIndexType.Event`。放行已处于 `Active/Idle`、`Active/AppliedAwaitResume`（已本地提交）或 `VerifiedAwaitReady/Idle(gen=0)` 的远端合法选择；幂等丢弃重复选择，冲突索引或非法阶段直接触发 `Fault`。

---

## 5. 能力边界（v0.2.0）

- **支持范围**：单人标准开局 Neow，以及新开、标准、无 Modifier、无 DebugOption 的合作多人开局 Neow（全员安装兼容 v0.2.0 构建且 gameplay 配置一致）。
- **不支持范围**：多人读档恢复、刷新代次跨存档持久化、掉线重连、Host 迁移、Modifier/Custom/Daily 模式及 `DebugOption` 调试覆盖。非受控模式按原生行为直通。
- **动态几何重排**：完整保留 v0.1.0 `NeowMeasuredReflow.cs` 实现；多人中仅本地 Owner 的刷新触发重排。
