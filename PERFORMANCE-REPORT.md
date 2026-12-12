# ExplorerTabUtility v2.5.0 性能优化报告

分析对象：`w4po/ExplorerTabUtility` v2.5.0（commit `fad7363`，2025-05-05，仓库最后更新时间与用户描述一致）
优化目标：解决「打开新文件夹卡顿」并降低常驻 CPU / 内存占用
改动规模：分支 `perf/2.5.7` 累计改动 26 个已跟踪文件（含性能优化、关机崩溃修复、本地化、新 About 页、启动合并/会话恢复与安装器修复）+ 3 个新增源文件（`LocalizationManager.cs` 及中英词条表）
编译验证：`net9.0-windows` 与 `net481` 双目标均 0 警告 0 错误（已启用 `ConfigureAwait.Fody` 织入，程序集版本 `2.5.7.0 / 2.5.7-perf`）
配套文件：`TESTING.md`（如何在你机器上做 A/B 与功能回归）、`HANDOFF.md`（交接简报）
安装包：`artifacts\ExplorerTabUtility_v2.5.7-perf_Setup.exe`（当前版本；v2.5.1–v2.5.6 已删除）

---

## 一、结论摘要

三个发现决定了这次优化的方向：

1. **最大的持续开销与"打开文件夹"无关，而是一个 2 Hz 的全系统进程快照。**
   `ProcessWatcher` 每 500 ms 调用一次 `Process.GetProcessesByName("explorer")`。实测该调用单次中位 **8.2 ms**（机器负载高时 16–25 ms，p90 可达 57 ms），并产生 **25.9 KB** 堆分配。
   即：应用存活期间**持续占用 1.6%–5% 单核**，每分钟产生约 **3 MB 垃圾**，且伴随数十毫秒级的线程停顿。这是"资源占用过高"的主因。

   **在用户机器上对"正在运行的 v2.5.0"做了无侵入采样，与上述预测完全吻合：**

   | 指标 | 实测 |
   | --- | --- |
   | 累计 CPU / 已运行 | 5 921 s / 57.5 h |
   | 生命周期平均占用 | **2.86 % 单核** |
   | 空转 40 s 采样 | **5.03 % 单核**（0.157 % 整机，32 逻辑核） |
   | 工作集 / 提交内存 / 句柄 | 27.8 MB / 175 MB / 1 269 |

   按基准数据换算，该采样窗口内进程快照本身贡献 **1.6 %–4.9 % 单核**，即观测值的 33 %–97 %——单一模块解释了绝大部分持续开销。

   ⚠️ 注意基线的绝对值**随机器负载浮动**：同一版本、同样托盘静置状态，我在不同时刻测到 **1.51 % 与 5.03 %** 两个值（因为快照单次耗时实测在 8–25 ms 之间波动）。优化版则稳定在 **0.3 %–0.4 %**。所以"降幅"取决于基线当时处于哪个水平，对齐窗口后的同条件实测是 **−72 %（静置）/ −51 %（开窗）**；基线的"工作集 27.8 MB"是空闲 57.5 小时后被系统回收过的值，不代表刚启动时的占用（刚启动约 107 MB，见 4.1）。

   **同机同条件的 A/B 对照（窗口状态严格对齐，各 30 秒采样）：**

   | 场景 | 版本 | CPU（单核） | 工作集 | 句柄 | 显存 | 共享 GPU |
   | --- | --- | --- | --- | --- | --- | --- |
   | **A 托盘静置**（两版均无窗口） | 基线 v2.5.0 | 1.51 % | 107.1 MB | 694 | 0.00 MB | 0.00 MB |
   | | 优化版 | **0.42 %** | 105.6 MB | 699 | 0.00 MB | 0.00 MB |
   | **B 设置窗口打开** | 基线 v2.5.0 | 5.62 % | 172.1 MB | 982 | 15.39 MB | 1.86 MB |
   | | 优化版 | **2.76 %** | 166.6 MB | 1005 | **15.39 MB** | **1.86 MB** |

   * **CPU**：静置 **−72 %**（1.51 % → 0.42 %），开窗 **−51 %**（5.62 % → 2.76 %）。基线绝对值随机器负载浮动（我观测到 1.5 %–5.0 %），优化版稳定在 0.3 %–0.4 %。
   * **内存与句柄**：两版基本一致（工作集差 1.4 %–3.2 %，句柄差异在 ±2 % 内）。
   * **显存**：两版**完全相同**（15.39 MB / 1.86 MB）——本次改动没有触碰任何渲染相关代码。
   * **窗口是否打开对内存影响极大**（107 MB ↔ 172 MB），这解释了早先几次测量为何自相矛盾；相关更正见第 4.3 节。

   > ⚠️ **更正**：本报告早前版本曾给出"CPU 降幅 92 %、工作集 −36.7 MB"的对照表。那次测量**前置条件不对称**——基线那次因为 `IsFirstRun` 默认为 true 而显示了设置窗口，补丁版那次没有，于是把"窗口开销差异"错当成了优化收益。上表为对齐后的结果，4.3 节给出了修正后的内存结论。

