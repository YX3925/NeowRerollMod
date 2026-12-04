# Neow Reroll Mod — 架构与实现说明 (`feat/multiplayer-v0.2` / Unreleased)

本文档说明 `NeowRerollMod` v0.2.0 开发分支（单人 + 合作多人联机方案 B）的模块划分、单人/多人双轨路由、Host 逐玩家仲裁协议状态机、兼容门禁与消息表前提、原生选择仲裁与诊断边界。

> **验证状态说明**：
> - **已完成本机离线验证**：基于 `sts2.dll`（MVID `c0f649b8-8d57-4a9c-8b07-21aece97dca0`）的 `.NET 9 Release` 构建（0 Error / 0 Warning）、原生 `PacketWriter`/`PacketReader` 位级往返与截断边界回归、Harmony 三组补丁独立安装/卸载验证，以及模拟传输下的状态机与生命周期回归。
> - **待双人实机验收**：ENet 与 Steam 实际联机传输（T03、T05–T10）、原生离房 `Exiting event room` Checksum 与首战同 ID Checksum 一致性、实机渲染边界日志（`measured-reflow complete`）及布局截图。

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
| `NeowNative.cs` | 启动期反射绑定并校验原生事件/UI 成员，提供 `TryResolveCapabilityGate()` 与 `ValidateMultiplayer()` 的 18 个联机与生命周期签名。 |
| `RerollContracts.cs` | 定义 `IRerollBridge`、`RerollBlockReason`、`LocalChoiceTicket`、`RerollUiSettings` 及运行时入口 `NeowRerollRuntime`（保留公开双参 `Configure(IRerollBridge, RerollUiSettings)`，三参多人重载为 `internal`）。 |
| `NeowRerollBridge.cs` | 组合桥接层，按已证实运行模式严格路由至 SP 或已绑定的未释放 MP scope，绝不将多人请求回退至单人逻辑。 |
| `RerollDeterminism.cs` | 保留 v0.1.0 单人逐位一致的 `DeriveSeed` / `OptionDigest`；新增多人 `eventVisitKey` 格式化、配置摘要（`NeowRerollConfig/v1`）与开局基线聚合摘要（`NeowVisit/v1`）。 |
| `RerollSession.cs` | 无 UI 依赖的单 Owner 状态机；多人严格模式校验恰好 3 项标准非锁定非 Proceed 遗物选项、`finally` 双成员独立恢复、`IsNativeStateUncertain` 状态区分及按需 `VerifyLivePageIntegrity` 摘要与 `_generatedOptions` 引用复核。 |
| `LocalRerollBridge.cs` | 单人直通 `IRerollBridge` 实现；区分安全 UI/Prepare 失败（仅停用刷新，保留经验证原生选择）与 `SetEventState` 发布后的不确定状态（阻断选择）。 |
| `NeowRerollPatches.cs` | 核心模型观察、输入监听、原生刷新后处理、布局退出与 `EventOptionClickPatch`（含 `LocalChoiceTicket` + Finalizer）。 |
| `NeowInputRouter.cs` | 纯托管输入与布局状态控制器，等待 `Resume` 与 `NeowMeasuredReflow` 退出 pending，并在日志中区分 `reflow=complete`（可见边界内）、`reflow=failed-or-clipped` 与 `reflow=exited-pending-without-callback`。 |
| `NeowMeasuredReflow.cs` | 保持 v0.1.0 原文件不变：`RenderingServer.FramePreDraw` 几何边界测量与底部防裁切修正。 |
| `Multiplayer/NeowRerollProtocolMessageV1.cs` | 主程序集中唯一的公开具体 `INetMessage` / `IRunLocationTargetedMessage` 结构体，提供逐位边界检查的入站校验与原生 `OptionIndexChosenMessage` 只读预检解析。 |
| `Multiplayer/NeowMultiplayerCompatibility.cs` | 冻结配置摘要、懒加载校验原生 `MessageTypes` 表与完整 wire-map 哈希（含全部 5 个关键消息 ID 逆向回查）、计算 `NeowRerollProtocol-<64HEX>` 兼容标记并执行大厅/开局名单校验。 |
| `Multiplayer/NeowRerollTransaction.cs` | 纯主线程协议状态机 `NeowVisitCoordinator`（无 Godot/Harmony 耦合，可由模拟传输驱动），支持 `VerifiedAwaitReady` 有界早到 `Prepare` 暂存、多代过期 ACK 分类、已完成选择分类与 Host 转发前只读预检。 |
| `Multiplayer/MultiplayerRerollBridge.cs` | 管理 `FreshMultiplayerIntent`、`MultiplayerRunScope`、持久受控访问标记、显式 `_modelBindings` 逐项解除、纯值类型 tombstone、有界早包暂存与原生选择仲裁。 |
| `Multiplayer/NeowMultiplayerPatches.cs` | 独立最小能力门禁（`NeowRerollMod.CapabilityGate`，5 个挂点）与多人运行期补丁组（`NeowRerollMod.Multiplayer`，13 个挂点），均显式按签名绑定。 |

