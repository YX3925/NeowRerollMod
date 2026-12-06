# Neow Reroll Mod — 架构与实现说明 (`feat/multiplayer-v0.2` / Unreleased)

本文档说明 `NeowRerollMod` v0.2.0 开发分支（单人 + 合作多人联机方案 B）的模块划分、单人/多人双轨路由、Host 逐玩家仲裁协议状态机、兼容门禁与消息表前提、原生选择仲裁与诊断边界。

> **验证状态说明**：
> - **Build 113 (`v0.113.0`) 适配状态**：已完成针对 `v0.113.0`（`sts2.dll` MVID `ad562b4e-7352-4ca2-ae45-0ff44cd284bc`）的代码适配，**待账号 A 本机执行 `.NET 9 Release` 编译、17 + 11 组离线回归，并待 GPT 独立复审与双人实机验收**。
> - **历史基线离线证据（旧版 `sts2.dll`）**：此前基于旧版 `sts2.dll`（MVID `c0f649b8-8d57-4a9c-8b07-21aece97dca0`）已完成 `.NET 9 Release` 构建（0 Error / 0 Warning）与 17/17 离线回归验证；由于 `v0.113.0` 变更了握手、开局签名与模式字段，上述结果仅作为旧游戏版本历史证据保留。
> - **待双人实机验收**：ENet 与 Steam 实际联机传输（Host/Client 互换、首次真实入房与 2–4 人开局）、原生离房 `Exiting event room` Checksum 与首战同 ID Checksum 一致性、实机渲染边界日志（`measured-reflow complete`）及布局截图。

---

## 1. 总体架构与双轨路由

v0.2.0 保留 v0.1.0 单人直通路径，并引入组合桥接层 `NeowRerollBridge`，按已证实的原生运行模式严格分流：

```text
原生 NEventLayout._Input (Postfix)
  → NeowInputRouter (屏幕门禁 + 业务门禁, 仅依赖 IRerollBridge)
  → NeowRerollBridge (组合路由)
      ├── 单人直通 → LocalRerollBridge
      │     → RerollSession: Reserve → Prepare → Commit (同步)
      │     → 安全 UI/Prepare 失败仅停用刷新、保留经验证原生选择；Publish 后不确定状态阻断选择
      │     → NEventRoom.RefreshEventState → NeowInputRouter.AfterNativeRefresh
      │     → SetDialogueLineAndAnimate(0) → NeowMeasuredReflow.Schedule
      └── 新开标准多人 → MultiplayerRerollBridge (绑定独立 MultiplayerRunScope)
            → NeowVisitCoordinator (方案 B: Host 逐 Owner 两阶段提交)
            → 全端无 UI/有 UI 副本同步 Prepare → DigestAck → Commit → AppliedAck → Resume
            → 仅本地 Owner 的 RefreshEventState 触发 AfterNativeRefresh + NeowMeasuredReflow
            → 仅当协议 Resume 与 measured reflow 均退出 pending 后解锁该 Owner 交互
```

### 模块清单

