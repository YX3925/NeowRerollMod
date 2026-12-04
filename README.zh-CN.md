# Slay the Spire 2 — 涅奥开局刷新 Mod (Neow Reroll Mod)

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Target Framework](https://img.shields.io/badge/.NET-9.0-512BD4.svg)](NeowRerollMod.csproj)

[English](README.md) | 简体中文

《杀戮尖塔2》（Slay the Spire 2）开局涅奥（Neow）祝福刷新 Mod。进入开局涅奥祝福事件后，按快捷键（默认 `R` 键）即可重新生成一组全新的标准初始选项，无需退出重开对局。

> **开发分支状态说明（`feat/multiplayer-v0.2` / Unreleased）**：
> - `main` 分支上的 **v0.1.0** 是当前已正式发布的单人版。
> - 本分支实现 **v0.2.0 合作多人联机版（方案 B）**，已完成基于本地 `sts2.dll`（MVID `c0f649b8-8d57-4a9c-8b07-21aece97dca0`）的 `.NET 9 Release` 编译、原生 `PacketWriter`/`PacketReader` 线协议与截断回归、Harmony 补丁组安装/卸载验证及模拟传输状态机测试。
> - **双人实机验收（ENet 与 Steam 实际联机传输、T03 / T05–T10、原生离房与首战 Checksum 及布局截图）尚未执行**；正式发布包将在双人实机验收通过后提供。

---

## 主要功能

- **单人 / 合作多人快捷键刷新**：在开局涅奥事件中（对话进行期间或选项展开后均可）按下 `R` 键，重新抽取标准初始选项；单人模式保持本地同步直通。
- **多人方案 B（Host 逐玩家独立仲裁，已实现并完成离线验证，待实机验收）**：
  - 每位玩家拥有独立的事务、代次与选择锁——玩家 A 刷新时，玩家 B 仍可独立刷新或选择自己的祝福。
  - 通过单一自定义网络消息 `NeowRerollProtocolMessageV1` 执行两阶段同步协议（`Request` → `Prepare` → `DigestAck` → `Commit` → `AppliedAck` → `Resume`），全员核对 32 字节候选摘要完全一致后才同步提交所有玩家副本。
  - **Fail-Closed 安全收口**：在受控开局涅奥访问期间，若出现摘要差异、非法阶段、同步发布异常、单调时钟超时或名单内成员断线，立即冻结受控交互并调度断开连接，避免在分叉状态下继续对局。
- **大厅与开局兼容门禁**：
  - 通过独立挂载的最小 capability gate（`PeerVersionInfo.LocalDefault()` Postfix）在 `gameplayAffectingMods` 中附加 `NeowRerollProtocol-<64位十六进制>`（多人补丁或配置/消息表不可用时发布 `NeowRerollProtocol-unavailable`），绑定游戏 DLL MVID、Mod DLL SHA-256、冻结 gameplay 配置摘要与完整 `MessageTypes` 消息表哈希。
  - 版本、构建或 gameplay 配置不一致的客户端在入房（`NetError.ModMismatch`）或上层开局（`NGame.StartNewMultiplayerRun` / `RunManager.SetUpNewMultiplayer`）阶段即中止启动，不发送 Mod gameplay 包且不留下半初始化 run。快捷键、按钮展示和布局参数允许各端独立配置。
  - **一致 gameplay Mod 栈前提**：v0.2.0 要求联机各端使用一致的 `affects_gameplay: true` Mod 栈；若两端存在异构第三方玩法 Mod 且其新增的 `INetMessage` 类型名排序位于原生握手包（`ClientLobbyJoinRequestMessage`、`ClientLobbyJoinResponseMessage`、`InitialGameInfoMessage`）之前，原生握手反序列化可能先于本 Mod 的 `PeerVersionInfo` 标记校验失败。
- **确定性种子与 RNG 隔离**：
  - 使用对局种子、冻结原生玩家槽位、结构化事件访问键与刷新代次经 SHA-256 派生独立种子。
  - 预生成阶段仅同步替换事件局部 `Rng`，并在 `finally` 中独立恢复 `_generatedOptions` 与 `Rng`，不推进主对局 RNG。
- **保持原生结算链**：
  - 通过原生 `GenerateInitialOptionsWrapper()` 生成候选选项，并在提交时确保 `_generatedOptions` 与 `CurrentOptions` 共享同一批 `EventOption` 实例；不手动派发遗物，不干预原生 Checksum 与存档逻辑。
- **动态几何测量与防裁切（`NeowMeasuredReflow`）**：
  - 保留 v0.1.0 原版 `NeowMeasuredReflow`，在 `RenderingServer.FramePreDraw` 阶段测量真实按钮边界与可视区域交集并校正容器位置（以 `measured-reflow complete` 日志与实机布局截图验收）；多人中仅本地 Owner 的刷新触发重排。
- **多层选择与刷新互斥**：
  - 结合 `OptionButtonClicked` 预清空票据门禁、`EventSynchronizer.ChooseLocalOption` / `HandleEventOptionChosenMessage` 同步器仲裁与 Host 转发前预检，拦截过期旧按钮点击、测量期间误触、重复选择与非法阶段选择。

---

## 安装方式

- **已发布单人版（v0.1.0）**：前往 [Releases](https://github.com/YX3925/NeowRerollMod/releases) 页面下载 `NeowRerollMod-v0.1.0.zip`，将压缩包内的 `NeowRerollMod/` 解压至 `<Slay the Spire 2 安装目录>/mods/`。
- **开发中的多人版（`feat/multiplayer-v0.2` / Unreleased）**：尚未发布预编译 v0.2.0 ZIP，请按下方步骤本地源码编译测试。标准合作多人大厅要求**所有玩家使用同一构建、一致的 gameplay Mod 栈与一致的 gameplay 配置**（`seed`、`rules`、`network`），`ui` 和 `layout` 可按各自习惯调整。

---

## 本地从源码编译

### 环境要求

- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- 本地已安装的《杀戮尖塔2》游戏文件（当前验证构建：`sts2.dll` MVID `c0f649b8-8d57-4a9c-8b07-21aece97dca0`）

### 编译步骤

1. 从本地游戏目录复制以下 3 个程序集到本仓库的 `lib/` 目录下：
   - `sts2.dll`
   - `GodotSharp.dll`
   - `0Harmony.dll`

   > **合规说明**：上述程序集属于游戏或第三方专有二进制文件，已通过 `.gitignore` 排除，本仓库不包含任何游戏本体文件。

2. 在项目根目录执行编译：
   ```bash
   dotnet build -c Release
   ```

3. 将 `bin/Release/` 目录下的 `NeowRerollMod.dll`、`mod_manifest.json` 和 `settings.json` 复制到 `<游戏目录>/mods/NeowRerollMod/`。

---

## 配置说明（`settings.json`）

Mod 启动时优先读取同目录下的 `settings.json`（缺失时依次回退至 `settings.example.json` 及内置默认值）。兼容 v0.1.0 旧版配置文件（缺省 `network` 字段自动采用默认超时）。完整 Schema 见 [`settings.schema.json`](settings.schema.json)。

```json
{
  "schemaVersion": 1,
  "seed": {
    "domain": "NeowRerollDraft/standard-options",
    "algorithmVersion": 1
  },
  "rules": {
    "maxRerolls": null,
    "allowModifierRuns": false,
    "allowDebugOverride": false
  },
  "ui": {
    "hotkey": "R",
    "ctrl": false,
    "alt": false,
    "shift": false,
    "meta": false,
    "showButton": false,
    "buttonText": "刷新涅奥选项",
    "buttonAnchor": "TopRight",
    "buttonOffsetX": -240,
    "buttonOffsetY": 24,
    "buttonMinWidth": 210,
    "buttonMinHeight": 44
  },
  "layout": {
    "bottomGap": 12,
    "tolerance": 0.5,
    "stableSamples": 2,
    "maxSamples": 12
  },
  "network": {
    "handshakeTimeoutMs": 20000,
    "transactionTimeoutMs": 10000
  }
}
```

| 配置项 | 生效范围 | 说明 |
| --- | --- | --- |
| `seed.domain` / `algorithmVersion` | Gameplay（联机需一致） | 种子域（按 Ordinal 原值匹配）与算法版本（多人仅支持 `1`）。 |
| `rules.maxRerolls` | Gameplay（联机需一致） | 单次涅奥最大刷新次数，`null` 不限，`0` 表示关闭多人刷新并直通原生。 |
| `rules.allowModifierRuns` / `allowDebugOverride` | Gameplay（固定 `false`） | v0.2.0 保持禁用。 |
| `network.handshakeTimeoutMs` | Gameplay（联机需一致） | 开局基线握手超时（毫秒，单调时钟，默认 `20000`）。 |
| `network.transactionTimeoutMs` | Gameplay（联机需一致） | 单次刷新事务超时（毫秒，单调时钟，默认 `10000`）。 |
| `ui.hotkey` / `ctrl` / `alt` / `shift` / `meta` | 本地 UI | Godot `Key` 枚举名称与修饰键组合（默认 `R`）。 |
| `ui.showButton` | 本地 UI | 是否显示屏幕按钮（默认 `false`，快捷键优先）。 |
| `layout.*` | 本地 UI | 动态几何重排底部间距、容差与帧采样上限。 |

---

## 项目结构

```text
NeowRerollMod/
├── ModEntry.cs                                # [ModInitializer] 启动入口、冻结配置、独立挂载 SP/CapabilityGate/MP 补丁组
├── NeowRerollBridge.cs                        # 组合桥接层（严格区分单人与多人路由）
├── LocalRerollBridge.cs                       # 单人模式 IRerollBridge 实现
├── RerollContracts.cs                         # IRerollBridge、RerollBlockReason、LocalChoiceTicket 与运行时入口
├── RerollSession.cs                           # 无 UI 依赖的单 Owner 刷新状态机
├── RerollDeterminism.cs                       # 版本化 SHA-256 种子派生及配置/访问/选项摘要
├── NeowNative.cs                              # 启动期校验的原生非公开成员与联机签名反射绑定
├── NeowRerollPatches.cs                       # 事件生命周期、输入、重绘、退出与选项点击票据补丁
├── NeowInputRouter.cs                         # 纯托管输入路由（支持异步多人刷新 + Resume/重排双重解锁与诊断区分）
├── NeowMeasuredReflow.cs                      # 基于 FramePreDraw 的动态几何测量与防裁切修正（保持 v0.1.0 原样）
├── Multiplayer/
│   ├── NeowRerollProtocolMessageV1.cs         # 唯一 INetMessage/IRunLocationTargetedMessage 与逐位定长入站校验
│   ├── NeowMultiplayerCompatibility.cs        # 消息表指纹、协议标记及大厅/开局兼容性校验
│   ├── NeowRerollTransaction.cs               # 纯主线程 Visit 与逐 Owner 事务状态机
│   ├── MultiplayerRerollBridge.cs             # 多人 Scope 生命周期、早包暂存、值类型 tombstone 与选择仲裁
│   └── NeowMultiplayerPatches.cs              # 独立 CapabilityGate 与多人运行期 Harmony 补丁组
├── mod_manifest.json                          # 游戏 Mod 清单（0.2.0 开发版，显式 affects_gameplay: true）
├── settings.json                              # 默认运行配置
├── settings.example.json                      # 配置示例模板
├── settings.schema.json                       # 配置文件 JSON Schema（向后兼容 v0.1.0）
├── NeowRerollMod.csproj                       # .NET 9 项目文件
├── ARCHITECTURE.md                            # 架构设计、协议规范、消息表记录与验证状态说明
├── CHANGELOG.md                               # 版本与开发分支变更记录
└── lib/.gitkeep                               # 本地编译所需外部程序集的占位文件
```

详细架构、协议消息流转、实测消息表 ID 与状态机设计请参见 [`ARCHITECTURE.md`](ARCHITECTURE.md)。

---

## 当前限制与验收范围（v0.2.0 开发版）

- **仅支持新开标准无 Modifier 开局涅奥**：包含运行修饰器（Modifiers）、Daily/Custom 模式、设置 `DebugOption`、规则禁止先古事件或事件以预完成状态启动时，不启用多人刷新，保持原生行为。
- **暂不支持多人读档恢复、掉线重连与 Host 迁移**：退出或断线后需新开对局才能再次使用多人刷新。
- **要求全员同构建、一致 gameplay Mod 栈与一致 gameplay 配置**：标准多人大厅中任意成员缺失 Mod、构建不一致或 gameplay 配置不一致时，将在入房或开局阶段被拒绝。
- **双人实机运输验收待完成**：ENet 与 Steam 真实双实例对局尚未签收；当前离线自动化验证覆盖 Release 构建、线协议位级/截断回归、Harmony 补丁组独立性与模拟传输状态机。

---

## 免责声明与开源协议

- **非官方项目**：本项目为社区独立开发的第三方 Mod，与 Mega Crit Games 及《杀戮尖塔2》官方无任何从属或背书关系。
- **不含游戏本体资产**：本代码库仅包含原创 C# 源码、配置模板与说明文档，不分发任何游戏二进制程序集、反编译源码或受版权保护的游戏资源。
- **开源协议**：采用 [MIT License](LICENSE) 许可发布。