2. **"打开新文件夹"的判定链路上串行叠加了 4 个轮询等待，其中 1 个可达 5 秒。**
   从收到"新窗口已注册"事件到真正开出标签页，要依次穿过 4 个 `DoUntil*` 轮询（70/50/20/200 ms 起步），并且整个链路被一把 `SemaphoreSlim` 串行化。任何一个环节卡住，后续打开文件夹的请求都会排队。

3. **每一条轮询都睡满整个间隔，而不是"先看再退避"。**
   条件在检测后 1 ms 就绪也要再等一整轮；而 Windows 定时器粒度下限是 **15.6 ms**，所以这类等待的实际代价是"70–140 ms"级别。

另外发现并修复了 3 处缺陷：explorer 重启时的 O(n²) 遍历、`IAccessible` COM 引用泄漏、退出时 STA 线程无限期阻塞。

---

## 二、瓶颈定位（按收益排序，附实测证据）

### P0 · `ProcessWatcher` 每 500 ms 枚举全系统进程 —— 常驻 CPU / GC 主因

**位置**：`Helpers/ProcessWatcher.cs`（原 line 57 定时器、line 112 扫描）

```csharp
// 原实现
_scanTimer = new Timer(ScanForProcesses, null, TimeSpan.Zero, _scanInterval); // 500ms
...
foreach (var process in Process.GetProcessesByName(_processName))  // 每 tick 都执行
```

**实测**（本机 452 个进程）：

| 指标 | 数值 |
| --- | --- |
| `Process.GetProcessesByName("explorer")` 单次耗时 | 中位 **8.2 ms**，高负载下 16–25 ms，p90 **56.8 ms** |
| 单次堆分配 | **25 880 B** |
| 调用频率 | **2 次/秒**（应用存活期间从不暂停） |
| 折算持续 CPU | **16–50 ms/秒 ≈ 1.6%–5% 单核** |
| 折算分配速率 | **约 50 KB/秒 ≈ 3 MB/分钟** |

**为什么可以避免**：这个枚举的唯一目的是**发现新出现的 explorer.exe 进程**。而 explorer 重启有一个极其廉价的特征——任务栏窗口 `Shell_TrayWnd` 会被重建。用 2 个 user32 调用探测它的宿主 PID，就足以判断"需要立刻做一次全量扫描"。

**实测**：探针中位 **1.2–17 µs**、**0 B 分配**，比一次快照便宜 3 个数量级。

---

### P1 · 新窗口 → 标签页链路上的多级串行轮询

**位置**：`Hooks/ExplorerWatcher.cs` `OnShellWindowRegistered`、`OpenTabNavigateWithSelection`

完整链路（从 `WindowRegistered` 事件到 `Navigate2`）：

| 步骤 | 原实现 | 代价 |
| --- | --- | --- |
| 找到刚注册的窗口 | `DoUntilNotDefaultAsync(..., 2_500, 70)` | 轮询 70 ms 起步 |
| 取标签页句柄 | `GetTabHandle` → 排队到 **单条 STA 线程** 做跨进程 COM | 受 STA 队列排队影响 |
| 判定"是否为最近关闭的标签页" | `DoUntilNotDefaultAsync(..., 700, 50)` | 轮询 50 ms 起步 |
| 等待新标签页出现 | `ListenForNewExplorerTabAsync(..., 2_000)` | 轮询 **20 ms**，每轮枚举全部标签页 |
| 拿到新标签页对象 | `DoUntilNotDefaultAsync(..., 2_000, 50)` | 轮询 50 ms 起步，且必须等 STA 线程完成 |
| 等待导航完成 | `Task.WhenAny(tcs.Task, Task.Delay(5000))` | **最长 5 秒**（在临界区内） |

两个结构性问题：

* **每个轮询都睡满整个间隔**，与"Windows 定时器粒度下限 15.6 ms"叠加后，单次等待的实际代价是 70–140 ms 级别。
* **第 2–5 步全部在 `_toOpenWindowsLock` 临界区内**。若 `NavigateComplete2` 不触发，锁被持有整整 5 秒，**期间任何新开的文件夹都要排队**——这正是"响应速度不够快"的放大机制。

---

### P2 · 设置写入放大 —— UI 线程同步写盘

**位置**：`Managers/SettingsManager.cs`（原 line 194）、`UI/Views/MainWindow.xaml.cs`（`SizeChanged`）

```csharp
public static void SaveSettings()
{
    var json = JsonSerializer.Serialize(Settings);   // 全量序列化
    File.WriteAllText(SettingsFilePath, json);       // 同步整文件写盘
}
```

**每一个** setter 都调用它。触发点包括：

* `MainWindow_SizeChanged` → 拖动窗口边缘时**每个像素变化**都触发一次全量序列化 + 写盘（在 UI 线程上）；
* `ExplorerWatcher.PersistWindows` → 每关闭一个资源管理器窗口写一次盘；
* 每个复选框切换写一次盘。

---

### P3 · explorer 退出时的 O(n²) 遍历 + 边遍历边删除

