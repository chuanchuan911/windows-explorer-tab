# Windows Explorer Tab

> **Lightweight, low-overhead Windows 11 File Explorer tab utility — forked & enhanced from [w4po/ExplorerTabUtility](https://github.com/w4po/ExplorerTabUtility) v2.5.0 (MIT License).**

Windows Explorer Tab automatically turns every new Windows 11 File Explorer window into a tab of an existing window, reuses already-open folders, merges scattered windows at startup, remembers open folders across sessions, and provides customizable keyboard/mouse shortcuts — built natively on top of Windows 11 tabs with zero system file patching.

---

## 简体中文简介

**Windows Explorer Tab** 基于开源项目 [w4po/ExplorerTabUtility](https://github.com/w4po/ExplorerTabUtility) `v2.5.0`（MIT 协议）进行二次开发、深度性能优化与稳定性重构，以独立版本号 **`v1.0.0`** 开源发布。

### 相比上游 v2.5.0 的核心增强与修复

1. **深度低占用性能优化**
   - 重构 `ProcessWatcher`：将存活探测与全量进程枚举拆离（由每 500ms 全量快照降至事件探针 + 5s 安全网），搭配指数退避轮询、`ThreadStatic` 类名缓冲、`WINEVENT_SKIPOWNPROCESS` 过滤和 `SearchForTab` 路径缓存。
   - **实测表现**（Windows 11 / 32 逻辑核，连续运行 **119.96 小时 / 5 天**）：
     - 生命周期平均单核 CPU：**2.86% → 0.335%**（整机 **0.0105%**，下降 **-88.3%**）
     - 物理工作集（稳态）：**15.8 MB**，托管堆 **7.87 MB**，GPU 显存 **0.26 MB**，句柄稳定无泄漏，0 崩溃
2. **新增实用功能**
   - **运行时中英双语切换**（简体中文 / English，无需重启，默认跟随系统语言）
   - **启动时自动合并已打开的窗口**（默认开启，迁移不全绝不关闭源窗口，避免丢文件夹）
   - **启动时恢复上次打开的文件夹**（独立 `SessionWindows` 存储 + 10 秒突发关闭窗，支持关机/注销/退出/关光窗口，且不清空内存最近关闭历史）
   - **设置页「开机自动启动」**（直接读写注册表，与托盘菜单双向同步）
   - **全新重做的「关于」页**（紧凑双栏布局，默认窗口一屏完整呈现，清晰标注开源信息与上游 MIT 致谢）
3. **稳定性与并发安全重构**
   - 修复关机/注销时 COM 退订导致的 `0xe0434352` 崩溃（拆解步骤全隔离 + 幂等 Dispose）
   - `SettingsManager` 500ms 去抖 + 全锁序列化 + 临时文件原子替换落盘，防止关机中断截断配置
   - `Keyboard` / `Mouse` 低级钩子线程改为**无锁不可变快照**读取热键列表，消除保存瞬间并发修改异常
   - `ExplorerWatcher` 全量 `_windowEntryDictLock` 保护与防 COM 重复释放、`StaTaskScheduler` 2s 超时防后台线程崩溃、`HotKeyProfileControl` 卸载自动清理录制钩子、`NumericInputControl` 单击步长去重与剪贴板占用容错
   - 修复 Inno Setup 安装器在 PowerShell 7 环境下 `Expand-Archive` 受 `PSModulePath` 污染失败的问题

---

## Features / 主要功能

- **Auto Tab Conversion**：将所有新打开的资源管理器窗口自动合并为已有窗口的新标签页
- **Reuse Tabs**：再次打开同一文件夹时直接切换到对应已有标签页
- **Startup Window Merge**：启动时将桌面上散落的多个资源管理器窗口收进同一个窗口
- **Session Snapshot Restore**：记住关机、注销、退出或关掉全部窗口前的文件夹并在下次启动询问恢复
- **Reopen Closed & Tab Search**：恢复已关闭标签页（保留先前选中项）及全局标签页搜索弹窗
- **Customizable Shortcuts**：可自由配置键盘/鼠标快捷键（新建、复制、重开、分离标签、窗口贴边、前进/后退等）
- **Bilingual UI**：内置 `English` / `简体中文` 即时切换

---

## Requirements / 系统要求

- Windows 11（原生支持资源管理器多标签页的版本）
- .NET 9 Desktop Runtime（或 .NET Framework 4.8.1，安装器自动检测与匹配）

---

## Building from Source / 从源码构建

### 使用 Visual Studio / MSBuild（含 `tlbimp`）
```powershell
dotnet build ExplorerTabUtility.sln -c Release
```
（完整工程支持 `net9.0-windows` 与 `net481` 双目标，编译期使用 `Fody` + `ConfigureAwait.Fody` 织入 `ConfigureAwait(false)`。）

---

## Upstream Attribution & License / 上游致谢与开源协议

本项目采用 **[MIT License](LICENSE)** 开源。

- **原项目（Upstream）**：[w4po/ExplorerTabUtility](https://github.com/w4po/ExplorerTabUtility) (`v2.5.0`, MIT License) — Copyright © 2024 w4po
- **二次开发与维护**：[chuanchuan911/windows-explorer-tab](https://github.com/chuanchuan911/windows-explorer-tab) — Copyright © 2026 chuanchuan911

完整保留上游版权与许可声明，向原作者 `w4po` 致谢。
