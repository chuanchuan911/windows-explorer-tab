<div align="center">

<img src="Assets/Icon.png" alt="Windows Explorer Tab" width="96" height="96" />

# Windows Explorer Tab

**Lightweight, low-overhead Windows 11 File Explorer tab manager · 轻量化 Windows 11 资源管理器多标签增强工具**

[![Release](https://img.shields.io/badge/release-v1.0.0-00838F?style=flat-square)](https://github.com/chuanchuan911/windows-explorer-tab/releases/tag/v1.0.0)
[![License](https://img.shields.io/badge/license-MIT-43A047?style=flat-square)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2011-0078D4?style=flat-square&logo=windows11&logoColor=white)](https://github.com/chuanchuan911/windows-explorer-tab)
[![Languages](https://img.shields.io/badge/languages-10-00838F?style=flat-square)](#-多语言支持--localization)
[![Runtime](https://img.shields.io/badge/.NET-9.0%20%7C%204.8.1-512BD4?style=flat-square&logo=dotnet&logoColor=white)](https://github.com/chuanchuan911/windows-explorer-tab)
[![Upstream](https://img.shields.io/badge/based%20on-w4po%2FExplorerTabUtility%20v2.5.0-393E46?style=flat-square)](https://github.com/w4po/ExplorerTabUtility)

[简体中文](#-简体中文) · [English](#-english) · [Download v1.0.0](https://github.com/chuanchuan911/windows-explorer-tab/releases/latest) · [Performance Data](#-实测性能对比--measured-performance)

<br />

<img src="Assets/About_zh-CN.png" alt="Windows Explorer Tab About View (ZH-CN)" width="760" />

</div>

---

## 🇨🇳 简体中文

**Windows Explorer Tab** 基于开源项目 [w4po/ExplorerTabUtility](https://github.com/w4po/ExplorerTabUtility) `v2.5.0`（MIT 协议）进行深度性能优化、并发安全重构与功能增强，以独立版本号 **`v1.0.0`** 开源发布。

它基于 Windows 11 原生资源管理器多标签页能力工作，**无需修改任何系统文件、无 DLL 注入**，自动把桌面上新弹出的资源管理器窗口收拢到已有窗口的新标签页里。

### ✨ 核心特性与二次开发增强

| 模块 | 增强内容 |
| --- | --- |
| ⚡ **深度低占用引擎** | 重构 `ProcessWatcher`（存活探针与全量枚举分离，全量快照频率 **120 次/分 → 12 次/分**）、轮询指数退避、`ThreadStatic` 类名缓冲、`WINEVENT_SKIPOWNPROCESS` 过滤、`SearchForTab` 路径缓存。 |
| 🪟 **自动合并 & 复用标签** | 自动把新开资源管理器窗口转为已有窗口标签页；支持再次打开相同目录时直接切到已有标签，避免重复。 |
| 🗂️ **启动合并散落窗口** | 程序启动时自动将桌面上已散落的多个资源管理器窗口收进同一窗口；迁移校验不全时**绝不关闭源窗口**，确保不丢目录。 |
| 💾 **会话快照恢复** | 独立 `SessionWindows` 存储 + 10 秒突发关闭窗，记住关机、注销、退出或关光所有窗口时仍打开的文件夹，下次启动询问恢复，且不清空内存中的最近关闭历史（`Shift+Ctrl+T` 依然可用）。 |
| 🛡️ **稳定性与并发重构** | 修复关机/注销 COM 拆解导致的 `0xe0434352` 崩溃；配置 500ms 去抖 + 全锁 + 临时文件原子替换落盘；低级键鼠钩子改用**无锁不可变热键快照**；全面补齐 `_windowEntryDictLock` 与防 COM 重复释放；修复录制热键钩子泄漏、数字框双倍步长、剪贴板占用异常、含 `%` 目录名报错等 15+ 处隐蔽缺陷。 |
| 🌐 **10 国多语言 & 新界面** | 内置 **10 种语言**即时切换（`English` / `简体中文` / `繁體中文` / `日本語` / `한국어` / `Deutsch` / `Français` / `Español` / `Português (Brasil)` / `Русский`，默认自动跟随系统区域语言，支持英文基础兜底，无需重启）；全新双栏「关于」页；设置页新增「开机自动启动」并与托盘菜单双向同步。 |
| 📦 **安装器修复** | 修复 Inno Setup 安装器在 PowerShell 7 环境下 `Expand-Archive` 受 `PSModulePath` 污染失败的问题，改为直接调用 .NET `ZipFile` 解压。 |

---

## 🌐 多语言支持 / Localization

内置 **10 种语言**，首次启动自动匹配 Windows 系统显示语言（含区域回退，例如 `zh-HK`/`zh-MO` → `繁體中文`、`zh-SG` → `简体中文`、`pt-PT` → `Português (Brasil)`），并可在「首选项 → 语言」随时热切换且自动保留英文底表兜底：

| 语言 / Language | 代码 / Code | 字典文件 / Dictionary |
| --- | :---: | --- |
| English | `en` | `ExplorerTabUtility/Resources/Strings/en.xaml` |
| 简体中文 | `zh-CN` | `ExplorerTabUtility/Resources/Strings/zh-CN.xaml` |
| 繁體中文 | `zh-TW` | `ExplorerTabUtility/Resources/Strings/zh-TW.xaml` |
| 日本語 | `ja` | `ExplorerTabUtility/Resources/Strings/ja.xaml` |
| 한국어 | `ko` | `ExplorerTabUtility/Resources/Strings/ko.xaml` |
| Deutsch | `de` | `ExplorerTabUtility/Resources/Strings/de.xaml` |
| Français | `fr` | `ExplorerTabUtility/Resources/Strings/fr.xaml` |
| Español | `es` | `ExplorerTabUtility/Resources/Strings/es.xaml` |
| Português (Brasil) | `pt-BR` | `ExplorerTabUtility/Resources/Strings/pt-BR.xaml` |
| Русский | `ru` | `ExplorerTabUtility/Resources/Strings/ru.xaml` |

> 💡 欢迎 PR 贡献更多语言：复制 `en.xaml` 翻译并在 `LocalizationManager.AvailableLanguages` 注册 1 行即可自动出现在语言下拉框中。

---

## 📊 实测性能对比 / Measured Performance

测试环境：Windows 11 / 32 逻辑核 / .NET 9，**无侵入实测**（非模拟器估算）。优化版 `v1.0.0` 核心引擎在真实桌面环境下连续运行 **119.96 小时（5.00 天）** 零崩溃：

| 指标 / Metric | 上游原版 `v2.5.0` | **Windows Explorer Tab `v1.0.0`** | 对比变化 |
| --- | --- | --- | --- |
| 生命周期平均 CPU（单核） | `2.86%`（运行 57.5h） | **`0.335%`**（连续运行 **119.96h / 5天**） | **-88.3%**（整机仅 `0.0105%`） |
| 空转稳态采样 CPU（单核） | `1.51% – 5.03%` | **`0.427%`**（62s 采样增量 265.6ms） | **-72% ~ -91%** |
| 物理工作集（Working Set） | `27.8 MB`（长跑） | **`15.75 MB`** | 更低且 5 天稳态无增长 |
| 私有提交内存（Private） | `175.1 MB` | **`89.36 MB`**（托管堆仅 `7.87 MB`） | **-49%**，零内存泄漏 |
| 句柄数 / GDI / USER | `1,269` / — / — | **`811`**（恒定不涨） / **`37`** / **`43`** | 零句柄泄漏 |
| GPU 显存（VRAM / 共享） | `0 – 15.39 MB` | **`0.26 MB`** / **`0.00 MB`** | 几乎为零 |
| 关机 / 长期稳定性 | 偶发 `0xe0434352` 崩溃 | **连续 5 天 0 崩溃、0 异常、0 锁竞争** | 彻底根治 |

---

## 🖼️ 界面预览 / Preview

<details>
<summary>点击展开英文版「关于」页 & 功能演示（Click to expand English UI & demos）</summary>

<br />
<div align="center">
  <img src="Assets/About_en.png" alt="Windows Explorer Tab About View (EN)" width="760" />
  <br /><br />
  <img src="Assets/WindowToTab.gif" alt="Window to Tab" width="760" />
</div>

</details>

---

## 📥 安装与使用 / Installation

1. 前往 **[Releases](https://github.com/chuanchuan911/windows-explorer-tab/releases/latest)** 下载 `WindowsExplorerTab_v1.0.0_Setup.exe`（纯用户级安装，无需管理员权限）。
2. 安装器会自动检测 **.NET 9 Desktop Runtime**（支持 `x64` / `x86` / `arm64`），若未安装可一键下载或自动回退到系统自带 **.NET Framework 4.8.1**。
3. 默认内置 3 组快捷键（可在「快捷方式」页自由增删与录制）：
   - `Win + E`：在新标签页打开主目录
   - `Ctrl + D`：复制当前标签页（保留选中文件）
   - `Shift + Ctrl + T`：重新打开最近关闭的标签页

---

## 🇬🇧 English

**Windows Explorer Tab** (`v1.0.0`) is an open-source fork and deep optimization of [w4po/ExplorerTabUtility](https://github.com/w4po/ExplorerTabUtility) `v2.5.0` (MIT License) for Windows 11.

### Key Improvements over Upstream `v2.5.0`
- **-88% Background CPU Usage**: Splits liveness polling from full process enumeration (`ProcessWatcher`), adds exponential backoff polling, `[ThreadStatic]` class name buffers, `WINEVENT_SKIPOWNPROCESS`, and cached `SearchForTab` lookups — measured at **0.335% single-core CPU** (0.0105% system) over a continuous **5-day run**.
- **Shutdown Crash Fix (`0xe0434352`)**: Isolates every COM unsubscription/release step during `SessionEnding` / `Application.Exit` with idempotent teardown.
- **Concurrency & Reliability Hardening**: Atomic temp-file settings writes, lock-free immutable hotkey snapshots for low-level keyboard/mouse hooks, full dictionary locking, recording hook cleanup on control unload, and 32-bit `TickCount` rollover safety.
- **New Features**: Instant **10-language UI** (`English`, `简体中文`, `繁體中文`, `日本語`, `한국어`, `Deutsch`, `Français`, `Español`, `Português (Brasil)`, `Русский`) with OS culture auto-detection and English fallback, **Merge open windows at startup**, **Restore folders from last session** (10s close-burst window + preserved recently-closed history), **Start with Windows** preference sync, and a compact two-column **About** page.

### Building from Source
Requires Visual Studio / MSBuild (for COM interop `tlbimp`) and .NET 9 SDK:
```powershell
dotnet build ExplorerTabUtility.sln -c Release
```
Targets both `net9.0-windows` and `net481` with `Fody` + `ConfigureAwait.Fody` weaving enabled.

---

## 🙏 Upstream Attribution & License / 上游致谢与协议

This project is open-sourced under the **[MIT License](LICENSE)**.

- **Original Project (Upstream)**: [w4po/ExplorerTabUtility](https://github.com/w4po/ExplorerTabUtility) (`v2.5.0`, MIT License) — Copyright © 2024 w4po
- **Fork & Enhancements**: [chuanchuan911/windows-explorer-tab](https://github.com/chuanchuan911/windows-explorer-tab) — Copyright © 2026 chuanchuan911

Full credit and appreciation to `w4po` for creating the original ExplorerTabUtility.