**位置**：`Hooks/ExplorerWatcher.cs` `OnExplorerProcessTerminated`（原 line 864）

```csharp
for (var i = _windowEntryDict.Count - 1; i >= 0; i--)
{
    var (window, info) = _windowEntryDict.ElementAt<WindowEntry>(i);  // 每次从头枚举
    ...
    RemoveWindowAndUnhookEvents(window, info, useLock: false);        // 循环中删除
}
```

`ElementAt(i)` 对非 `ICollection` 的可枚举对象每次都要从起点重新遍历，且循环条件读取的是**正在缩小**的 `Count`——既 O(n²)，也会漏掉元素（句柄/COM 引用因此无法释放）。

---

### P4 · 无界的隐藏窗口缓存

**位置**：`Helpers/Helper.cs` `HiddenWindows`

被合并成标签页的窗口会被 `HideWindow` 记录，然后 `window.Quit()`。但缓存的移除**只发生在"需要重新显示"的分支**（`ShowWindow(removeCache: false)` 那条路径）。正常合并流程永远走不到，所以**每合并一个窗口就永久泄漏一条 `(nint, RECT?)`**，会话期间无上界。

---

### P5 · 全局 `EVENT_OBJECT_SHOW` 钩子的每事件开销

**位置**：`Hooks/ExplorerWatcher.cs` `OnWindowShown`、`WinAPI/WinApi.cs` `IsWindowHasClassName`

```csharp
SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, 0, cb, 0, 0, 0);
```

`idProcess = 0` + `dwFlags = 0` 表示**订阅整个会话内所有进程的对象显示事件**（这是全系统频率最高的事件之一）。每次回调都会：

* `new StringBuilder(256)` 分配 **664 B**（实测）；
* `RealGetWindowClass` P/Invoke；
* 当窗口数 ≥ 2 时，4 次 `GetAsyncKeyState`——且 `IsCtrlShiftDown` **只缓存"按下"结果**，未按下时每次都真查。

---

### P6 · 句柄与 COM 引用泄漏

| 位置 | 问题 |
| --- | --- |
| `Helper.IsExplorerEmptySpace` | `AccessibleObjectFromPoint` 返回的 `IAccessible` RCW **从不 `ReleaseComObject`**，每次"在空白处操作"的热键都留一个跨进程 COM 引用给 GC 终结器 |
| `Helper.GetMainExplorerProcess` | 每秒创建 1–2 个**未 Dispose** 的 `Process` |
| `Helper.GetExecutablePath` | `Process.GetCurrentProcess().MainModule` 未 Dispose |
| `Manager/UpdateManager` | `Helper.GetIcon()` 返回的 `Icon` 持有 HICON，未释放 |
| `StaTaskScheduler.Dispose` | `_staThread.Join()` **无超时**，STA 线程若阻塞在 shell COM 调用上会导致退出挂起 |
| `GetTabHandle`（fire-and-forget） | 标签页句柄已被占用时 `UpdateOptionalKey` 抛异常，逃逸成未观察任务异常 |

---

## 三、改动清单

### 1. `Helpers/ProcessWatcher.cs` —— 用廉价探针替代 2 Hz 全量扫描

把每次 tick 的工作拆成两部分：

* **廉价部分（每 500 ms）**：`CheckTrackedProcesses()` 只对已跟踪进程各做一次 `HasExited` 查询——这才是真正负责上报"进程终止"的路径；
* **昂贵部分**：`DiscoverNewProcesses()` 只在**探针报告变化**或**5 秒安全网到期**时执行。

新增可选参数 `Func<bool>? fullScanProbe` 与 `int fullScanIntervalMs = 5_000`，保持类的中立性（探针由调用方提供）。

`Hooks/ExplorerWatcher.cs:38` 提供探针 `HasShellProcessChanged()`：`FindWindow("Shell_TrayWnd")` + `GetWindowThreadProcessId`，PID 变化（含任务栏消失 → PID 0）时返回 true。

> **语义保持**：explorer 重启仍能即时发现（终止检测仍在每个 tick 执行，且任务栏消失会立刻触发全量扫描）；"独立进程打开文件夹"场景下其他 explorer 实例的发现延迟从 500 ms 放宽到 5 s，而 `ProcessCreated` 在本项目中**没有任何订阅者**，因此无功能影响。

**效果**：全量快照从 **120 次/分钟 → 12 次/分钟**，探针本身 0 分配。

### 2. `Helpers/Helper.cs` —— 轮询改为"先探测、再退避"

新增 `GetNextPollDelay(attempt, maxDelayMs)`：从 2 ms 起步指数退避到调用方给定的上限，应用到全部 8 个 `DoUntil*` 同步/异步变体。

> 由于 Windows 定时器粒度是 15.6 ms，前 3 次"2/4/8 ms"实际都是 15.6 ms——这等价于"前 3 次快速轮询"，正好覆盖最需要低延迟的区间，同时不增加长等待时的轮询次数。

同时：

