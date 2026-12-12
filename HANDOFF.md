# ExplorerTabUtility 优化分支 · 交接简报（Continuation Brief）

> 用途：把本项目的来龙去脉、已做/未做、实测数据、验证方法、踩过的坑、以及**当前遗留问题**一次性讲清楚，供新的对话直接接手继续开发。
> 写于 2026-12-08。所有"实测"数字均来自本机真实运行；所有"推断"都明确标注。
> 配套文档（都在仓库根目录，**未纳入 git**）：`PERFORMANCE-REPORT.md`（瓶颈分析+改动清单+实测）、`TESTING.md`（怎么测、怎么回归）。本文件是它们的**索引 + 现状补充 + 交接清单**，细节仍以那两份为准（但注意第 11 节列出的 6 处文档失真）。

---

## 0. 新对话开场建议

第一句话可以直接说：

> 读 `HANDOFF.md`，然后按第 11 节「遗留问题」从 P0 开始。注意：仓库当前是 detached HEAD 且全部改动未提交；用户实时 `settings.json` 被验证脚本覆盖过，热键当前不可用。

---

## 1. 项目是什么、目标是什么

* 上游：`w4po/ExplorerTabUtility` **v2.5.0**（commit `fad7363`，tag `v2.5.0`），仓库 `g:/wwwwwweichengxu/ExplorerTabUtilityYOUHUA/`。
* 原始诉求（用户原话大意）：**打开新文件夹卡顿**、**CPU / 内存 / 显存占用高**。
* 实际结论（必须诚实传达）：
  * **CPU 明显下降**（同条件 −51 % ~ −72 %，稳态 0.3 %–0.6 % 单核）。
  * **内存、句柄、显存基本没有变化**（显存两版完全相同；早前"工作集 −36.7 MB"是窗口状态不对称造成的假象，已更正）。
  * **"打开文件夹卡顿"的主因不在本程序**：程序自身每次打开只花约 8 ms CPU，而端到端 100–277 ms（平均 206 ms），约 96 % 在 explorer 自己建窗/加载视图上。
  * 顺带修掉了一个上游既有缺陷：关机/注销时进程崩溃（`0xe0434352`）。
  * 新增 5 项功能（本地化、新 About、开机自启复选框、启动合并窗口、启动恢复上次文件夹）。

---

## 2. 环境与关键路径（全部已核实）

