# Neow Reroll Mod — 架构与实现说明

本文档说明 `NeowRerollMod`（v0.1.0 单人验证版）的模块划分、核心状态机、输入路由、动态几何重排机制以及当前能力边界。

---

## 1. 总体架构

设计核心是将**事件模型状态机**、**单人/联机仲裁桥接层**、**输入路由层**与**UI 几何修正层**解耦：

```text
原生 NEventLayout._Input (Postfix)
  → NeowInputRouter (屏幕门禁 + 业务门禁)
  → LocalRerollBridge.TryRequest(Neow)
  → RerollSession: Reserve → Prepare (临时 Rng + 原生 Wrapper) → Commit (同步缓存 + SetEventState)
  → 原生 StateChanged → NEventRoom.RefreshEventState (Postfix)
  → NeowInputRouter.AfterNativeRefresh → 原生 SetDialogueLineAndAnimate(0)
  → NeowMeasuredReflow.Schedule (FramePreDraw 动态几何测量与位置修正)
```

各模块职责如下：

| 文件 | 职责 |
| --- | --- |
| `ModEntry.cs` | `[ModInitializer(nameof(Init))]` 启动入口；读取 `settings.json`，校验并绑定运行期依赖，挂载 Harmony 补丁。 |
| `NeowNative.cs` | 启动期绑定并校验原生非公开成员（`GenerateInitialOptionsWrapper`、`SetEventState`、`EventModel.set_Rng`、`_generatedOptions`、`_ancientEvent`）。任一签名不匹配时在启动阶段即抛出异常，避免运行期静默损坏状态。 |
| `RerollContracts.cs` | 定义 Mod 自定义桥接接口 `IRerollBridge`、`RerollUiSettings` 及静态运行时入口 `NeowRerollRuntime`。 |
| `RerollDeterminism.cs` | 确定性种子派生与候选选项有序摘要计算。 |
| `RerollSession.cs` | 不依赖 UI 的显式状态机，负责单次涅奥事件实例的预留、预生成、校验、提交与选择锁。 |
| `LocalRerollBridge.cs` | 单人模式下的 `IRerollBridge` 实现，以 `ConditionalWeakTable<Neow, RerollSession>` 为每个 `Neow` 实例维护独立会话。 |
| `NeowRerollPatches.cs` | Harmony 补丁集合，覆盖模型生命周期观察、输入监听、原生刷新后处理、布局退出清理与选项点击门禁。 |
| `NeowInputRouter.cs` | 纯托管输入与视图状态控制器，不继承或注册自定义 Godot Node 虚回调，避免脚本绑定兼容性问题。 |
| `NeowMeasuredReflow.cs` | 针对刷新后选项底边可能被视口裁切的问题，通过 `RenderingServer.FramePreDraw` 进行多帧几何边界测量与位置校正。 |

---

## 2. 为什么必须走原生 Wrapper 且不重进开局

1. **禁止重调开局流程**：重新进入事件初始化流程（如 `BeginEvent` / `BeforeEventStarted`）会触发重复治疗、状态重置或所有权断言异常，且不应通过改写 `IsFinished` 复活已完成事件。
2. **必须通过 `GenerateInitialOptionsWrapper()` 生成候选**：
   - 该 Wrapper 内部统一执行规则检查（`ShouldAllowAncient`）、更新 `_generatedOptions` 缓存、处理 `DebugOption` 与空选项替换。
   - 结算时运行历史记录（`UpdateRunHistory`）读取的是 `_generatedOptions`。因此提交新选项时，必须保证 `_generatedOptions` 与 `CurrentOptions` 持有**同一批 `EventOption` 实例**，确保界面显示、实际获得遗物与对局历史三者完全一致。
3. **标准选项数与独立入口**：刷新操作不作为原生 `EventOption` 插入选项列表，避免改变原生选项索引结构。

---

## 3. 状态机与核心流程

### 3.1 `RerollSession` 状态流转

```text
Ready ──► Reserved ──► Preparing ──► Prepared ──► Publishing ──► Ready
  │
  └── 原生选择先提交 ──► ChoiceSubmitted ──► Finished

任意状态校验失败或提交异常 ──► Faulted
```

- **创建条件**：仅在原生 `AncientEventModel.SetInitialEventState(bool)` 正常执行完毕、且 `isPreFinished == false`、无 Run Modifiers、无 `DebugOption`、规则允许先古事件时创建；对同一 `Neow` 实例的重复观察（`ObserveInitial`）保持幂等，不覆盖已有 `Generation` 或锁状态。
- **确定性种子派生（`RerollDeterminism.DeriveSeed`）**：
  为避免依赖非确定性全局随机源，使用固定字节序（Little-Endian）依次编码：
  `seedDomain || algorithmVersion || eventVisitKey || runSeed || playerSlot || eventId || generation`
  对编码字节序列计算 SHA-256 哈希，并取前 8 字节作为小端 `ulong` 种子：
  $$\text{seed} = \operatorname{LE64}\!\left(\operatorname{SHA256}(\text{payload})[0..8]\right)$$
- **同步预生成（`Prepare`）**：
  在主线程同步执行：保存原有 `_generatedOptions` 与 `model.Rng` 引用 → 安装 `new Rng(seed)` → 调用 `GenerateInitialOptionsWrapper()` → 校验选项非空、均带遗物且未被选中 → 在 `finally` 中无条件恢复原有 `_generatedOptions` 与 `model.Rng`。整个过程不包含 `await`，不推进主对局 RNG 或原生事件 RNG。