* `IsCtrlShiftDown()` 改为**双向 120 ms 缓存**（并修掉了一个时间差溢出隐患）；
* `ListenForNewExplorer*Async` 去掉每轮 `Except` 的 `HashSet` 分配，`ListenForNewExplorerTabAsync(window, …)` 改为直接沿 `FindWindowEx` 链走，不再枚举其它窗口；
* `IsExplorerEmptySpace` 在 `finally` 中 `ReleaseComObject`；
* `HiddenWindows` 加上界 `MaxHiddenWindows = 512` + `TrimHiddenWindows()`（用 `IsWindow` 回收已销毁窗口的条目）；
* `GetMainExplorerProcess()` → `TryGetMainExplorerProcessId(out int)`，不再泄漏 `Process`；
* `GetExecutablePath()` 缓存结果并释放 `Process`；
* `NormalizeLocation` 在无需替换时不再复制字符串。

### 3. `Hooks/ExplorerWatcher.cs` —— 缩短临界区 + 消除重复工作

* **临界区提前释放**：`OpenTabNavigateWithSelection` 中，若没有待恢复的选中项，则**不再等待 `NavigateComplete2`**（原本无条件等最长 5 秒并持有标签页创建锁）。有选中项时才走完整等待。
* **O(1) 查找**：`GetRecentlyCreatedWindow` 的 `_windowEntryDict.Keys.Contains(window)`（`Keys` 集合的 `Contains` 是线性扫描）→ `ContainsPrimary(window)`（哈希查找）。
* **修复 O(n²)**：explorer 退出清理改为"先收集、再删除"。
* **单次遍历**：`GetMainWindowHWnd` 去掉 `Reverse()` + `OrderByDescending()` 双重 LINQ 物化；新增 `WinApi.CountWindowsEx(..., stopAt)` 让"是否只有一个标签页"变成提前退出的 O(1) 判定。
* **缩短持锁时间**：`GetWindows()` 先在锁内复制键集合，再在锁外做跨进程 COM 读取。
* **`GetTabHandle`** 对句柄冲突做容错，不再产生未观察异常。
* **`OnShellWindowRegistered` 的 `finally`** 增加 `hWnd != 0` 判断，避免对无效句柄空转 1.5 秒。
* **钩子过滤**：`SetWinEventHook(..., WINEVENT_SKIPOWNPROCESS)`，把本进程自身的显示事件挡在回调之外。

### 4. `Managers/SettingsManager.cs` + `App.xaml.cs` —— 写盘去抖

`SaveSettings()` 改为**合并请求 → 500 ms 后在线程池线程写一次**；新增 `FlushSettings()` 并在 `App.OnExit` 中强制落盘（避免退出丢配置）。序列化加锁，消除 UI 线程与钩子线程并发写同一文件的竞态。

### 5. `WinAPI/WinApi.cs` —— 全局钩子热路径减负

* `GetWindowClassName` / `IsWindowHasClassName` 用 `[ThreadStatic] StringBuilder` 复用缓冲，`IsWindowHasClassName` 先比长度再比内容；
* 新增 `CountWindowsEx(className, parent, stopAt)` 与 `IsWindow`；
* 新增 `WINEVENT_SKIPOWNPROCESS` 常量。

### 6. `Helpers/StaTaskScheduler.cs` / `Managers/UpdateManager.cs`

* `Dispose` 的 `Join()` 加 2 秒超时，避免退出挂起；
* `UpdateManager` 释放 `Helper.GetIcon()` 返回的 `Icon`（HICON）。

---

## 四、实测数据

基准程序为独立控制台工程，复制同等的 Win32 / BCL 调用序列，逐次采样取中位数。
环境：Windows / .NET 9 / 本机进程数 439–455，`explorer.exe` 实例数 1。

### 4.1 真实运行实例（优化前）的无侵入基线

对用户机器上**正在运行**的已安装 v2.5.0（PID 30792，安装于 `D:\Program Files (x86)\...`）直接采样，未启动任何额外进程、未修改任何配置：

| 指标 | 实测值 |
| --- | --- |
| 目标框架 | net9.0（框架依赖，`runtimeconfig.json` 确认） |
| 累计 CPU 时间 | 5 921 s |
| 已运行 | 57.5 h |
| 生命周期平均占用 | **2.86 % 单核** |
| 空转 40 s 采样 | **5.03 % 单核** / 0.157 % 整机（32 逻辑核） |
| 工作集 | 27.8 MB（40 s 内变化 +0.03 MB） |
| 提交 / 私有内存 | 175.1 MB |
| 句柄数 / 线程数 | 1 269（40 s 内无变化）/ 20 |

采样脚本：`ETU-verify\sample-running.ps1`。这个数字与 4.2 的微基准互相印证——**该模块单独解释了 33 %–97 % 的观测持续开销**。

> 注意：32 逻辑核下整机占比仅 0.16 %，**任务管理器默认视图几乎看不出来**。这也是为什么"资源占用高"的体感往往先来自风扇、续航和延迟，而不是任务管理器。

### 4.2 模块级微基准