| 文件 | 职责 |
| --- | --- |
| `ModEntry.cs` | `[ModInitializer(nameof(Init))]` 入口；读取并冻结一次 gameplay 配置快照，分别挂载核心单人补丁组（`NeowRerollMod`）、最小能力门禁补丁组（`NeowRerollMod.CapabilityGate`）与独立多人运行期补丁组（`NeowRerollMod.Multiplayer`）。多人运行期补丁失败时，单人模式保持可用，最小能力门禁继续发布 `NeowRerollProtocol-unavailable` 并阻断标准多人开局。 |
| `NeowNative.cs` | 启动期反射绑定并校验原生事件/UI 成员，提供 `TryResolveCapabilityGate()`（9 个能力门禁目标，含 8 参 `NGame.StartNewMultiplayerRun`）与 `ValidateMultiplayer()`（含 `_handshakeManager` 实例字段与 `IsHandshaking(ulong)` 强校验）。 |
| `RerollContracts.cs` | 定义 `IRerollBridge`、`RerollBlockReason`、`LocalChoiceTicket`、`RerollUiSettings` 及运行时入口 `NeowRerollRuntime`（保留公开双参 `Configure(IRerollBridge, RerollUiSettings)`，三参多人重载为 `internal`）。 |
| `NeowRerollBridge.cs` | 组合桥接层，按已证实运行模式严格路由至 SP 或已绑定的未释放 MP scope，绝不将多人请求回退至单人逻辑。 |
| `RerollDeterminism.cs` | 保留 v0.1.0 单人逐位一致的 `DeriveSeed` / `OptionDigest`；新增多人 `eventVisitKey` 格式化、配置摘要（`NeowRerollConfig/v1`）与开局基线聚合摘要（`NeowVisit/v1`）。 |
| `RerollSession.cs` | 无 UI 依赖的单 Owner 状态机；多人严格模式校验恰好 3 项标准非锁定非 Proceed 遗物选项、`finally` 双成员独立恢复、`IsNativeStateUncertain` 状态区分及按需 `VerifyLivePageIntegrity` 摘要与 `_generatedOptions` 引用复核。 |
| `LocalRerollBridge.cs` | 单人直通 `IRerollBridge` 实现；区分安全 UI/Prepare 失败（仅停用刷新，保留经验证原生选择）与 `SetEventState` 发布后的不确定状态（阻断选择）。 |
| `NeowRerollPatches.cs` | 核心模型观察、输入监听、原生刷新后处理、布局退出与 `EventOptionClickPatch`（含 `LocalChoiceTicket` + Finalizer）。 |
| `NeowInputRouter.cs` | 纯托管输入与布局状态控制器，等待 `Resume` 与 `NeowMeasuredReflow` 退出 pending，并在日志中区分 `reflow=complete`（可见边界内）、`reflow=failed-or-clipped` 与 `reflow=exited-pending-without-callback`。 |
| `NeowMeasuredReflow.cs` | 保持 v0.1.0 原文件不变：`RenderingServer.FramePreDraw` 几何边界测量与底部防裁切修正。 |
| `Multiplayer/NeowRerollProtocolMessageV1.cs` | 主程序集中唯一的公开具体 `INetMessage` / `IRunLocationTargetedMessage` 结构体，提供逐位边界检查的入站校验与原生 `OptionIndexChosenMessage` 只读预检解析。 |
| `Multiplayer/NeowMultiplayerCompatibility.cs` | 冻结配置摘要、懒加载校验原生 `MessageTypes` 表与完整 wire-map 哈希（含全部 5 个关键消息 ID 逆向回查）、计算 `NeowRerollProtocol-<64HEX>` 兼容标记、本端/远端版本验证与失败分类（`VersionMismatch` / `ModMismatch`）、Client 侧 `ConditionalWeakTable` Host 握手记录管理、集中式模式候选判定（`Standard && !IsCustom/!IsCustomGame && Modifiers.Count == 0`），以及 Host/Client 大厅与开局名单校验。 |
| `Multiplayer/NeowRerollTransaction.cs` | 纯主线程协议状态机 `NeowVisitCoordinator`（无 Godot/Harmony 耦合，可由模拟传输驱动），支持 `VerifiedAwaitReady` 有界早到 `Prepare` 暂存、多代过期 ACK 分类、已完成选择分类与 Host 转发前只读预检。 |
| `Multiplayer/MultiplayerRerollBridge.cs` | 管理 `FreshMultiplayerIntent`、`MultiplayerRunScope`、持久受控访问标记、显式 `_modelBindings` 逐项解除、纯值类型 tombstone、有界早包暂存与原生选择仲裁；在开局与首场事件入口复用集中式标准无自定义无 Modifier 模式门禁。 |
| `Multiplayer/NeowMultiplayerPatches.cs` | 独立最小能力门禁（`NeowRerollMod.CapabilityGate`，9 个挂点）与多人运行期补丁组（`NeowRerollMod.Multiplayer`，13 个挂点），均显式按签名绑定，包含传输层握手验证、8 参开局中止与 `OnPacketReceived` 握手态分流。 |

---

## 2. 启动兼容门禁、动态消息表与传输层握手前提

1. **自动发现与被动查表**：本程序集仅声明一个公开具体消息类型 `NeowRerollProtocolMessageV1`，由原生 `MessageTypes.Initialize()` 自动发现并按 `FullName` 排序动态分配 1 字节类型 ID。Mod 启动期不主动重跑或重写原生 `MessageTypes`，仅在原生初始化完成后被动校验：
   - `MessageTypes.Count <= 256` 且全表无空洞、无重复身份；
   - `NeowRerollProtocolMessageV1`、`OptionIndexChosenMessage`、`ClientLobbyJoinRequestMessage`、`ClientLobbyJoinResponseMessage`、`InitialGameInfoMessage` 均通过 `MessageTypes.TypeToId<T>()` 动态解析并逆向回查到精确类型；
   - 本程序集仅贡献 1 个消息类型。