- **原子提交（`Commit`）**：
  比对 `generation`、候选摘要（`OptionDigest`）及当前页面未变化后，将同一批候选写入 `_generatedOptions` 并调用 `SetEventState(InitialDescription, candidate.Options)`，触发原生 `StateChanged` 通知 UI 重建按钮。若订阅器在 `SetEventState` 之后抛出异常，状态机转入 `Faulted` 并停止后续刷新交互。

---

## 4. 输入路由与选择互斥

### 4.1 托管输入路由（`NeowInputRouter`）

Mod 不通过自定义 Godot `Control` 子类覆写 `_Input` / `_UnhandledInput`，而是直接对原生 `NEventLayout._Input(InputEvent)` 挂载 Harmony Postfix，再将事件分发给绑定到该 `NAncientEventLayout` 的托管 `Context`。

触发一次刷新需同时通过两层门禁：
1. **屏幕门禁（`ScreenGate`）**：布局处于活动状态且可见、对应 `NEventRoom` 为当前活动屏幕上下文（`ActiveScreenContext`）、当前焦点不在文本输入框（`LineEdit` / `TextEdit`）、输入事件尚未被消耗。
2. **业务门禁（`BusinessGate`）**：不存在进行中的几何测量任务（`!NeowMeasuredReflow.IsPending`）、视图不处于 `Refreshing` / `Reflowed` / `ChoiceSubmitted` / `Finished` / `Faulted` 阶段，且 `LocalRerollBridge` 确认单人上下文及会话可预留。

### 4.2 选择与刷新竞争防护

在 `NEventRoom.OptionButtonClicked(EventOption, int)` 的 Prefix 补丁中执行以下校验（针对单人模式下的标准遗物选项）：
1. 若布局测量仍在进行（`NeowMeasuredReflow.IsPending(layout)`），拒绝点击。
2. 校验 `option` 实例与 `model.CurrentOptions[index]` 引用一致，拦截刷新前残留按钮的过期点击。
3. 调用 `bridge.TryBeginChoice(model)` 将会话锁定至 `ChoiceSubmitted`，确保遗物异步结算期间无法再次触发刷新。

---

## 5. 动态几何测量重排（`NeowMeasuredReflow`）

### 5.1 问题成因

当刷新替换选项后，原生 `RefreshEventState` 会清空旧对话并重建选项按钮，随后调用 `SetDialogueLineAndAnimate(0)` 完成布局过渡。此时原生方法创建的位移动画目标基于尚未完成延迟排版的容器尺寸，容易导致选项列表偏低、最后一项底边超出视口下沿。

### 5.2 测量与校正算法

`NeowMeasuredReflow.Schedule` 紧随原生 `SetDialogueLineAndAnimate(0)` 调用：
1. 立即终止旧的位置 `Tween`，对 `_optionsContainer` 及 `_content` 触发 `QueueSort()`。
2. 订阅 `RenderingServer.FramePreDraw`，在每帧渲染前测量统一视口坐标系（含 Canvas/UI 缩放）下的几何边界：
   - 可视区域 $\mathcal{A}$：`_contentContainer` 边界、视口可见矩形及所有启用 `ClipContents` 的祖先控件矩形的交集。
   - 选项总边界 $\mathcal{R}$：所有可见选项按钮在 `_content` 本地坐标系下无重叠排版后的并集，再映射回视口坐标。
   - 若 $\mathcal{R}$ 高度超出可用高度（$\mathcal{A}_{\text{height}} - \text{gap}$），说明单靠平移无法容纳，记录错误并退出，不强行截断。
   - 否则计算视口纵向修正量：
     $$\Delta y = \mathcal{A}_{\text{bottom}} - \text{gap} - \mathcal{R}_{\text{bottom}}$$
     通过 `_content` 父节点的逆仿射变换 $T_{\text{parent}}^{-1}$ 转换回本地位移并累加到 `_content.Position`。
3. 当连续 `StableSamples`（默认 2）帧测得的按钮区域、可视区域与容器宽度变化均在 `Tolerance`（默认 0.5 px）以内时，恢复按钮键盘焦点、注销 `FramePreDraw` 回调并通知路由刷新状态；若超过 `MaxSamples`（默认 12）仍未收敛，记录日志并安全退出。
4. 布局退出树（`NAncientEventLayout._ExitTree` Prefix）或新一次刷新启动时，立即取消并注销残留测量任务。

---

## 6. 当前边界与未实现范围

- **单人限定**：`LocalRerollBridge.IsSingleplayerContext` 要求运行中、处于 `IsSingleplayerOrFakeMultiplayer` 且 `Players.Count == 1`。多人联机模式下，不同端可能独立模拟同一玩家事件或通过选项索引同步选择，因此本版刻意不在联机模式回退至单人逻辑；未来若扩展联机，需在 `IRerollBridge` 之上接入 Host 有序仲裁、跨端 `OptionDigest` 一致性校验与全局 Resume 屏障。
- **特殊开局禁用**：存在 Run Modifiers、启用 `DebugOption` 或事件以预完成状态进入时，会话不会初始化，保持原生行为不变。
- **跨存档状态**：尚未接入游戏事件存档/读档序列化，重载存档后 `Generation` 从 0 重新计算。