| 指标 | 优化前 | 优化后 | 改善 |
| --- | --- | --- | --- |
| 稳态全量进程枚举次数 | 120 次/分钟 | **12 次/分钟** | 10× 减少 |
| 该模块每秒 CPU | 16–50 ms | ~2 ms | 约 10–25× |
| 该模块每分钟堆分配 | ~3.0 MB | ~0.31 MB | 约 10× |
| 存活探针单次耗时 | — | **1.2–17 µs**（0 B 分配） | 对比快照 3 个数量级 |
| 轮询平均发现延迟（上限 70 ms） | 98.3 ms | **66.6 ms** | **−32%** |
| 轮询平均发现延迟（上限 50 ms） | 72.8 ms | **47.5 ms** | **−35%** |
| `IsWindowHasClassName` 单次堆分配 | 664 B | **80 B** | **−88%** |

补充测量（用于解释上限）：

```
定时器实际粒度（请求值 -> 实测耗时）
  请求  1 ms -> Task.Delay 15.6 ms   Thread.Sleep 15.7 ms
  请求  5 ms -> Task.Delay 15.7 ms   Thread.Sleep 15.6 ms
  请求 10 ms -> Task.Delay 15.7 ms   Thread.Sleep 15.8 ms
  请求 16 ms -> Task.Delay 27.0 ms   Thread.Sleep 31.1 ms
```

> 即：**任何低于 15.6 ms 的等待请求都会被系统向上取整到 15.6 ms**。这既解释了为什么"轮询调快"存在收益上限，也说明进一步降低这段延迟必须靠减少轮询层级（见第六节），而不是继续缩小间隔。

### 4.3 内存、分配速率与显存（附一处更正）

用 `dotnet-counters` 采集运行中进程的运行时计数器（每版 24–26 秒窗口）：

| 指标 | 基线 v2.5.0 | 优化版 | 结论 |
| --- | --- | --- | --- |
| **分配速率** | **73.7 KB/s** | **19.1 KB/s** | **−74 %** |
| GC gen0 / gen1 / gen2 次数 | 0 / 0 / 0 | 0 / 0 / 0 | 窗口内都没触发 GC |
| 工作集（采集窗口内中位） | 113.2 MB | 112.0 MB | 基本相同 |
| 私有 / 提交内存 | 45.6–46.8 MB | 44.9–48.0 MB | 基本相同 |
| 句柄数 | 707–711 | 705–712 | 基本相同 |

**分配速率的 −74 % 与预测高度吻合**：被移除的全系统进程快照实测每次分配 25 880 B、每秒 2 次，即 51.7 KB/s；73.7 − 51.7 = 22.0 KB/s，与实测的 19.1 KB/s 相差仅 13 %。这是对 P0 定位的又一次独立验证。

**但必须说清这份收益的边界**：在 24 s 采样窗口内，**两个版本都没有触发任何一次 GC**（74 KB/s × 24 s ≈ 1.7 MB，远低于 Gen0 预算）。也就是说这 −74 % 的垃圾在当前量级下**没有换来任何可观测的 GC 或内存收益**；它的意义在于长期运行时（数天/数月）少往分配管线里推入几十 GB 的小对象，以及在低功耗设备上减少唤醒开销。**不要把它当成"内存占用大幅下降"。**

**显存（GPU 内存）**：

| 场景 | 每进程本地 GPU 内存 | 共享 GPU 内存 |
| --- | --- | --- |
| 托盘静置（无窗口），两版 | **0.00 MB** | **0.00 MB** |
| 设置窗口打开，两版 | **15.39 MB** | **1.86 MB** |

* 托盘静置时 WPF 从未初始化渲染栈，所以显存占用**真的是 0**（计数器里连该进程的实例都不存在）。
* 打开设置窗口后，WPF/DirectX 的基线开销是 **15.39 MB 显存 + 1.86 MB 共享内存**——**两个版本完全相同**，因为本次优化一行渲染相关代码都没改。
* 换句话说：**显存占用没有任何变化**，这是预期之中的。

> ⚠️ **更正**：本报告早前版本曾写"工作集 −36.7 MB"。经复查，那是一次**前置条件不对称**的测量（基线那轮因 `IsFirstRun` 为 true 而显示了设置窗口，补丁版那轮没有）。窗口状态对齐后的结论是：**内存占用基本没有变化**，本次优化只降低了分配速率，没有降低内存占用。

---

### 4.4 当前版本（v2.5.6-perf）的全场景运行期画像

前面 4.1–4.3 是"优化前 vs 优化后"的对照。这一节是**当前已安装版本**（含本地化、新 About 页、启动时合并窗口、会话恢复）在三种负载下的实测画像。
环境：Windows 11 / 32 逻辑核 / .NET 9 / 测量时资源管理器共 2 个窗口、12 个标签页被程序跟踪。