2. **`v0.113.0` 动态 ID 与一致 Mod 栈前提**：
   - `v0.113.0` 原版基表共 **53** 项，仅加载本 Mod（`affects_gameplay: true`）时总表长为 **54** 项（`<= 256`）；Mod 运行时全部使用 `MessageTypes.TypeToId<T>()` 动态获取 ID，不依赖任何硬编码数字。
   - **入房预检成立前提（P1-06 收窄范围）**：本版仅支持联机各端使用**一致的 `affects_gameplay: true` Mod 栈**。由于 `NetTypeCache` 将所有 gameplay 消息按类型名统一排序，当仅本 Mod 有无差异时，版本校验已前移至传输层 `HandshakeManager`（`"STS2"` 魔数帧先于任何 `INetMessage` 收发），可在消息总线反序列化前拦截不兼容连接；但若两端存在其他异构 gameplay Mod 导致表偏移，仍可能先在总线层失败。本 Mod 不重写原生消息表。
3. **传输层原生握手、Client 侧记录与 9 目标最小能力门禁**：
   - 在 `v0.113.0` 中，`PeerVersionInfo` 已从 Lobby 消息迁移至传输层 `HandshakeManager`，`ClientLobbyJoinRequestMessage` 与 `StartRunLobbyPlayer` 不再携带 `versionInfo`。
   - 最小能力门禁补丁组（`NeowRerollMod.CapabilityGate`，共 **9 个目标**）独立于 `NeowRerollMod.Multiplayer` 安装：
     1. `PeerVersionInfo.LocalDefault()` Postfix：注入 `NeowRerollProtocol-<64HEX>` 或 `NeowRerollProtocol-unavailable`；
     2. `HandshakeManager.TryReadHandshakeMessage(ulong, PacketReader)` Postfix：对原生 `Success` 复验当前快照、双方唯一有效 marker、`version`、`idDatabaseHash`、gameplay Mod 集合与 `branch`（拦截原生放行的双 `unavailable` 与 `branch` 不匹配；仅 `branch` 差异映射为 `HandshakeStatus.VersionMismatch`，其余失败映射为 `HandshakeStatus.ModMismatch`）；
     3. `NetClientGameService.HandshakeSucceeded(ulong, PeerVersionInfo)` Prefix：验证当前 `NetClient` transport 与 `HostNetId == __0`，复验 `LocalVersion` 与远端 Host 版本，通过后在 `ConditionalWeakTable<INetGameService, HostHandshakeRecord>` 中保存防御性拷贝的 Host 版本记录再进入原生 `ConnectedToHost`，失败则清除记录并调用原生 `HandshakeFailed`；
     4. `NetClientGameService.OnConnectedToHost()` 与 `NetClientGameService.OnDisconnectedFromHost(ulong, NetErrorInfo)` Prefix：按连接代次清除同一 service 的旧 Host 记录（`RunManager.CleanUp` 在运行清理时亦会额外清理 Client 记录，`SetMultiplayerPatchesState(false, ...)` 同步清空全局记录）；
     5. `StartRunLobby.HandleClientLobbyJoinRequestMessage` Prefix：仅 Host 标准非自定义无 Modifier 大厅查询 `INetHostGameService.GetVersionInfoForPeer(__1)` 并核验 `host.LocalVersion` 与远端版本；
     6. `StartRunLobby.BeginRunForAllPlayers` Prefix、`NGame.StartNewMultiplayerRun`（8 参数）Prefix 与 `RunManager.SetUpNewMultiplayer` Prefix / Finalizer：在开局广播、8 参数开局与运行构建层复验完整名单及 `Players ↔ Lobby` ID 集合一致性。
   - **Host 权威名单与 3–4 人局口径**：Host 侧通过 `GetVersionInfoForPeer` 逐一验证每位远端 peer 并核对 `row.isModded == remote.IsModded()`；Client 侧核对本地行与自身握手记录中的 Host 行，对 3–4 人房的其他 Client 行验证身份/座位（`0..3`）及 `row.isModded == true`（由 Host 传输层 + Lobby 逐一背书）。
   - **连接与模式的边界**：`HandshakeManager` 握手先于 `ClientLobbyJoinResponseMessage` 携带的 `gameMode/isCustom`，因此 `branch`、`unavailable` 与双端协议指纹是所有携带本 Mod 的 Host/Client 共用连接准入条件；通过握手校验后，自定义（`IsCustom` / `IsCustomGame`）、`Daily`、`Dread`、`Blitz`、带 Modifier 局及读档在入房、开局和 Neow 交互阶段均透传给原生处理。
   - **Packet 入站握手分流**：`NetHostGameService.OnPacketReceived` 与 `NetClientGameService.OnPacketReceived` Prefix 通过 Harmony 字段注入 `HandshakeManager ____handshakeManager`，在进入任何受监控消息 ID 的帧解析前查询 `IsHandshaking`（Host 查 `senderId`，Client 查 `NetClient.HostNetId`），处于原生握手态直接放行，避免原生 `"STS2"` 握手帧（首字节 `0x53 = 83`）与动态消息 ID 碰撞时被误判。同时保留 Host 对 `ClientLobbyJoinRequestMessage` 的 9B 总线头与 sender 防伪校验。