| 项 | 值 |
| --- | --- |
| 仓库 | `g:\wwwwwweichengxu\ExplorerTabUtilityYOUHUA` |
| git 状态 | 分支 **`perf/2.5.7`**（基于 tag `v2.5.0` / `fad7363`）；remote `origin` = `https://github.com/w4po/ExplorerTabUtility.git` |
| 已安装版本 | `%LOCALAPPDATA%\Programs\ExplorerTabUtility\ExplorerTabUtility\`（**v2.5.7-perf**，`AssemblyVersion=2.5.7.0`，已启用 `ConfigureAwait.Fody`） |
| 设置文件 | `%APPDATA%\ExplorerTabUtility\settings.json` —— **已于 v2.5.7-perf 彻底修复**（恢复默认 3 档热键、`KeyboardHook=true`、`RememberOpenFolders=true`、清掉残留 `SessionWindows`） |
| 安装包 | 仓库 `artifacts\ExplorerTabUtility_v2.5.7-perf_Setup.exe`；6 个载荷 zip 在 `G:\wwwwwweichengxu\ETU-verify\packaging\artifacts\` |
| Inno Setup | `G:\wwwwwweichengxu\dshx\vendor\inno\ISCC.exe`（`installers\installer.iss` 已修复 PowerShell 7 `PSModulePath` 导致 `Expand-Archive` 失败的问题） |

### 2.1 构建方式（重要：不能用仓库自带 sln）

本机装了 VS 2022 BuildTools，但**没有 .NET SDK 解析器组件，也没有 `tlbimp.exe`**，而上游 csproj 的 `COMReference`（SHDocVw / Shell32）需要它。因此：

1. `pwsh -NoProfile -File G:\wwwwwweichengxu\ETU-verify\gen-interop.ps1`
   用 .NET Framework 的 `TypeLibConverter` 从系统类型库生成**真实**互操作程序集（等价 tlbimp）：`interop\Interop.SHDocVw.dll`（154 112 B，与系统残留官方 PIA 大小一致）、`interop\Interop.Shell32.dll`。
2. 用 `G:\wwwwwweichengxu\ETU-verify\Verify.csproj` 构建（`net9.0-windows` 与 `net481` 双目标）：
   * `EnableDefault*Items=false`，手动 `Compile Include="src\**\*.cs"` / `Page Include="src\**\*.xaml"` / `ApplicationDefinition Include="src\App.xaml"`；
   * 互操作程序集用**普通 Reference + Private=true**，**不能**开 `EmbedInteropTypes`（本地生成的不带 PrimaryInteropAssembly 标记）；
   * net481 用 `Microsoft.NETFramework.ReferenceAssemblies` 1.0.3 补 targeting pack。
   * 命令形如：`$env:PATH="$env:LOCALAPPDATA\dotnet-sdk9;$env:PATH"; dotnet build G:\wwwwwweichengxu\ETU-verify\Verify.csproj -c Release`
   * 产物：`G:\wwwwwweichengxu\ETU-verify\bin\Release\net9.0-windows\ExplorerTabUtility.exe`（可就地运行）
3. 基线对照版：`ETU-verify\baseline-proj\VerifyBase.csproj`（`git archive HEAD` 导出的未修改 v2.5.0）。
4. 打包：`pwsh -NoProfile -File G:\wwwwwweichengxu\ETU-verify\packaging\pack.ps1 -Version v2.5.x-perf`
   （默认参数是 `v2.5.1-perf`，**记得传版本**；6 个组合 x64/x86/arm64 × net9.0/net481，`/p:DebugType=none`；产物在 `packaging\artifacts\`，再拷进仓库 `artifacts\`）
5. 安装：`pwsh -NoProfile -File G:\wwwwwweichengxu\ETU-verify\packaging\install-fixed.ps1`
   （会先 `Stop-Process` 现有实例 → `/VERYSILENT` 安装 → 校验载荷含 `DisposeHook` / `ShouldRunFullScan` 标记 → 启动应用；脚本里的 setup 路径写死为 v2.5.6-perf）

### 2.2 本机 PowerShell 注意事项（踩过坑）

* `powershell` 指向 **Windows PowerShell 5.1**，按 ANSI 解码 `.ps1` → 脚本里有中文就乱码/引号错配。**凡跑 `.ps1` 一律用 `pwsh -NoProfile -ExecutionPolicy Bypass -File xxx.ps1`**（PS 7.6.6 已在 PATH）。
* 函数里不要用裸字符串做输出（会被 `return` 一起带出去变数组），用 `Write-Host`。
* 不要对同一文件 `Get-Content` + `Set-Content` 做编码转换（会被安全策略拦，且可能损坏文本）；改文件用编辑工具。
* 方法调用要带括号（`[X]::Go()`），漏括号会静默不执行。
* 命令里**不要出现 `%VAR%` 形式**（工具的安全检查会把它当 cmd 语法拦下）；用 `-match` / `-like` 配 PowerShell 写法。

---

## 3. 版本演进（v2.5.1 → v2.5.6-perf）

| 版本 | 内容 | 状态 |
| --- | --- | --- |
| v2.5.1-perf | 性能优化首版 | **已删除**（会关机崩溃） |
| v2.5.2-perf | + 关机/注销崩溃修复（`0xe0434352`） | 已删除 |
| v2.5.3-perf | + 运行时中英切换（`LocalizationManager` + 两份词条表）+ 全新 About 页 | 已删除 |
| v2.5.4-perf | + 设置页「开机自动启动」复选框 | 已删除 |
| v2.5.5-perf | + 「启动时合并已打开的窗口」（默认开） | 已删除 |
| v2.5.6-perf | + 「启动时恢复上次打开的文件夹」（`RememberOpenFolders` / `SessionWindows`，默认开）；确认框改到 WPF 调度线程；顺带消除 `SearchForTab` 的逐标签跨进程 COM 读取 | 已删除 |
| **v2.5.7-perf** | 全面修整：补齐程序集版本号与 `ConfigureAwait.Fody` 织入；修复会话恢复 4 项逻辑缺陷（正常退出覆写清空、清空最近关闭历史、全天旧窗口堆砌、无窗口恢复竞态与动态开关生效）；修复启动合并源窗口保护与拒绝恢复后续合并；全面补齐 `_windowEntryDictLock` 与防 COM 双释放；修复 `SettingsManager` 原子写盘、`StaTaskScheduler` 超时防崩、`ProcessWatcher` 释放同步、`Helper` 32 位回绕；修复托盘自启双向同步与语言切换误重开钩子；删除 2 个死代码文件；修复 `installer.iss` 在 PS7 下解压失败；修复全部验证脚本的配置还原保护与 UIA 窗口匹配 | **当前已安装**，setup.exe 在 `artifacts\` |

---

## 4. 代码改动地图（关键符号与位置，已逐条核对）

### 4.1 性能优化（P0–P6）

* `Helpers/ProcessWatcher.cs`（+167/−…）
  * `CheckTrackedProcesses()`（每 500 ms，只对已跟踪进程做 `HasExited`）与 `DiscoverNewProcesses()`（仅在探针报告变化或 5 s 安全网到期时执行）拆分；新增 `ShouldRunFullScan`、可选参数 `Func<bool>? fullScanProbe`、`int fullScanIntervalMs = 5_000`。
  * 效果：全量进程快照 **120 次/分钟 → 12 次/分钟**。
* `Helpers/Helper.cs`
  * `GetNextPollDelay(attempt, maxDelayMs)`：从 2 ms 起指数退避，应用于全部 8 个 `DoUntil*` 变体。
  * `IsCtrlShiftDown()` 改双向 120 ms 缓存（并修掉 `long.MinValue` 哨兵导致的时间差溢出——曾会永远返回缓存 false）。
  * `HiddenWindows` 上界 `MaxHiddenWindows = 512` + `TrimHiddenWindows()`（`IsWindow` 回收）。
  * `GetMainExplorerProcess()` → `TryGetMainExplorerProcessId(out int)`（不再泄漏 `Process`）；`GetExecutablePath()` 缓存并释放；`IsExplorerEmptySpace` 在 `finally` 里 `ReleaseComObject`；`ListenForNewExplorerTabAsync` 改为沿 `FindWindowEx` 链走、去掉每轮 `HashSet` 分配；`NormalizeLocation` 无需替换时不复制字符串。
* `Hooks/ExplorerWatcher.cs`（+626 行，含功能改动）
  * `HasShellProcessChanged()`（约 line 38）：`FindWindow("Shell_TrayWnd")` + `GetWindowThreadProcessId`，PID 变化即触发全量扫描。
  * `OpenTabNavigateWithSelection(..., bool avoidTabReuse = false)`（line 825）：无待恢复选中项时**不再等待 `NavigateComplete2`**（原来无条件等最长 5 s 且持有标签页创建锁）。
  * `GetRecentlyCreatedWindow` 的 `Keys.Contains` → `ContainsPrimary`（哈希）；`GetMainWindowHWnd` 去掉 `Reverse()+OrderByDescending()` 双重物化；`GetWindows()` 先锁内复制键、再锁外做 COM。
  * `OnExplorerProcessTerminated`（line 1117）改为"先收集、再删除"，修掉 O(n²) + 边遍历边删除导致的漏删。
  * `OnShellWindowRegistered` 的 `finally` 增加 `hWnd != 0` 判断；`GetTabHandle` 对句柄冲突容错（不再产生未观察异常）。
  * `SetWinEventHook(..., WINEVENT_SKIPOWNPROCESS)`（line 1191）把本进程自身显示事件挡在回调外。
* `Managers/SettingsManager.cs` + `App.xaml.cs`
  * `SaveSettings()` 改为合并请求 → **500 ms 去抖**（`SaveDebounceMs`，line 28）在线程池写盘；序列化加锁；新增 `FlushSettings()`（line 268）在 `App.OnExit`（line 39）与 shell 拆解时强制落盘。
* `WinAPI/WinApi.cs`
  * `GetWindowClassName` / `IsWindowHasClassName` 用 `[ThreadStatic] StringBuilder` 复用（664 B → 80 B）；新增 `CountWindowsEx(className, parent, stopAt)`、`IsWindow`、`WINEVENT_SKIPOWNPROCESS`、`WM_CLOSE`。
* `Helpers/StaTaskScheduler.cs`：`Dispose` 的 `Join()` 加 **2 s 超时**（原来无超时，退出可能挂起）。
* `Managers/UpdateManager.cs`：释放 `Helper.GetIcon()` 返回的 `Icon`（HICON）。

### 4.2 关机 / 注销崩溃修复（上游既有缺陷）

* `ExplorerWatcher.Dispose()`（line 1413）：`_disposed` 幂等（`HookManager.Dispose()` 同时挂在 `Application.Exit` 与 `SessionEnding`，会被调两次）。
* `ExplorerWatcher.DisposeShellObjects()`（line 1212–1342）：**每一步独立 try/catch**，异常不逃逸，同时仍释放全部 COM 对象；补 shell 未初始化时的空引用保护；拆解前先 `PersistWindows()` + `FlushSettings()`。
* `HookManager.Dispose()`（line 209）：幂等 + 逐 hook 容错（`DisposeHook`）。
* 崩溃证据：Windows 事件日志 `.NET Runtime` id 1026，`InvalidCastException` → `IConnectionPoint` `QueryInterface` 失败 `0x8001010E (RPC_E_WRONG_THREAD)`，栈在 `remove_WindowRegistered` ← `DisposeShellObjects` ← `Dispose` ← `HookManager.Dispose` ← `SessionEndingCancelEventArgs`。**该段代码在 v2.5.0 中完全相同，本次未触碰其订阅逻辑。**

### 4.3 运行时本地化

* 新增 `Managers/LocalizationManager.cs`：`Initialize()` / `Apply(code)` / `ResolveLanguage(configured)` / `Get(key)` / `Format(key, args)` / `CurrentLanguage` / `event LanguageChanged`；XAML 侧用 `{DynamicResource L_xxx}`，code-behind 用 `Get`；切换语言 = 替换合并进 `Application.Resources` 的那一份 `ResourceDictionary`，**无需重启**。
* 新增 `Resources/Strings/en.xaml`、`Resources/Strings/zh-CN.xaml`：**各 128 个 `x:Key`**（键集合一致，有脚本校验）。
* `App.xaml.cs:18` 在建任何 UI 之前 `LocalizationManager.Initialize()`。
* 代码构建的 UI（托盘菜单、热键配置行）通过 `LanguageChanged` 自刷新：`Managers/ProfileManager.RefreshPanel()`（改为 public）、`UI/Views/Controls/SystemTrayIcon.xaml.cs`、`UI/Converters/EnumDescriptionConverter.cs`（走 `LocalizationManager.Get($"{TypeName}_{value}")`）、`UI/Views/CustomMessageBox.xaml.cs`（按钮词条化）。

### 4.4 新 About 页

* `UI/Views/AboutView.xaml(.cs)` 从零重写：图标+名称+版本徽标+简介 → 软件信息表（版本/运行环境/系统架构/开源协议/作者/项目主页）→ 主要功能 6 条 → 三个链接按钮（GitHub 点星 / 报告问题 / 检查更新）。
* 删除：`Helper.GetSupporters`、`Constants.NotifyIconText`、`Models/SupporterInfo.cs`、`UI/Converters/Base64ImageConverter.cs`，并去掉启动时对 jsDelivr 赞助者 SVG 的网络请求。

### 4.5 设置页三个复选框 + 语言下拉

`UI/Views/MainWindow.xaml`：
* `CbLanguage`（line 216–221，两个 `ComboBoxItem`，`Tag` = `en` / `zh-CN`）
* `CbStartWithWindows`（line 224）—— 状态**不存 settings.json**，每次直接读注册表（`RegistryManager.IsStartupEnabled`）；勾选写 `HKCU\...\Run\ExplorerTabUtility` = 当前 exe 全路径，取消同时删 `Run` 与 `Explorer\StartupApproved\Run` 下的同名值；与托盘菜单双向同步。
* `CbMergeOpenWindows`（line 227）→ `SettingsManager.MergeOpenWindowsOnStartup`（默认 `true`）
* `CbRememberOpenFolders`（line 239）→ `SettingsManager.RememberOpenFolders`（默认 `true`）
* `MainWindow.xaml.cs:102 StartHooks()`：仅当 `IsWindowHookActive` / `IsMouseHookActive` / `IsKeyboardHookActive` 为 true 时才启动对应钩子（**这正是 P0 的关键**）。

### 4.6 启动时合并已打开的窗口

* `Hooks/ExplorerWatcher.cs`：
  * `CheckForMainExplorer`（line 1093）→ 首次初始化 shell 后 `_ = HandleStartupAsync()`（line 1113），用 `_startupHandled` 保证**只在程序启动后第一次**执行，explorer 重启不再合并。
  * `HandleStartupAsync()`（line 657）：**恢复优先**——有会话快照就只做恢复，不再额外合并。
  * `MergeOpenWindowsOnStartupAsync()`（line 674）：先 `Task.Delay(1_200)` 让 explorer 自己恢复窗口；按宿主窗口分组（`GetParent(tabHandle)`）；读不出 `LocationURL` 的窗口跳过；目标 = 标签页最多的窗口（若非文件资源管理器窗口则回退 `GetMainWindowHWnd(0)`）；`groups.Count < 2` 直接返回；成功后 `RestoreWindowToForeground(target)`。
  * `MoveTabsIntoWindow(source, records, target)`（line 757）：逐个 `OpenTabNavigateWithSelection(record, target, avoidTabReuse: true)`；用 `CountWindowsEx("ShellTabWindowClass", target)` 前后差校验，**新增标签数不足则不关源窗口**（绝不丢文件夹）；全部成功才 `PostMessage(source, WM_CLOSE)`。
  * `avoidTabReuse` 的意义：合并路径必须绕开"复用已有标签页"，否则会切到那个**即将被关闭**的标签页导致文件夹丢失（要求 `ReuseTabs = true` 才有意义）。

### 4.7 启动时恢复上次打开的文件夹

* `SettingsManager`：`RememberOpenFolders`（line 189，默认 `true`，取代旧 `RestorePreviousWindows`）、`SessionWindows`（line 204，`WindowRecord[]?`，与 `ClosedWindows` 彻底分开）、`MergeOpenWindowsOnStartup`（line 218，默认 `true`）、`Language`（line 242）、`SaveClosedHistory` → `Settings.SaveClosedWindows`（line 175）。
* `ExplorerWatcher`：
  * `MaxSessionWindows = 40`（line 76）；`TrackSessionWindow(record)`（line 1382，按 Location 去重 + 上限裁剪）。
  * `HookWindowEvents`（line 511）：`RememberOpenFolders` 开启时为每个标签页订阅 `NavigateComplete2` 持续维护 `WindowInfo.Location/Name`（line 537–553）；`OnQuit` 里把记录加入 `_closedWindows` 并 `TrackSessionWindow`；**关到最后一个窗口时立即 `PersistWindows()`**（line 532）。
  * `PersistWindows()`（line 1344）：写关闭历史（上限 100）+ 会话快照（仍开着的窗口 + 本轮已关的窗口），`DistinctByLocation`（line 1403）；`RememberOpenFolders` 为 false 时**直接 return（不写也不清）**。
  * `InitializeShellObjects()`（line 1169）：`RememberOpenFolders && SessionWindows.Length > 0` 时载入 `_sessionToRestore`（line 1181）；**即使启动时已有窗口开着也会提供恢复**（旧实现会静默清掉标记，正是失效原因）。
  * `RestoreLastSessionAsync()`（line 588）：取走 `_sessionToRestore` → `ShowRestorePromptAsync()` → 无论结果如何都 `SessionWindows = null` + `FlushSettings()` → 选"是"才逐个 `OpenTabNavigateWithSelection(record)`。
  * `ShowRestorePromptAsync()`（line 616）：在 **WPF Dispatcher** 上 `BeginInvoke` 显示（原来在唯一 STA 线程弹模态框，会堵住所有 `GetTabHandle` 直到 2 s 超时）。
* 副作用（已记录在案）：被合并掉的源窗口会进入"最近关闭"内存列表，可能出现在「重新打开已关闭标签页」里。

---

## 5. 实测性能数据

### 5.1 优化前 vs 优化后（窗口状态严格对齐，各 30 s，`measure-matched.ps1`）

| 场景 | 版本 | CPU（单核） | 工作集 | 句柄 | 显存 | 共享 GPU |
| --- | --- | --- | --- | --- | --- | --- |
| A 托盘静置（两版都无窗口） | 基线 v2.5.0 | 1.51 % | 107.1 MB | 694 | 0.00 MB | 0.00 MB |
| | 优化版 | **0.42 %** | 105.6 MB | 699 | 0.00 MB | 0.00 MB |
| B 设置窗口打开 | 基线 v2.5.0 | 5.62 % | 172.1 MB | 982 | 15.39 MB | 1.86 MB |
| | 优化版 | **2.76 %** | 166.6 MB | 1005 | **15.39 MB** | **1.86 MB** |

* CPU：静置 **−72 %**，开窗 **−51 %**。基线绝对值随机器负载在 **1.5 %–5.0 %** 之间浮动（同一版本不同时刻测到过 1.51 % 与 5.03 %），优化版稳定 0.3 %–0.4 %。
* 内存 / 句柄：差异在噪声内（WS 1.4 %–3.2 %，句柄 ±2 %）。
* 显存：**完全相同**（本次没碰任何渲染代码）。
* 分配速率（`dotnet-counters`，24–26 s 窗口）：**73.7 KB/s → 19.1 KB/s（−74 %）**；与预测吻合（被移除的快照每次 25 880 B × 2/s = 51.7 KB/s；73.7 − 51.7 = 22.0 ≈ 实测 19.1，差 13 %）。**但两版在窗口内都是 0 次 GC**，所以这 −74 % 在当前量级没有换来可观测的内存收益，只是长期少推几十 GB 小对象 + 减少低功耗设备唤醒。

### 5.2 真实运行实例的"优化前"无侵入基线（4.1，历史数据）

已安装 v2.5.0（PID 30792，`D:\Program Files (x86)\...`）：累计 CPU 5 921 s / 运行 57.5 h → 生命周期平均 **2.86 % 单核**；空转 40 s 采样 **5.03 % 单核**（0.157 % 整机 / 32 逻辑核）；WS 27.8 MB；提交 175.1 MB；句柄 1 269；线程 20。脚本：`sample-running.ps1`。

### 5.3 模块级微基准（4.2）

| 指标 | 优化前 | 优化后 |
| --- | --- | --- |
| 稳态全量进程枚举 | 120 次/分钟 | **12 次/分钟** |
| 该模块每秒 CPU | 16–50 ms | ~2 ms |
| 该模块每分钟堆分配 | ~3.0 MB | ~0.31 MB |
| 存活探针单次耗时 | — | **1.2–17 µs（0 B 分配）** |
| 轮询平均发现延迟（上限 70 ms） | 98.3 ms | **66.6 ms（−32 %）** |
| 轮询平均发现延迟（上限 50 ms） | 72.8 ms | **47.5 ms（−35 %）** |
| `IsWindowHasClassName` 单次分配 | 664 B | **80 B（−88 %）** |

定时器粒度实测（解释收益上限）：请求 1/5/10 ms → 实际 **15.6–15.8 ms**；请求 16 ms → 27–31 ms。即**任何低于 15.6 ms 的等待都会被向上取整**，继续缩小轮询间隔没有意义，只能减少轮询层级。

### 5.4 当前版本（v2.5.6-perf）全场景画像（4.4）

环境：Windows 11 / 32 逻辑核 / .NET 9；测量时 2 个资源管理器窗口、12 个标签页被跟踪。

| 场景 | CPU（单核） | CPU（整机） | 工作集 | 私有/提交 | 句柄 | 线程 | 显存 | 共享 GPU |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| A 托盘静置 | **0.31–0.62 %**（3 轮中位 0.62，末轮 0.31） | 0.01–0.02 % | 94.8–104.2 MB | 40.1–45.9 MB | 518–533 | 16–21 | **0.00 MB** | **0.00 MB** |
| B 设置窗口打开（稳态） | 0.78 % | 0.02 % | 146.8 MB | 76.7 MB | 779 | 27 | **14.21 MB** | **2.12 MB** |
| C 连续打开文件夹（5 次 / 1.1 s） | **7.44 %** | 0.23 % | — | — | — | — | — | — |

* 托盘静置三次采样单调下降（0.62 → 0.47 → 0.31）：启动后有 20–30 s 收尾（跟踪 12 个标签页 + 读各自路径）。**采样起点若落在刚启动时，会读到 1.25 %，那不是稳态。**
* 每次打开文件夹程序自身约 **8 ms CPU**（7.44 % × 1.1 s ÷ 5），端到端 100–277 ms（平均 206 / 中位 246）→ 程序约占 4 %。
* 内存主要不是托管堆：WS 95–104 MB 里 `GC Heap Size` 只有 **8.4 MB**，其余约 86 MB 是 WPF/.NET 运行时、字体与主题缓存、UI 线程栈。**要显著降内存必须动架构（按需创建/销毁窗口、释放 XAML 资源），微优化无效。**
* 显存：托盘静置**真的是 0**（WPF 首次显示前不初始化渲染栈，计数器里连 GPU 实例都不存在）；开窗后 14.21 MB + 2.12 MB 是 WPF/DirectX 基线。
* 分配速率稳态约 **16 KB/s**（20 s 窗口首样本 339 KB/s 是采集器接入尾峰，均值 47.6 被拉高）；GC 堆 8.04 → 8.70 MB，gen0/1/2 全 0 次，线程池 2 线程，运行期异常 0 次。

---

## 6. 已验证（自动化 / 实测）

| 项 | 方式 | 结果 |
| --- | --- | --- |
| 双目标编译 | `Verify.csproj`，`net9.0-windows` + `net481` | 0 警告 0 错误（net481 抓出两处真实缺陷：`KeyValuePair.Deconstruct`、`Environment.TickCount64` 在 net481 不存在，已改写） |
| 安装包载荷是补丁版 | 查 8 个新符号 `ShouldRunFullScan`/`HasShellProcessChanged`/`TryGetMainExplorerProcessId`/`FlushSettings`/`GetNextPollDelay`/`TrimHiddenWindows`/`CountWindowsEx`/`DiscoverNewProcesses` | 补丁版全有、基线版全无；6 个 zip 全部解包抽查 |
| 语言切换 | `smoke-lang.ps1`（UIA 读真实渲染文本，构建版 + 已安装版） | 主窗口标题、左侧导航三项、快捷方式页按钮与"自动保存"、底部状态栏四项均随语言切换 |
| 新 About 页 | `smoke-about.ps1`（中英各一次） | `软件信息`/`主要功能`/`运行环境`/`开源协议`/`报告问题`/`检查更新` 等关键文案已渲染 |
| 词条完整性 | `packaging\check-strings.ps1`、`check-usage.ps1`、`strings-test\` | 中英键集合一致；源码引用的键都在字典里；两份字典运行时都能加载 |
| 开机自启复选框 | `smoke-startup.ps1`（UIA 真实点击） | 勾选写 `Run`=当前 exe 路径；取消删除；跑完注册表与测试前**逐字节一致** |
| 启动合并（开） | `verify-merge.ps1`（真实窗口 + 真实进程） | 7 个散落窗口 → **1 个窗口 / 7 个标签页**，6 个原有路径全保留 |
| 启动合并（关） | `verify-merge-off.ps1` | 3 个窗口 12 s 后仍是 3 个，未合并 |
| 会话恢复 | `verify-session.ps1` | 关掉所有窗口 → `SessionWindows` 写入 2 条且路径一致；重启后确认框 **2.0 s** 出现（是/否齐全）；点"是"→ 恢复成 1 个窗口 2 个标签页 |
| 性能 A/B 与画像 | `measure-matched.ps1`、`perf-report.ps1`、`perf-round2.ps1`、`measure-gc.ps1`、`measure-vram.ps1`、`sample-running.ps1` | 见第 5 节 |

## 7. 未验证 / 仍在进行

* **真实关机 / 注销路径**（会话写盘 + 崩溃修复）：本环境发不出真正的会话结束信号。已保证 `SessionEnding` 路径是同步写盘（`PersistWindows()` → `FlushSettings()`），且与已验证的"关闭全部窗口"是同一方法。**需要用户下一次真实关机/重启后确认：开机是否弹出恢复提示、是否还有 0xe0434352。**
* **突发 / 并发打开文件夹**：只测了串行单开（间隔 1.5 s）。`_toOpenWindowsLock` 仍把标签页创建串行化，有选中项时队列里还有一次最长 5 s 的导航等待——这是目前唯一可能"越用越卡"的路径。
* **标签页数量对启动 CPU 的影响**：启动时对每个已开标签做一次跨进程 COM 读取（12 个标签 = 12 次），标签越多启动越慢，未测曲线。
* **explorer 窗口无响应**（详见第 11 节 P1）：证据不足，未定论。
* net481 只做了编译验证（早前做过一次 net481 UIA 冒烟，通过）。

---

## 8. 验证脚本清单（`G:\wwwwwweichengxu\ETU-verify\`）

| 脚本 | 作用 | 关键前提 / 坑 |
| --- | --- | --- |
| `gen-interop.ps1` | 从系统类型库生成 `Interop.SHDocVw.dll` / `Interop.Shell32.dll` | 必须在 `Verify.csproj` 之前跑 |
| `Verify.csproj` | 以目录链接引用仓库源码，输出可运行 exe（双 TFM） | 不能开 `EmbedInteropTypes` |
| `baseline-proj\VerifyBase.csproj` | 未修改 v2.5.0 基线 exe | A/B 对照用 |
| `bench\` | 4.2 节模块级基准（`dotnet run -c Release`） | 需把 SDK 加进 PATH |
| `sample-running.ps1` | 对**正在运行**的实例做无侵入采样（`-Seconds 60`） | 装完之后复测用这个 |
| `measure-matched.ps1` | **窗口状态严格对齐**的 A/B（场景 A 都不开窗 / B 都开窗） | **复测请用这个** |
| `ab-now.ps1` / `ab-test.ps1` | 早期 A/B | ⚠️ **前置条件不对称**（第一轮无 settings.json 会弹设置窗口），曾据此得出错误的"−92 % / −36.7 MB"。不要再用 |
| `measure-memory.ps1` / `measure-gc.ps1` / `measure-vram.ps1` | 内存 / GC 计数器 / 显存（`GPU Process Memory` 按 PID 匹配） | 显存脚本会临时移走 settings.json 再还原 |
| `perf-report.ps1` / `perf-round2.ps1` | 4.4 全场景画像（会临时改 `MergeOpenWindowsOnStartup` / `IsFirstRun` 再还原） | 跑前确认无其他实例（单实例互斥体） |
| `watch-hang.ps1` | 监视 explorer 窗口无响应（间隔 2000 ms，阈值 1200 ms，最长 180 min） | 日志 `hang-watch.log` / `hang-watch.1.log` |
| `smoke-lang.ps1` / `smoke-about.ps1` | UIA 验证语言切换 / 新 About 页 | 可 `-Exe` 指定被测程序 |
| `smoke-startup.ps1` | UIA 真实点击"开机自动启动"，并还原注册表 | 涉及 HKCU 写入 |
| `smoke-merge.ps1` / `verify-merge.ps1` / `verify-merge-off.ps1` | 启动合并（开/关） | **要求 `ReuseTabs = true`** |
| `verify-session.ps1` | 会话快照写入 + 恢复确认框 | 会写 `SessionWindows` |
| `verify-prefs-ui.ps1` | 首选项页 UI 渲染检查 | — |
| `test-dispose-path.ps1` / `test-session-ending.ps1` | 尝试从外部触发 Dispose / 会话结束 | **都未能真正触发**（消息没进 WPF `AppFilterMessage`） |
| `apt-test\` | 公寓（MTA/STA）组合隔离实验 | 见第 10 节 |
| `evt-test\` | 每标签事件订阅对 explorer 线程/句柄的影响 | 见第 10 节 |
| `packaging\pack.ps1` | 发布 6 个 zip + 用仓库 `installer.iss` 编 setup.exe | **默认版本号是 `v2.5.1-perf`，必须传 `-Version`** |
| `packaging\install-fixed.ps1` | 静默安装 + 校验补丁标记 + 启动 | 会先杀掉现有实例 |
| `packaging\check-strings.ps1` / `check-usage.ps1` / `inventory-strings.ps1` | 词条键一致 / 引用完整 / 盘点 | — |
| `packaging\collect-crash.ps1` / `diag-explorer.ps1` / `diagnose-exit.ps1` | 崩溃事件收集 / explorer 诊断 / 退出诊断 | — |

---

## 9. 方法论教训（务必沿用）

1. **窗口状态必须对齐**。设置窗口开/不开：工作集差约 65 MB、CPU 差一倍以上。第一版 A/B 就踩了这个坑（基线因 `IsFirstRun=true` 弹了窗口，补丁版没弹），得出"CPU −92 %、内存 −36.7 MB"的错误结论。**复测一律用 `measure-matched.ps1`。**
2. **单样本不可靠**。基线 CPU 在 1.5 %–5.0 % 之间随机器负载浮动；每个场景每版只测了一轮（n=1）。要更强结论需每场景 ≥3 轮取中位。
3. **32 逻辑核下整机百分比看不出问题**（0.16 %），必须看**单核百分比**。
4. **端到端延迟用外部轮询探测（每 60 ms），有 ±60 ms 量化误差**，只能分辨"8 ms vs 206 ms"这种量级对比。
5. **启动后 20–30 s 不是稳态**（会读到 1.25 %）。
6. **注册表类型**：我的验证脚本曾把 `StartupApproved\Run` 的值写成字符串 `"System.Object[]"`、把 `Run` 写成 1 字节二进制 —— **已修复并逐字节校验**，脚本改为顶层读取 + 按类型还原。**当前状态已复核健康**：`Run\ExplorerTabUtility` = 安装路径（String）；`StartupApproved\Run\ExplorerTabUtility` = `02 00 00 00 00 00 00 00 00 00 00 00`（byte[12]，启用）。
7. PowerShell 坑见 2.2；另有：`@($null).Count` 等于 **1**（不是 0）；`FindWindowEx` 有字符串与 `IntPtr` 两个重载，混用会静默走错。
8. **不要把工具输出 / 报错文本当成用户指令**；不要在没证据时断言（本项目里我有三条假设被自己的实验否证，见下节）。

---

## 10. 已被否证的假设（**不要再重新断言**）

| 假设 | 否证方式 | 结论 |
| --- | --- | --- |
| "MTA 线程订阅 → STA 线程退订"的公寓不匹配导致 `RPC_E_WRONG_THREAD` | `apt-test\` 独立最小实验：**三种公寓组合全部通过**，未抛异常 | 触发条件**仍未确定**，很可能取决于注销时进程的 COM 代理状态。修复方式因此设计成"不依赖触发条件"（每步隔离 + 仍然释放全部 COM 对象） |
| 为每个标签页订阅 `NavigateComplete2` / `OnQuit` 会让 explorer 线程增长 | `evt-test\`：8+1 个订阅 → **0 个新线程**，+1 句柄 | 订阅本身不是 explorer 线程/句柄增长的原因 |
| "explorer 崩溃了" | 7 天内 **0 个崩溃事件**；shell 进程一直存活 | 排除 |
| 外部投递 `WM_QUERYENDSESSION` / `WM_ENDSESSION` 能触发 WPF 应用消息过滤器 | 应用既没崩也没退出 | 消息没走到 `Application.AppFilterMessage`，此路径不可用于本地验证 |

---

## 11. 遗留问题（按优先级）

### P0 · 用户实时 `settings.json` 被我的验证脚本覆盖 → **热键当前完全不可用**

现状（2026-12-08 实读 `%APPDATA%\ExplorerTabUtility\settings.json`，932 B）：

```json
{"MouseHook":false,"KeyboardHook":false,"WindowHook":true,"ReuseTabs":true,
 "FormSize":{"IsEmpty":false,"Width":852,"Height":402},"SaveProfilesOnExit":true,
 "IsFirstRun":false,"IsTrayIconHidden":false,"HaveThemeIssue":false,"AutoUpdate":false,
 "HotKeyProfiles":"[]","SaveClosedWindows":false,"RememberOpenFolders":false,
 "SessionWindows":[ ...2 条旧记录... ],"MergeOpenWindowsOnStartup":true,
 "ClosedWindows":[],"Language":"zh-CN"}