| 场景 | CPU（单核） | CPU（整机，32 核） | 工作集 | 私有/提交 | 句柄 | 线程 | 显存 | 共享 GPU |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| **A 托盘静置**（无程序窗口） | **0.31 – 0.62 %**（3 轮中位 0.62，末轮 0.31） | 0.01 – 0.02 % | 94.8 – 104.2 MB | 40.1 – 45.9 MB | 518 – 533 | 16 – 21 | **0.00 MB** | **0.00 MB** |
| **B 设置窗口打开（稳态）** | 0.78 % | 0.02 % | 146.8 MB | 76.7 MB | 779 | 27 | **14.21 MB** | **2.12 MB** |
| **C 连续打开文件夹（负载期）** | **7.44 %**（持续 1.1 s，5 次打开） | 0.23 % | — | — | — | — | — | — |

**关键读数**

* **托盘静置的 CPU 是 0.3–0.6 % 单核**，占整机 **0.01–0.02 %**（32 核）。三次独立采样单调下降（0.62 → 0.47 → 0.31），说明启动后有约 20–30 秒的收尾工作（shell 初始化、跟踪 12 个标签页、读取各自路径），之后稳定。
  *注意：若把采样起点放在进程刚启动时，会读到 **1.25 %** —— 这是启动收尾，不是稳态。*
* **打开文件夹时，程序自身只花约 8 ms CPU/次**（7.44 % 单核 × 1.1 s ÷ 5 次）。而端到端耗时实测 100–277 ms（平均 206 ms、中位 246 ms）。也就是说**程序自身开销约占整次打开耗时的 4 %**，剩余 96 % 在 explorer 自己建窗、加载视图上。**这就是"打开文件夹卡顿"的瓶颈不在本程序**的直接证据。
* **内存的主要构成不是托管堆**：托盘静置时工作集约 95–104 MB，而 `GC Heap Size` 只有 **8.4 MB**。其余约 86 MB 是 WPF/.NET 运行时、字体与主题缓存、UI 线程栈等固定底座。**要显著降低内存必须动架构（按需创建/销毁窗口、释放 XAML 资源），微优化无效。**
* **显存：托盘静置真的是 0**。WPF 在窗口首次显示前不初始化渲染栈，计数器里连该进程的 GPU 实例都不存在。打开设置窗口后是 **14.21 MB 本地显存 + 2.12 MB 共享**——这是 WPF/DirectX 的基线开销，与业务代码无关。
* **分配速率稳态约 16 KB/s**（20 秒窗口内首末样本 339 KB/s → 16 KB/s，首样本是采集器接入瞬间的尾峰；均值 47.6 KB/s 被它拉高）。GC 堆 8.04 → 8.70 MB，**gen0/gen1/gen2 全部 0 次**，线程池 2 线程，运行期异常 0 次。

**不同负载的差异，一句话概括**

| 负载 | 表现 |
| --- | --- |
| 空闲（托盘） | CPU 0.3–0.6 % 单核、0 显存、~0 句柄增长 |
| 每次打开文件夹 | +8 ms CPU、端到端 +0（相对 explorer 自身可忽略） |
| 打开设置窗口 | CPU 几乎不变（0.78 %），代价在内存 **+51 MB**、显存 **+14 MB**、句柄 **+261** |
| 程序刚启动的头 20–30 秒 | CPU 短暂到 1.25 %（跟踪已有标签页 + 初始化），随后回落 |

**仍然存在的性能风险（代码分析，未实测收益）**

1. **全局 `EVENT_OBJECT_SHOW` 钩子**：它在整个会话内对**每个显示的对象**回调，是这个程序唯一无法避免的常驻成本。已用 ThreadStatic 缓冲 + 120 ms 修饰键缓存压到很低，但它仍随系统活动量（而非常驻时间）增长。
2. **启动时对每个已开标签页做一次跨进程 COM 读取**（`LocationURL`/`LocationName`）：12 个标签就是 12 次，属于一次性尖峰。标签越多，启动越慢。
3. **`_toOpenWindowsLock` 把标签页创建串行化**：连续快速打开多个文件夹时会排队，队列里还包含一次最长 5 秒的导航等待（已改为"无选中项时不等待"）。**本次只测了串行单开（间隔 1.5 s），突发并发打开未测**——这是目前唯一可能造成"越用越卡"的路径。

**测量局限（务必连同结论一起看）**

* 端到端延迟用外部轮询探测（每 60 ms 一次），因此 **±60 ms 的量化误差**，不足以分辨几十毫秒级的差异；能分辨的只有"程序 CPU 开销 8 ms vs 总耗时 206 ms"这个量级对比。
* 每场景采样 20–30 秒、3 轮取中位；基线绝对值随机器负载浮动明显（历史上测到过 1.5 % 与 5.0 % 两个值）。
* 显存/共享 GPU 取自 `GPU Process Memory` 计数器，按 PID 匹配实例；托盘静置时该实例不存在，故记为 0。

---

## 五、验证方式与局限

**已做的验证**