4. **上层开局中止路径**：
   - 在 `NGame.StartNewMultiplayerRun` Prefix（8 参签名，移除 `Players.Count <= 1` 透传缺口，返回 faulted `Task<RunState>`）与 `RunManager.SetUpNewMultiplayer` Prefix / Finalizer（同步移除 `Players.Count > 1` 放行缺口，抛出异常并在 scope 注册失败时调用 `RunManager.CleanUp(false)` 清理原生状态）接入原生 `NCharacterSelectScreen.StartNewMultiplayerRun` 的 `catch → CleanUpLobby → ReturnToMainMenuWithInternalError` 错误收口链，确保不兼容或 scope 注册失败时不会进入 `StartRun`，也不留下半初始化的 `RunManager.State`（`RunManager.CleanUp` Prefix 使用公开属性 `__instance.IsInProgress`）。

---

## 3. 方案 B Wire 格式与两阶段协议

### 3.1 `NeowRerollProtocolMessageV1`

- 传输属性：`ShouldBroadcast = false`、`Mode = NetTransferMode.Reliable`、`ShouldBuffer = true`、`LogLevel = LogLevel.VeryDebug`。
- 路由方式：Host 点对点 `SendMessage(msg, peerId)` 发给冻结名单中的各远端 peer，本端直接走同一状态机；Client 仅 `SendMessage(msg, hostNetId)` 上送 Host。
- 长度与入站校验：`NetMessageBus` 头部 9 字节 + 固定负载 87 字节 + 变长 `RunLocation`（6..26 bit），整包落在 **97–100 字节**。Host/Client `OnPacketReceived` Prefix 先拦截所有携带本协议 ID 的短帧（含 1–8 字节），再按剩余比特数逐字段校验 `hasRoom`、可选 4-bit `roomId`、4-bit `actIndex`、`hasCoord` 与精确期望字节数，不发生跨字节越界，且用 `try/catch` 确保解析异常绝不逃逸至原生网络 `Update()`。

### 3.2 阶段流转与独立 Owner 并发

1. **开局基线握手**：在 `EventSynchronizer.BeginEvent` 建立 staging 并置位持久受控访问标记，待全体 roster 副本完成 `SetInitialEventState` 且 `RunLocationTargetedMessageBuffer.OnLocationChanged` 冻结有效 `RunLocation`（并通过原生 round-trip 验证）后收敛：`VisitOpen`（H→C）→ `VisitAck`（C→H）→ `VisitReady`（H→C）。若客户端在 `VerifiedAwaitReady` 阶段提前收到同 Epoch 的合法 gen-0 Host `Prepare`，先入有界队列（上限为 roster 人数），在收到 `VisitReady` 后按 FIFO 立即处理。
2. **单 Owner 刷新事务（按 Owner 独立并发，A 刷新不阻塞 B）**：
   - `Request`（C→H）→ `Prepare`（H→C）→ `DigestAck`（C→H）→ `Commit`（H→C，Host 先设 `CommitIssued` 并本地 `Commit` 成功后再下发）→ `AppliedAck`（C→H）→ `Resume`（H→C）。
   - `HandleHostAppliedAck` / `HandleHostDigestAck` 显式区分四类消息：匹配当前 `ActiveTx`（优先按 `HostTxnId`/`BaseGeneration`）、匹配 `LastCompletedTx`（同内容幂等丢弃、异内容停局）、确定更老代次（`BaseGeneration < floor && HostTxnId < upperTxn`，安全丢弃）与非法未来代次（停局）。