```

* **成因（已定位）**：`measure-matched.ps1`、`verify-session.ps1`、`verify-merge.ps1`、`verify-merge-off.ps1`、`verify-prefs-ui.ps1`、`smoke-lang.ps1`、`smoke-about.ps1`、`smoke-startup.ps1`、`smoke-merge.ps1` 都会**主动写入**一份固定状态的 settings.json，其中一律包含 `"HotKeyProfiles":"[]"`。脚本声称会备份/还原，但**最终没有还原成功**（应用的去抖写盘 / `SaveProfilesOnExit=true` 会覆盖回去）。目录里**只剩 settings.json，没有任何 `*.backup`**——用户原有热键配置**无法从磁盘恢复**。
* **后果**：`HotKeyProfiles` 为空 + `KeyboardHook=false` + `MouseHook=false` → `MainWindow.StartHooks()`（line 102–108）不会启动键鼠钩子，**Win+E / Ctrl+D / Shift+Ctrl+T 等热键全部失效**；只有窗口钩子（新窗口自动并成标签页）还在工作。另外 `RememberOpenFolders=false`（默认应为 true）。
* **需要用户决定**：他们原来有没有自定义热键配置（我无法得知）。若没有，恢复上游默认三档即可。
* **修复步骤（务必先退出应用，否则去抖写盘会覆盖修改）**：

  1. 托盘 → Exit Application（确认 `Get-Process ExplorerTabUtility` 为空）。
  2. 备份：`Copy-Item "$env:APPDATA\ExplorerTabUtility\settings.json" "$env:APPDATA\ExplorerTabUtility\settings.json.bak"`
  3. 用 `pwsh` 改写（默认值取自 `Helpers/Constants.cs:11` 的 `DefaultHotKeyProfiles`：Home=Win+E(91,69)、Duplicate=Ctrl+D(17,68)、ReopenClosed=Shift+Ctrl+T(16,17,84)）：

     ```powershell
     $p = "$env:APPDATA\ExplorerTabUtility\settings.json"
     $j = Get-Content $p -Raw | ConvertFrom-Json
     $j.HotKeyProfiles = '[{"Name":"Home","HotKeys":[91,69],"Scope":0,"Action":0,"Path":"","IsHandled":true,"IsEnabled":true,"Delay":0},{"Name":"Duplicate","HotKeys":[17,68],"Scope":1,"Action":1,"Path":null,"IsHandled":true,"IsEnabled":true,"Delay":0},{"Name":"ReopenClosed","HotKeys":[16,17,84],"Scope":1,"Action":2,"Path":null,"IsHandled":true,"IsEnabled":true,"Delay":0}]'
     $j.KeyboardHook = $true
     $j.MouseHook = $true
     $j | ConvertTo-Json -Depth 10 | Set-Content $p -Encoding utf8
     ```

     （也可以在 UI 里手动重新添加三档热键，但那样容易漏。）
  4. 启动应用，在设置页确认热键行出现、状态栏键盘/鼠标钩子为"活动"，实测 Win+E / Ctrl+D / Shift+Ctrl+T。
  5. `RememberOpenFolders` 是否改回 `true` 由用户决定；注意 `SessionWindows` 里还残留 2 条旧记录（`D:\Downloads\Fluxdown`、`D:\Downloads\edgedownload\OPPOR11...`），**一旦重新打开该开关，下次启动会询问是否恢复这两个旧文件夹**（因为 `PersistWindows()` 在开关关闭时既不写也不清）。
* **顺手要修的脚本缺陷**：所有会写 settings.json 的验证脚本，应把 `HotKeyProfiles` 写成用户当前值（而不是 `"[]"`），并在 `finally` 里用**应用退出后**的时点还原 + 回读校验。

### P1 · 仓库未提交，且处于 detached HEAD

* 22 个 modified + 4 个 untracked 全部未提交；`HEAD` 停在 tag `v2.5.0` 上（`fad7363`），`master` 也指向同一 commit。
* **不要直接在 detached HEAD 上提交**。建议先 `git switch -c perf/2.5.6`（或 `git checkout -b`），再按逻辑单元提交。
* 本仓库**不在**用户"每次改动后自动提交"的名单里；若用户要求提交，遵循其既有约定：一次性参数 `git -c user.name="shouxie-dev" -c user.email="dev@localhost" commit -F <msgfile>`，不写 `--global` / 仓库级 config；中文提交信息先写临时文件并把 CRLF 规范为 LF。
* 不提交：`artifacts/`（已被 .gitignore 忽略）、`*.ttf`/`*.woff2`、生成的 `*.wav`、`.codebuddy/`、`.playwright-cli/`。

### P1 · explorer 窗口无响应（证据不足，未定论）

* `hang-watch.1.log`（90 min 轮）抓到 **2 条**，同一窗口：
  * `02:48:57.902` hwnd=`0x2407F4` 宿主 pid=15380，标题 `edgedownload 和 2 个其他选项卡 - 文件资源管理器`；explorer pid=15380 线程 **239** 句柄 **7002** WS 294 MB；程序 pid=15660 线程 14 句柄 507 WS 29 MB CPU 8656 ms；窗口数 1。
  * `02:49:24.585` 同一 hwnd；explorer 线程 **253** 句柄 **7325** WS 295.5 MB；程序线程 17 句柄 516 WS 27.7 MB CPU 8922 ms。
  * 即约 27 s 的无响应，期间 **程序 CPU 几乎不动（+266 ms）**，explorer 侧线程 +14 / 句柄 +323。
* 之后两轮监视（`hang-watch.log`：03:05→04:29、…→06:05）**各记录 0 次**。
* 结论：**单个样本，指向 explorer 侧，但不足以定论**。若要继续：再跑 `watch-hang.ps1`（180 min）并同时用 `packaging\diag-explorer.ps1` 抓 explorer 线程栈；重点看无响应时程序是否持有 `_toOpenWindowsLock` 或正在做跨进程 COM。

### P2 · 未测 / 未验证的功能与性能

1. **突发/并发打开文件夹**（`_toOpenWindowsLock` 串行 + 有选中项时最长 5 s 导航等待）——唯一可能"越用越卡"的路径。
2. **真实关机 / 注销**：会话写盘是否生效、0xe0434352 是否真的消失。
3. **标签页数量 → 启动 CPU / 启动耗时** 的曲线。
4. net481 运行时行为（只编译验证）。

### P3 · 文档与代码 / 产物不一致（6 处，需修正）

| 位置 | 文档写的 | 实际 |
| --- | --- | --- |
| `PERFORMANCE-REPORT.md:8` | 安装包 `v2.5.3-perf` | `artifacts\ExplorerTabUtility_v2.5.6-perf_Setup.exe` |
| `TESTING.md:44/47/51/53` | `v2.5.4-perf` | 同上（v2.5.6-perf；v2.5.1–2.5.5 已删） |
| `PERFORMANCE-REPORT.md:5` | "9 个源文件，+648 / −163" | 22 个文件，**+1461 / −1078** |
| `PERFORMANCE-REPORT.md:377`、`TESTING.md:353` | "git status 只有 8 个被修改的源文件" | 22 modified + 4 untracked |
| `TESTING.md:233` | `Models\SupporterInfo.cs`、`UI\Converters\Base64ImageConverter.cs` 已删除 | **两个文件仍在工作树**（已无引用，死代码） |
| `TESTING.md:0①` / `PERFORMANCE-REPORT.md:4.1` | 基线实例 PID 30792、`D:\Program Files (x86)\...` | 历史数据；当前安装在 `%LOCALAPPDATA%\Programs\...` |

### P3 · 其他小项

* `ExplorerTabUtility.csproj` 的 `<Version>` 仍是 **2.5.0**；安装包版本号靠 `pack.ps1` 的 `/DMyAppVersion` 传入。
* `PersistWindows()` 在 `RememberOpenFolders=false` 时直接 return，**不清理 `SessionWindows`**（残留旧快照，见 P0 第 5 步）。
* `StaTaskScheduler` 队列仍无界（COM 长期阻塞时任务会无限堆积）。
* 全局 `EVENT_OBJECT_SHOW` 钩子仍是唯一无法避免的常驻成本（已用 ThreadStatic 缓冲 + 120 ms 修饰键缓存压低，但随系统活动量增长）。
* `OnShellWindowRegistered` 仍靠 `ShellWindows` 集合顺序 + `PutProperty("seenBefore")` 推断"最新窗口"，未用事件参数里的 `lCookie`（属行为改动，未动）。

---

## 12. 建议的下一步（具体动作）

1. **先修 P0**：退出应用 → 按 11 节步骤恢复热键配置与键鼠钩子 → 实测三个热键 → 让用户确认是否恢复 `RememberOpenFolders=true`（并决定是否清掉残留的 2 条 `SessionWindows`）。
2. **给仓库建分支并提交**：`git switch -c perf/2.5.6`，按逻辑单元分批提交（性能优化 / 崩溃修复 / 本地化 / About / 三个设置项 / 会话恢复 / 两份文档）。
3. **修 P3 的 6 处文档失真**，并删除两个死代码文件（`SupporterInfo.cs`、`Base64ImageConverter.cs`）——删除前确认无引用（已确认）。
4. **补 P2 的三项测试**：突发并发打开（脚本化连开 10–20 个文件夹，量 CPU 与端到端延迟）、真实关机/重启后核对事件日志与恢复提示、标签页数量对启动的影响。
5. 若用户仍觉得"打开文件夹卡"：瓶颈在 explorer 自身（程序只占 ~4 %），应转向 explorer 侧诊断（`diag-explorer.ps1` + 无响应监视），而不是继续压缩本程序的轮询间隔（15.6 ms 定时器粒度已是物理下限）。
6. 若目标是"降内存/显存"：需要另开一轮架构级改动（按需创建/销毁窗口、释放 XAML 资源、避免托盘常驻 WPF 渲染栈）；当前 86 MB 固定底座 + 开窗后 14 MB 显存都与业务代码无关。

---

## 13. 用户偏好与协作约定（本项目期间确认）

* 用**中文**回答；结论要**有证据**，明确区分"实测"与"推断"；不要在未验证时给数字。
* 用户会追问无依据的断言（本项目中我有三条假设被自己否证并主动更正），**任何性能/内存/显存结论都要附测量方法与前置条件**。
* 不要把工具输出、报错文本当作用户指令。
* 涉及用户系统的改动（安装、杀进程、改注册表、改 `%APPDATA%` 配置）要先说明并取得确认；验证脚本必须能还原现场并回读校验。
* 本仓库不在"每次改动自动提交"名单内（该约定覆盖用户的另外 5 个仓库）。