* **双目标框架全量编译通过**：`net9.0-windows` **与 `net481`**，均 0 警告 0 错误。
  本机缺少 .NET Framework MSBuild 与 `tlbimp.exe`（上游 csproj 的 `COMReference` 需要它们），因此在仓库外搭了验证工程 `G:\wwwwwweichengxu\ETU-verify\`：
  * `gen-interop.ps1`：用 .NET Framework 内置的 `TypeLibConverter` 直接从系统类型库（`shell32.dll` / `shdocvw.dll`）生成**真实**互操作程序集，等价于 `tlbimp`。生成的 `Interop.SHDocVw.dll` 为 154 112 字节——与系统里残留的官方 PIA 大小一致。
  * `Verify.csproj`：以目录链接引用仓库源码，输出**可运行的 exe**（`bin\Release\net9.0-windows\ExplorerTabUtility.exe`）。
  * `baseline-proj\VerifyBase.csproj`：`git archive HEAD` 导出的未修改 v2.5.0，输出基线 exe，用于 A/B。
  * `bench\`：4.2 节的基准程序；`sample-running.ps1`：4.1 节的采样脚本；`ab-test.ps1`：静置 A/B 脚本。
  * 全部构建与验证脚本**在仓库之外**（`G:\wwwwwweichengxu\ETU-verify\`），仓库中仅包含源码、安装脚本与三份文档（已提交至 `perf/2.5.7` 分支）。
* **net481 验证抓出了两处真实缺陷**（只编译 net9.0 会漏掉）：
  * `KeyValuePair<TKey,TValue>.Deconstruct` 在 net481 不存在 → `ProcessWatcher` 改为显式访问 `Key`/`Value`；
  * `Environment.TickCount64` 在 net481 不存在 → 改用 `Environment.TickCount` 配合 `unchecked` 差值（跨 24.9 天回绕仍正确）。
* 逐项人工核对语义等价性：`GetMainWindowHWnd` 的 z-order 平局规则、`OpenTabNavigateWithSelection` 的提前返回路径、`ProcessWatcher` 的探针触发条件、`SettingsManager` 的写盘合并在退出时的落盘保证。
* 复核中发现并修掉了一处自己引入的缺陷：`IsCtrlShiftDown` 用 `long.MinValue` 当哨兵会导致首次时间差运算溢出，从而**永远返回缓存的 false**（已改为显式 `_hasCtrlShiftSample` 标志）。
* 真实运行实例的"优化前"基线已实测（4.1 节），不依赖任何假设。

**局限（需要你在真实环境复核）**

* **端到端 GUI 回归未做**：无法在此环境驱动真实 Explorer 验证"打开新文件夹"的完整链路，因此**该链路的端到端延迟没有实测数字**，只有 4.2 节的模块级指标。功能回归清单见 `TESTING.md` 第 2 节。
* **测量上的坑，值得单独记一笔**：这类"静置对比"极易被**窗口状态**污染——设置窗口开不开，工作集差 65 MB、CPU 差一倍以上。我第一版 A/B 就踩了这个坑，得出的"CPU −92 %、内存 −36.7 MB"是错的。现在 4.1 的表是主动构造相同前置状态（`measure-matched.ps1`）后测的。任何后续复测都请沿用这个脚本，不要用 `ab-now.ps1`。
* 每个场景每个版本**只测了一轮**（n=1），且基线读数随机器负载在 1.5 %–5.0 % 之间浮动。要更强的统计结论，需每场景重复 3 轮以上并取中位数。
* **本次优化对内存与显存没有实质改善**（显存完全相同，内存差异在噪声内）。如果目标是"降低内存占用"，需要另开一轮针对性的分析。
* `ProcessWatcher` 的 5 秒安全网间隔、`IsCtrlShiftDown` 的 120 ms 缓存窗口、轮询退避曲线这三个参数是工程折中，如需更激进/更保守可直接调整（集中在各自常量处）。

---

## 六、未改动项与后续建议（按预估收益排序）

这几项我没有动，因为它们都会改变行为语义，风险显著高于收益，需要你确认后再做：

1. ~~**`SearchForTab` 的 O(N) 跨进程 COM 读取（预估收益最高）**~~ —— **已在 v2.5.6 顺带解决**
   原先默认配置下 `RestorePreviousWindows = false`，`WindowInfo.Location` 永远不会被填充，`SearchForTab` 会对**每一个已开标签页**调用 `window.LocationURL`（跨进程 COM）。打开一个文件夹时若已有 15 个标签页，就是 15 次跨进程调用，而且正好发生在 explorer 忙着创建新窗口的时刻。
   新设置 `RememberOpenFolders`（默认开启）为了让"上次会话"能记录每个标签页所在的文件夹，会**为每个标签页订阅 `NavigateComplete2` 持续维护 `WindowInfo.Location`**；`SearchForTab` 因此走缓存值（`windowInfo.Location ?? GetLocation(window)`），稳态下不再有这些跨进程调用。只有启动瞬间还没被记录到的新标签页会回退到 COM 读取。
   > 注意：这不是同一条代码路径上的"优化"，而是新功能带来的副产品——但它确实是当初那个"打开新文件夹卡顿"最可疑的成因之一。

2. **`OnShellWindowRegistered` 用 `ShellWindows` 集合顺序推断"最新窗口"**
   现在的做法是遍历整个集合、靠 `PutProperty("seenBefore")` 标记已见窗口。事件参数里其实带了一个 `lCookie`，理论上可以省掉这部分探测；但需要确认 cookie 与集合索引的对应关系，属于行为改动。

3. ~~**`RestorePreviousWindows` 在唯一的 STA 线程上弹模态对话框**~~ —— **已在 v2.5.6 修掉**
   原来 `RunInStaThread(() => CustomMessageBox.Show(...))` 会阻塞整条 STA 线程直到用户点击，而所有 `GetTabHandle` 都排在同一条线程，于是对话框挂着时新开的文件夹会一直等到 2 秒超时。现在改到 **WPF 调度线程**用 `Dispatcher.BeginInvoke` 显示，不再占用 STA 线程。

4. **`ProcessWatcher` 的定时器本身可以完全去掉**
   检测 explorer 退出其实可以用 `WaitForSingleObject(explorerHandle)` 或注册一个针对 `Shell_TrayWnd` 的 WinEvent，从而把 500 ms 轮询变成纯事件驱动。改动面较大，收益是再省下每次 tick 的 1–2 次句柄查询。

5. **`StaTaskScheduler` 的队列无界**：如果 COM 调用长期阻塞，任务会无限堆积；可考虑加上界 + 丢弃告警。

---

## 七、附带修复：关机 / 注销时的进程崩溃（0xe0434352）

这是用户在优化版安装后反馈的一次崩溃，**与性能无关，是上游既有缺陷**——但我一并修掉了。

**现象**：Windows 关机时报 `ExplorerTabUtility.exe - 应用程序错误：未知的软件异常 (0xe0434352)`，同时系统提示"这个应用阻止关机"。0xe0434352 是 CLR 托管未处理异常的固定错误码。

**证据**（Windows 事件日志，`.NET Runtime` id 1026）：

```
Description: The process was terminated due to an unhandled exception.
Exception Info: System.InvalidCastException: Unable to cast COM object of type 'System.__ComObject'
  to interface type 'System.Runtime.InteropServices.ComTypes.IConnectionPoint'.
  ... QueryInterface ... failed ... 0x8001010E (RPC_E_WRONG_THREAD).
   at SHDocVw.DShellWindowsEvents_EventProvider.remove_WindowRegistered(...)
   at SHDocVw.ShellWindowsClass.remove_WindowRegistered(...)
   at ExplorerTabUtility.Hooks.ExplorerWatcher.DisposeShellObjects()
   at ExplorerTabUtility.Hooks.ExplorerWatcher.Dispose()
   at ExplorerTabUtility.Managers.HookManager.Dispose()
   at HookManager.<.ctor>b__16_1(Object _, SessionEndingCancelEventArgs _)
   at System.Windows.Application.WmQueryEndSession(...)