3. **离房与生命周期收口**：离房（`BeforeExitingRoom` / `OnLocationChanged` 离场）与 `TeardownScope` 统一走幂等清理出口：先失效 scope，逐项从 `_modelBindings` 移除所有活跃与 staging 模型，清空早包、票据与队列，仅留纯值类型 tombstone（按 `RunLocation` 记录各 Owner 已选索引与代次，不持有模型或协调器引用）。若位置已冻结但 staging 尚未收敛即离房，按阶段 1 故障规则收口。

---

## 4. 多副本无 UI 提交、选择仲裁与诊断边界

1. **全副本维护**：每端为冻结名单中的每位玩家维护独立的 `(SlotIndex, Neow, RerollSession, OwnerState)`。远端副本无 Godot 布局订阅者，同步更新 `_generatedOptions` 与 `CurrentOptions`，不在本机触发重排。在提交与选择边界按需调用 `RerollSession.VerifyLivePageIntegrity` 复核当前页 `TextKey`/`Relic.Id.Entry` 摘要与 `_generatedOptions` 引用（无每帧分配）。
2. **四道选择门禁**：
   - `NEventRoom.OptionButtonClicked` Prefix + Finalizer（Pre-Clear 门禁）：校验测量非 pending、引用与 live 摘要一致、协议已就绪且 Owner 处于 `Idle`，签发单次同步 `LocalChoiceTicket`。
   - `EventSynchronizer.ChooseLocalOption(int)` Prefix + Finalizer：先凭持久受控标记拦截活动 Neow 的故障直调（即使 staging 已清空），再校验票据（含 `ReferenceEquals(ticket.Option, CurrentOptions[index])`）或直调门禁。
   - Host `NetHostGameService.OnPacketReceived` Prefix（Pre-Relay 预检）：在原生 `BroadcastMessage` 转发 `OptionIndexChosenMessage` 给其他客户端之前，只读解析并校验 sender、location、phase、live 页完整性及重复/冲突记录，防止非法阶段索引被转发至其他副本。
   - `EventSynchronizer.HandleEventOptionChosenMessage` Prefix + Finalizer：在校验 sender、模型与位置后，先按 `ChoiceSubmitted` / `Finished` / 值类型 tombstone 分类重投（同索引幂等丢弃、冲突索引停局），再对新选择执行 `CurrentOptions.Count` 与阶段检查。
3. **同步发布 Fault 与原生异步 `EventOption.Chosen()` 诊断边界**：
   - `OnChooseLocalOptionFinalizer` 与 `OnHandleEventOptionChosenFinalizer` 负责捕获 `ChooseLocalOption` / `HandleEventOptionChosenMessage` 的同步调度异常并触发 MP Fault。
   - 原生 `EventSynchronizer.ChooseOptionForEvent` 将 `EventOption.Chosen()` 提交给 `TaskHelper.RunSafely` 并存入 `_pendingOptionTasks`，`AwaitPendingOptionTasks` 捕获其异步聚合异常；本 Mod 继续完全沿用原生结算路径，不拦截或替换异步奖励任务，结算后的跨端一致性由原生 `EventRoom.Exit` 的 `Exiting event room` Checksum 与首战 Checksum 实机验收。

---

## 5. 能力边界（v0.2.0 开发版）

- **支持范围**：单人标准开局 Neow（含按现有页面及遗物校验规则处理的原生页面分支），以及新开、标准、非自定义（`!IsCustom && !IsCustomGame`）、无 Modifier、无 DebugOption 的合作多人开局 Neow（2–4 人，全员同构建、一致 gameplay Mod 栈且 gameplay 配置一致）。
- **不支持范围**：多人读档恢复、刷新代次跨存档持久化、掉线重连、Host 迁移、Modifier/自定义（`IsCustom`/`IsCustomGame`）/Daily/Dread/Blitz 多人模式及 `DebugOption` 调试覆盖。非受控模式（在通过共用传输层握手兼容校验后）及 `maxRerolls = 0`（兼容校验通过后）均按原生行为直通。
- **动态几何重排**：完整保留 v0.1.0 `NeowMeasuredReflow.cs` 原文件；多人中仅本地 Owner 的刷新触发重排。
