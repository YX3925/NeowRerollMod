# Slay the Spire 2 — 涅奥开局刷新 Mod (Neow Reroll Mod)

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Target Framework](https://img.shields.io/badge/.NET-9.0-512BD4.svg)](NeowRerollMod.csproj)

[English](README.md) | 简体中文

《杀戮尖塔2》（Slay the Spire 2）单人模式开局祝福刷新 Mod。进入开局涅奥（Neow）祝福事件后，按快捷键（默认 `R` 键）即可重新生成一组全新的标准初始选项，无需退出重开对局。

---

## 主要功能

- **快捷键刷新**：在开局涅奥事件中（对话进行期间或选项展开后均可）按下 `R` 键，即可重新抽取标准初始选项。
- **确定性种子与 RNG 隔离**：
  - 使用对局种子、玩家槽位、事件访问标识与刷新代际（`generation`）经 SHA-256 派生独立种子。
  - 仅在预生成阶段同步替换事件自身的 `Rng`，生成完毕后立即恢复原引用，不推进游戏主 RNG，也不改变原有事件 RNG 状态。
- **保持原生结算链**：
  - 通过原生 `GenerateInitialOptionsWrapper()` 生成候选选项，并在提交时保证运行历史缓存 `_generatedOptions` 与当前显示列表 `CurrentOptions` 共享同一批 `EventOption` 实例。
  - 不手动派发遗物，不改动 HP/金币或原生事件结束与历史记录流程。
- **动态几何测量与防裁切（`NeowMeasuredReflow`）**：
  - 刷新选项后，原生 Tween 动画可能导致选项容器下移、第 3 个选项底边被视口裁切。内置模块在 `RenderingServer.FramePreDraw` 阶段测量真实按钮边界与可视区域交集，动态校正容器位置并保留可配置的底部边距。
- **点击与刷新互斥**：
  - 阻止布局尚未稳定时的重叠触发，拦截刷新后残留旧按钮的过期点击，并在提交原生选择后立即锁定刷新入口。
- **可配置参数**：支持通过 `settings.json` 调整快捷键、修饰键、刷新次数上限及布局边距参数。

---

## 安装方式（直接使用发布包）

1. 前往 [Releases](https://github.com/YX3925/NeowRerollMod/releases) 页面下载 `NeowRerollMod-v0.1.0.zip`。
2. 将压缩包内的 `NeowRerollMod/` 文件夹解压至《杀戮尖塔2》安装目录的 `mods/` 文件夹下：
   ```text
   <Slay the Spire 2 安装目录>/
   └── mods/
       └── NeowRerollMod/
           ├── NeowRerollMod.dll
           ├── mod_manifest.json
           └── settings.json
   ```
3. 启动游戏并启用 Mod，开启单人新对局，进入涅奥事件界面后按 `R` 键即可刷新。

---

## 本地从源码编译

### 环境要求

- [.NET 9.0 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- 本地已安装的《杀戮尖塔2》游戏文件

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

Mod 启动时会优先读取同目录下的 `settings.json`（若不存在则依次回退至 `settings.example.json` 及内置默认值）。完整字段约束见 [`settings.schema.json`](settings.schema.json)。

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
  }
}
```

| 配置项 | 说明 |
| --- | --- |
| `rules.maxRerolls` | 单次涅奥事件允许的最大刷新次数，`null` 表示不限制。 |
| `ui.hotkey` | Godot `Key` 枚举名称（例如 `"R"`、`"F5"`）。 |
| `ui.ctrl` / `alt` / `shift` / `meta` | 触发热键所需的修饰键组合。 |
| `ui.showButton` | 是否显示屏幕按钮（v0.1.0 默认为 `false`，仅启用快捷键）。 |
| `layout.bottomGap` | 最后一个选项底边与可视区域下沿之间保留的安全间距（逻辑像素）。 |
| `layout.tolerance` | 几何收敛判定的像素容差。 |
| `layout.stableSamples` / `maxSamples` | 判定布局稳定所需的连续一致帧数，以及最大采样次数上限。 |

---

## 项目结构

```text
NeowRerollMod/
├── ModEntry.cs              # [ModInitializer] 启动入口、配置加载与 Harmony 补丁挂载
├── NeowRerollPatches.cs     # 事件生命周期、输入、重绘及选项点击的 Harmony 补丁
├── NeowInputRouter.cs       # 纯托管输入路由与布局级状态控制器
├── NeowMeasuredReflow.cs    # 基于 FramePreDraw 的动态几何测量与防裁切修正
├── LocalRerollBridge.cs     # 单人模式 IRerollBridge 实现
├── RerollSession.cs         # 无 UI 依赖的刷新状态机（Reserve → Prepare → Commit）
├── RerollDeterminism.cs     # 版本化 SHA-256 确定性种子派生与选项摘要
├── NeowNative.cs            # 启动期校验的原生非公开成员反射绑定
├── RerollContracts.cs       # IRerollBridge 接口、UI 配置记录与运行时绑定入口
├── mod_manifest.json        # 游戏 Mod 清单文件
├── settings.json            # 默认运行配置
├── settings.example.json    # 配置示例模板
├── settings.schema.json     # 配置文件 JSON Schema
├── NeowRerollMod.csproj     # .NET 9 项目文件
├── ARCHITECTURE.md          # 架构设计与技术实现说明
├── CHANGELOG.md             # 版本变更记录
└── lib/.gitkeep             # 本地编译所需外部程序集的占位文件
```

关于状态机流转、几何测量原理及联机边界说明，请参见 [`ARCHITECTURE.md`](ARCHITECTURE.md)。

---

## 当前限制（v0.1.0）

- **仅支持单人模式**：联机环境下会主动拦截刷新请求（要求单人 `NetGameType` 且 `Players.Count == 1`）。
- **仅支持标准开局涅奥事件**：包含运行修饰器（Modifiers）、设置 `DebugOption`、规则禁止先古事件或事件以预完成状态启动时，不开放刷新。
- **暂不支持读档恢复刷新计数**：在涅奥界面存档并重新加载后，刷新代际计数不会跨存档保留。

---

## 免责声明与开源协议

- **非官方项目**：本项目为社区独立开发的第三方 Mod，与 Mega Crit Games 及《杀戮尖塔2》官方无任何从属或背书关系。
- **不含游戏本体资产**：本代码库仅包含原创 C# 源码、配置模板与说明文档，不分发任何游戏二进制程序集、反编译源码或受版权保护的游戏资源。
- **开源协议**：采用 [MIT License](LICENSE) 许可发布。