```

**这是上游缺陷，不是本次优化引入的**：我用 `git diff` 逐项核对，本次改动**没有触碰** `DisposeShellObjects`、`StartExplorerProcessCheck`、`WindowRegistered` 的订阅、`_shellWindows` 的创建——这段代码在 v2.5.0 中完全相同。另外 `HookManager.Dispose()` 同时挂在 `Application.Exit` 与 `SessionEnding` 上，所以**托盘里的"退出"也会走同一条语句**——这个崩溃不只发生在关机时。

**修复**（关键点：不去猜触发条件，而是让拆解过程在结构上不可能抛异常）

| 位置 | 改动 |
| --- | --- |
| `ExplorerWatcher.Dispose()` | 幂等（`_disposed` 标志）。原实现被 `Exit` 与 `SessionEnding` 各调一次，会重复释放同一批 COM 对象 |
| `ExplorerWatcher.DisposeShellObjects()` | 每一步独立 `try/catch`，异常不再逃逸；同时**仍然释放全部 COM 对象**，并补上 shell 未初始化时的空引用保护（原实现在"explorer 尚未就绪就退出"时会 NRE） |
| `HookManager.Dispose()` | 幂等 + 逐个 hook 容错 |
| `SettingsManager.FlushSettings()` | 整体加保护（它在退出路径上） |

**必须说明的局限**：**我没能本地复现这个崩溃。** 我做了两个实验：
1. 独立最小实验（`ETU-verify/apt-test/`）验证"MTA 线程订阅 → STA 线程取消订阅"是否真会失败 —— **三种公寓组合全部通过，没有抛异常**。所以我最初的"线程公寓不匹配"假设**被自己的实验否证**。
2. 尝试从外部投递 `WM_QUERYENDSESSION` / `WM_ENDSESSION` 触发 WPF 的应用消息过滤器 —— 都没能触发（应用既没崩也没退出，说明消息没走到 `Application.AppFilterMessage`）。

因此**触发条件仍然未确定**，很可能取决于注销时该进程的 COM 代理状态。这正是修复方式的设计依据：它不依赖对触发条件的判断。**代价是：能否真正消除该崩溃，需要一次真实的注销/重启来验证**（见 `TESTING.md` 第 8 节）。