---

## 2. 启动兼容门禁、消息表实测 ID 与握手前提

1. **自动发现与被动查表**：本程序集仅声明一个公开具体消息类型 `NeowRerollProtocolMessageV1`，由原生 `MessageTypes.Initialize()` 自动发现并排序分配 1 字节类型 ID。Mod 启动期不主动重跑或重写原生 `MessageTypes`，仅在原生初始化完成后被动校验：
   - `MessageTypes.Count <= 256` 且全表无空洞、无重复身份；
   - `NeowRerollProtocolMessageV1`、`OptionIndexChosenMessage`、`ClientLobbyJoinRequestMessage`、`ClientLobbyJoinResponseMessage`、`InitialGameInfoMessage` 均逆向回查到精确类型；
   - 本程序集仅贡献 1 个消息类型。
2. **`sts2.dll`（MVID `c0f649b8-8d57-4a9c-8b07-21aece97dca0`）实测消息表 ID**：
   - 原版基表共 **53** 项；仅加载本 Mod（`affects_gameplay: true`）时总表长为 **54** 项：
     - `ClientLobbyJoinRequestMessage` = `7`（与原版一致）
     - `ClientLobbyJoinResponseMessage` = `8`（与原版一致）
     - `InitialGameInfoMessage` = `17`（与原版一致）
     - `NeowRerollProtocolMessageV1` = `29`（按简单类型名排在 `MerchantCardRemovalMessage` `[28]` 之后）
     - `OptionIndexChosenMessage` = `30`（由原版 `29` 顺延至 `30`）
   - **入房预检成立前提（P1-06 收窄范围）**：本版仅支持联机各端使用**一致的 `affects_gameplay: true` Mod 栈**。由于 `NetTypeCache` 将所有 gameplay 消息（含原生与 Mod）按简单类型名统一排序，仅本 Mod 有无差异时上述 3 个握手包 ID（`7`、`8`、`17`）保持不变，本 Mod 的 `PeerVersionInfo` 标记校验可稳定触发并给出 `NetError.ModMismatch`；但若两端存在异构第三方玩法 Mod 且其新增 `INetMessage` 排序位于上述握手包之前，原生 `NetMessageBus.TryDeserializeMessage` 可能在进入 `PeerVersionInfo` 校验前即因 ID 错位导致握手失败。本 Mod 不重写原生消息表。
3. **原生握手承载的兼容标记与最小能力门禁**：
   - 最小能力门禁补丁组（`NeowRerollMod.CapabilityGate`）独立于 `NeowRerollMod.Multiplayer` 安装，覆盖 `PeerVersionInfo.LocalDefault()`、`StartRunLobby.HandleClientLobbyJoinRequestMessage`、`StartRunLobby.BeginRunForAllPlayers`、`NGame.StartNewMultiplayerRun` 与 `RunManager.SetUpNewMultiplayer`。即使运行期补丁组安装失败卸载，仍继续发布 `NeowRerollProtocol-unavailable` 并阻止标准无 Modifier 多人开局，而单人模式可独立正常工作。
4. **上层开局中止路径**：
   - 在 `NGame.StartNewMultiplayerRun` Prefix（返回 faulted `Task<RunState>`）与 `RunManager.SetUpNewMultiplayer` Prefix / Finalizer（抛出异常并在 scope 注册失败时调用 `RunManager.CleanUp(false)` 清理原生状态）接入原生 `NCharacterSelectScreen.StartNewMultiplayerRun` 的 `catch → CleanUpLobby → ReturnToMainMenuWithInternalError` 错误收口链，确保不兼容或 scope 注册失败时不会进入 `StartRun`，也不留下半初始化的 `RunManager.State`。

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

- **支持范围**：单人标准开局 Neow，以及新开、标准、无 Modifier、无 DebugOption 的合作多人开局 Neow（全员同构建、一致 gameplay Mod 栈且 gameplay 配置一致）。
- **不支持范围**：多人读档恢复、刷新代次跨存档持久化、掉线重连、Host 迁移、Modifier/Custom/Daily 模式及 `DebugOption` 调试覆盖。非受控模式及 `maxRerolls = 0`（兼容校验通过后）按原生行为直通。
- **动态几何重排**：完整保留 v0.1.0 `NeowMeasuredReflow.cs` 原文件；多人中仅本地 Owner 的刷新触发重排。
