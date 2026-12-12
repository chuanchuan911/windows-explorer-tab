# 怎么测试这次的性能优化

本文件说明如何在你自己机器上验证改动。配套文件：`PERFORMANCE-REPORT.md`（瓶颈分析与改动清单）。
两个文件都只是为了交付说明，随时可以删。

---

## 0. 先说清三件事

**① 历史记录：优化前实测基线**（2026-10 在旧安装目录 `D:\Program Files (x86)\...` 对运行中的原版 v2.5.0 做无侵入采样；当前优化版已安装在 `%LOCALAPPDATA%\Programs\ExplorerTabUtility\`）：

| 指标 | 实测值 |
| --- | --- |
| 你当前运行的实例 | `D:\Program Files (x86)\ExplorerTabUtility\ExplorerTabUtility\ExplorerTabUtility.exe`（PID 30792） |
| 累计 CPU 时间 | **5 921 秒** |
| 已运行 | **57.5 小时** |
| 生命周期平均占用 | **2.86 % 单核** |
| 40 秒空转采样 | **5.03 % 单核**（0.157 % 整机 / 32 核） |
| 工作集 / 提交内存 | 27.8 MB / 175 MB |
| 句柄数 / 线程数 | 1269 / 20 |

这些数字与代码分析对得上：`ProcessWatcher` 每 500 ms 做一次全系统进程快照，实测单次 8–25 ms，即 **1.6 %–5 % 单核连续占用**——正好解释了观测到的 5.03 %。

**② 两个可直接运行的版本已经构建好**（都基于你的仓库源码，Release）：

| 版本 | 路径 |
| --- | --- |
| **优化版** | `G:\wwwwwweichengxu\ETU-verify\bin\Release\net9.0-windows\ExplorerTabUtility.exe` |
| 基线版（未修改的 v2.5.0） | `G:\wwwwwweichengxu\ETU-verify\baseline-proj\bin\Release\net9.0-windows\ExplorerTabUtility.exe` |

你安装的正是 net9.0 框架依赖版，且已装 .NET 9.0.3 桌面运行时，所以**优化版可以直接双击运行**。

**③ 我不会去停掉你现在正在运行的实例。** 下面所有步骤都由你决定什么时候做。安装目录 `D:\Program Files (x86)\...` 我一个字都没改过。

> 为什么不用你原来的 `ExplorerTabUtility.sln` 构建：本机装了 VS 2022 **BuildTools**，但没装 `.NET SDK` 解析器组件，也**没有 `tlbimp.exe`**，而上游 csproj 的 `COMReference` 需要它。所以我用「从系统类型库直接生成真实互操作程序集」的办法绕过了这一点（脚本：`ETU-verify\gen-interop.ps1`），产出的 exe 与上游 CI 构建的运行行为一致。

---

## 1. 安装（已为你打好 setup.exe）

**安装包位置**

```
<仓库>\artifacts\ExplorerTabUtility_v2.5.7-perf_Setup.exe
```

即 `G:\wwwwwweichengxu\ExplorerTabUtilityYOUHUA\artifacts\ExplorerTabUtility_v2.5.7-perf_Setup.exe`

> 放在 `artifacts\` 是因为它正是 `installer.iss` 的默认输出目录，而且 `.gitignore` 第 64 行已经忽略了 `artifacts/` —— 所以这个 5 MB 的二进制**不会被误提交**进 git 历史。
> 构建中间产物与 6 个分发 zip 仍在 `G:\wwwwwweichengxu\ETU-verify\packaging\artifacts\`。
> v2.5.1-perf（会关机崩溃）至 v2.5.6-perf 都已被删除，只用最新的 v2.5.7-perf。

约 5.2 MB，产品版本 `2.5.7-perf`（程序集与文件版本 `2.5.7.0`）。由仓库的 `installers\installer.iss` 用 Inno Setup 6 编译（已修复 PowerShell 7 下 `PSModulePath` 导致 Windows PowerShell 5.1 `Expand-Archive` 失败的问题，改为直接调用 .NET `System.IO.Compression.ZipFile` 解压）。

* 安装位置 `C:\Users\baka\AppData\Local\Programs\ExplorerTabUtility`（`{userpf}`），**纯用户级安装，不需要管理员权限**
* 自动检测 .NET 9 桌面运行时（你已装 9.0.3）→ 安装 net9.0-x64 载荷；另带「桌面图标」「Start with Windows」两个可选任务，默认都不勾
* **当前状态**：你已卸载原 v2.5.0，`%APPDATA%\ExplorerTabUtility` 也已清空，所以这是一次全新安装。首次启动会弹出设置窗口（`IsFirstRun` 默认为 true），热键使用内置默认值，与你原来那套完全一致：**Win+E**（Home）、**Ctrl+D**（Duplicate）、**Shift+Ctrl+T**（ReopenClosed）

**安装包里装的是什么（已校验）**

* 6 个载荷 zip（x64 / x86 / arm64 × net9.0 / net481）全部重新发布自打过补丁的源码，`/p:DebugType=none` 不带 pdb
* 全部 6 个 zip 都解包抽查过：`ExplorerTabUtility\ExplorerTabUtility.exe` 就位、文件数正确
* **用新增符号证明载荷是补丁版而不是基线版**：`ShouldRunFullScan`、`HasShellProcessChanged`、`TryGetMainExplorerProcessId`、`FlushSettings`、`GetNextPollDelay`、`TrimHiddenWindows`、`CountWindowsEx`、`DiscoverNewProcesses` —— 8 个全部**存在**于安装包载荷，8 个全部**不存在**于基线版
* 逐字复刻了安装脚本 `[Run]` 那一步（PowerShell `Expand-Archive` 解包到 `{app}` 后删除 zip）在临时目录里跑通，最终布局与 `MyAppRelativePath` 完全一致

> **我没有替你运行安装程序**——安装属于对你系统的改动，需要你确认。双击即可。

**不想安装也可以直接跑**：`G:\wwwwwweichengxu\ETU-verify\bin\Release\net9.0-windows\ExplorerTabUtility.exe`（就地运行，不写安装目录）。

**回退**：控制面板卸载，或重新安装官方 2.5.0。

---

## 2. 功能回归（先做这个，比性能更重要）

我的改动动了热路径和进程监视线程，下面每一条都值得过一遍。前 4 条是日常用法，第 5、7、9 条对应我改动最"深处"的地方：

| # | 操作 | 期望 |
| --- | --- | --- |
| 1 | Win+E，或从桌面双击文件夹 | 合并为已有窗口的新标签页，不残留空白窗口 |
| 2 | 按住 **Ctrl+Shift** 再打开文件夹 | 打开**独立窗口**，不合并 |
| 3 | 重复打开同一个文件夹 | 切到已有标签页（复用），不新开 |
| 4 | Ctrl+D（Duplicate）、Shift+Ctrl+T（ReopenClosed） | 正常 |
| 5 | **选中 2–3 个文件 → 关闭该标签页 → Shift+Ctrl+T 恢复** | 恢复后**选中项保持一致** |
| 6 | 把一个标签页拖出来成独立窗口 | 不异常 |
| 7 | **任务管理器 → 重启 explorer.exe** | 托盘图标恢复；之后打开文件夹仍能合并 |
| 8 | 打开「此电脑 / 回收站 / 控制面板」 | 不被错误合并 |
| 9 | 改一个设置（如 ReuseTabs）→ 托盘退出 → 重开 | 设置被保留 |
| 10 | 拖动设置窗口改变大小 | 流畅；退出重开后尺寸保留 |

第 5 条对应我改的「有无选中项 → 是否等待导航完成」分支；第 7 条对应 `ProcessWatcher` 的扫描策略改动；第 9 条对应设置写盘去抖。

**如果某一条坏了，直接告诉我编号，我优先修。**

---

## 3. 测量 A/B 对比（CPU / 内存 / 句柄）

用这个脚本（无侵入，只读性能计数器）：

```powershell
pwsh -NoProfile -File G:\wwwwwweichengxu\ETU-verify\sample-running.ps1 -Seconds 60
```

> **这一项我已经先跑完了**（当时你的实例已退出、旧版已卸载，条件干净）。一条命令即可复现：
>
> ```powershell
> pwsh -NoProfile -File G:\wwwwwweichengxu\ETU-verify\ab-now.ps1 -MeasureSeconds 45
> ```
>
> 它会依次就地运行基线版与优化版并各自采样，然后打印对照表。
>
> ⚠️ **但 `ab-now.ps1` 的前置条件不对称**：第一轮启动时若没有 `settings.json`，程序会显示设置窗口，而设置窗口本身就要吃掉约 65 MB 工作集和一半的 CPU。我最初用它的输出得出过"降幅 92 %、内存 −36.7 MB"，**那是错的**。
>
> 请改用窗口状态严格对齐的测量：
>
> ```powershell
> pwsh -NoProfile -File G:\wwwwwweichengxu\ETU-verify\measure-matched.ps1 -MeasureSeconds 30
> ```
>
> 它会主动构造相同的前置状态（场景 A 两版都不开窗口、场景 B 两版都开窗口）。已测结果：
>
> | 场景 | 版本 | CPU（单核） | 工作集 | 句柄 | 显存 | 共享 GPU |
> | --- | --- | --- | --- | --- | --- | --- |
> | A 托盘静置 | 基线 v2.5.0 | 1.51 % | 107.1 MB | 694 | 0.00 MB | 0.00 MB |
> | A 托盘静置 | 优化版 | **0.42 %** | 105.6 MB | 699 | 0.00 MB | 0.00 MB |
> | B 开设置窗口 | 基线 v2.5.0 | 5.62 % | 172.1 MB | 982 | 15.39 MB | 1.86 MB |
> | B 开设置窗口 | 优化版 | **2.76 %** | 166.6 MB | 1005 | **15.39 MB** | **1.86 MB** |
>
> 结论：**CPU 同条件降 51 %–72 %；内存与显存基本没有变化**（显存完全相同，因为渲染相关代码一行没改）。基线的 CPU 绝对值随机器负载浮动（我测到过 1.5 % 和 5.0 %），优化版稳定在 0.3 %–0.4 %。
>
> 这些脚本需要**没有其他 ExplorerTabUtility 实例在运行**（单实例互斥体）；安装之后再想复测，就改用 `sample-running.ps1` 分别测两版。

流程：

1. 运行**优化版**，等 1 分钟让它进入稳态 → 跑脚本，记下 `CPU 占用（单核）%`
2. 托盘退出，启动**基线版**，同样等待 → 再跑一次脚本
3. 对比两次的 `CPU 占用（单核）%`

判读要点：

- **两次采样的使用强度要接近**：采样期间不要主动大量开关资源管理器窗口，但也别刻意静止不动——保持"正常用电脑"即可。想要更干净的数据，就两次都在空转状态下各采 60 秒。
- 机器有 32 个逻辑核，所以整机占比只有 0.16 % 左右，**任务管理器默认视图里几乎看不出来**——请以脚本输出的"单核百分比"为准。
- 预期：基线 ≈ 5 % 单核 → 优化版应显著更低（主要是 `ProcessWatcher` 那部分被拿掉了）。

---

## 4. 感知延迟（打开新文件夹的速度）

代码层面我能确定的是：那 4 级轮询等待的平均发现延迟下降了 32–35 %（`DoUntil*` 改为自 2 ms 起指数退避）。但**端到端延迟里还包含 explorer.exe 自己建窗的时间**，所以整体改善一定小于这个数字。

可重复的做法：

1. 在桌面放一个文件夹快捷方式
2. 用 `Win+G`（Xbox Game Bar）或手机录像，录 10 次"双击 → 新标签页出现"
3. 逐帧看时间戳，两版各 10 次取平均

> 注意：Windows 定时器粒度下限是 15.6 ms（我实测过），所以"把轮询调更快"存在物理上限。如果你觉得延迟还是明显，那瓶颈很可能不在轮询，而在我列出的**未改动项 #1**（见 `PERFORMANCE-REPORT.md` 第六节）——这个场景（`SearchForTab` 每次打开文件夹都对**每个已开标签页**做一次跨进程 COM 调用）**已在 v2.5.6 顺带解决**：新的「启动时恢复上次打开的文件夹」（默认开启）会持续维护每个标签页的当前位置，`SearchForTab` 因此不再需要逐个做跨进程查询。

---

## 5. 内存 / 句柄是否不再无界增长

我修了一个真实泄漏：被合并成标签页的窗口会永久留在 `Helper.HiddenWindows` 缓存里（每合并一个目录泄漏一条），已加上界 + 按窗口存活情况回收。

验证：反复开关文件夹 100–200 次，每 50 次用脚本看一次 `句柄数` 和 `工作集`，应趋于平稳而不是持续上涨。基线版同样操作可以作为对照。

---

## 6. 稳定性

- 连续开 200 个文件夹，看是否崩溃 / 卡死（可用第 5 节的循环操作代替）
- 托盘退出时**不应卡住**（我给 STA 线程的 `Join` 加了 2 秒超时，原来是无超时）

---

## 7. 如果结果和预期不符

把这三种输出发我，我来定位：

1. `sample-running.ps1` 的两份输出（基线 / 优化版）
2. `PERFORMANCE-REPORT.md` 第四节那些基准数字在你机器上重跑的结果：
   ```powershell
   cd G:\wwwwwweichengxu\ETU-verify\bench
   $env:PATH="$env:LOCALAPPDATA\dotnet-sdk9;$env:PATH"; dotnet run -c Release
   ```
   （重点看 `Process.GetProcessesByName` 的中位耗时——我这边是 8.2 ms，机器不同可能差异很大）
3. 具体是哪条功能回归了

**最直接的反向验证**：如果优化版 CPU 没明显下降，说明 `ProcessWatcher` 在你机器上不是主因。那就把基线版源码里 `Hooks\ExplorerWatcher.cs:57` 的 `new ProcessWatcher("explorer")` 改成 `new ProcessWatcher("explorer", 5000)` 单独构建一版——如果 CPU 大幅下降，说明定位正确；如果毫无变化，说明我找错了瓶颈，需要重新采样。

---

## 8. 验证关机崩溃的修复（v2.5.2-perf）

这一项**只能由你做真实验证**——我本地无法触发（详见 `PERFORMANCE-REPORT.md` 第七节）。

1. 装好 `v2.5.2-perf_Setup.exe`，确认托盘图标出现、功能正常
2. **正常重启一次电脑**（不是关机后再开机也行，注销也可以）
3. 关机过程中观察：
   - ✅ 期望：**不再出现** `ExplorerTabUtility.exe - 应用程序错误：未知的软件异常 (0xe0434352)`
   - ✅ 期望：系统不再提示"这个应用阻止关机"
4. 重启后回来核对事件日志有没有新的崩溃记录：

```powershell
Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=(Get-Date).AddHours(-2) } -ErrorAction SilentlyContinue |
  Where-Object { $_.ProviderName -eq '.NET Runtime' -and $_.Message -match 'ExplorerTabUtility' } |
  Select-Object TimeCreated, Id, Message | Format-List
```

**如果仍有崩溃记录**：把 `Message` 全文发我。堆栈能直接指出新的失败点，我按同样的方式隔离掉。

**顺带也能验证老问题**：托盘 → Exit Application 走的也是同一条 `Dispose()` 语句，所以"退出应用"这个动作现在也应该不会再崩。

---

## 9. 中英切换与新 About 页（v2.5.3-perf 新增）

这两项**已经通过 UI Automation 自动验证过**（读取真实渲染的控件文本），你只需要肉眼确认外观。

**语言切换**

1. 打开设置窗口 → 左边的「首选项」页 → 「应用设置」分组的**第一行**就是「语言」下拉框
2. 在 `English` / `简体中文` 之间切换 —— 界面应**立即**切换，不需要重启
3. 重启应用后语言应保持；`%APPDATA%\ExplorerTabUtility\settings.json` 里的 `Language` 字段会被写入
4. 首次安装没有该字段时，**跟随系统语言**（你的系统是中文，所以默认就是中文）

自动验证覆盖到的范围（`ETU-verify\smoke-lang.ps1`）：主窗口标题、左侧导航三项、快捷方式页的按钮与「自动保存」、底部状态栏四项。
托盘右键菜单、热键配置行的下拉项、各种确认框也会跟着切换（它们走同一套词条表）。

**新的 About 页**

旧的 About 页（赞助链接、GitHub 支持者列表）**已整体删除**，包括随之作废的代码：`Helper.GetSupporters`、`Models\SupporterInfo.cs`、`UI\Converters\Base64ImageConverter.cs`、`Constants.NotifyIconText`。顺带去掉了一次启动时的网络请求（原来会去 jsDelivr 拉取赞助者 SVG）。

新页面内容：应用图标 + 名称 + 版本徽标 + 一句话简介 → 软件信息表（版本 / 运行环境 / 系统架构 / 开源协议 / 作者 / 项目主页）→ 主要功能 6 条 → 相关链接三个按钮（在 GitHub 上点星 / 报告问题 / 检查更新）。

自动验证覆盖（`ETU-verify\smoke-about.ps1`，中英各一次）：`软件信息`、`主要功能`、`运行环境`、`开源协议`、`报告问题`、`检查更新` 等关键文案都已渲染出来。

**如果你觉得布局或配色不对**，告诉我具体哪一块，我调。这类视觉问题 UIA 检查不出来。

**新增的验证脚本**（都在 `G:\wwwwwweichengxu\ETU-verify\`）：

| 脚本 | 作用 |
| --- | --- |
| `packaging\check-strings.ps1` | 校验中英两份词条键集合一致 |
| `packaging\check-usage.ps1` | 校验源码引用的每个键都在字典里存在 |
| `strings-test\` | 运行时验证：两份字典都能加载、每个键都能取到值 |
| `smoke-lang.ps1` | UI Automation 验证界面文案随语言切换（可 `-Exe` 指定被测程序） |
| `smoke-about.ps1` | UI Automation 验证新 About 页渲染内容 |

---

## 10. 设置页新增「开机自动启动 / Start with Windows」

这个开关以前只在托盘右键菜单里，现在设置窗口 → 「首选项」→「应用设置」里也有了一项，**两处状态互相同步**。

**行为**

- 勾选 → 写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\ExplorerTabUtility`，值为**当前正在运行的 exe 完整路径**
- 取消 → 同时删除该值，以及 `...\Explorer\StartupApproved\Run` 下的同名值
- 状态**不存 `settings.json`**，每次都直接读注册表 —— 所以你在「任务管理器 → 启动应用」里禁用它，勾选框也会正确显示为未勾选
- **路径敏感**：注册表里记的是当前这个 exe。如果你换了安装位置（比如从旧目录迁到 `%LOCALAPPDATA%`），需要重新勾选一次

**已自动验证**（`ETU-verify\smoke-startup.ps1`，用 UI Automation 真实点击，不是模拟）

- 在首选项页找到该复选框，初始状态与注册表一致
- 勾选 → UI 变 On，`Run` 键写入当前 exe 路径
- 取消 → UI 变 Off，`Run` 键被删除
- 跑完后注册表与测试前逐字节一致（脚本自动还原并回读校验）

---

## 11. 新增「启动时合并已打开的窗口」（v2.5.5-perf）

**要解决的问题**：开机时程序没在跑，桌面上已经散着三四个文件夹窗口；启动程序后，它们应该自动收进同一个窗口的标签页里。

**设置位置**：设置窗口 →「首选项」→「应用设置」→ **启动时合并已打开的窗口**（在「开机自动启动」下面）

**默认是开启的** —— 首次运行就会生效。不想要勾掉即可。

**行为细节**

1. 仅在**程序启动后第一次**初始化完 shell 时执行一次；`explorer.exe` 重启后**不会**再合并（避免中途打乱你的窗口）
2. 会等约 1.2 秒再动手，给系统自己恢复窗口留点时间
3. 以**标签页最多的那个窗口**作为合并目标，其余窗口的每个标签页都复制进去
4. **安全兜底**：某个文件夹没能成功复制过去时，对应的原窗口**不会被关闭** —— 最坏情况是"没合并成功"，绝不会丢文件夹
5. 读不出路径的窗口（例如「此电脑」这类没有 `LocationURL` 的）会被跳过，保持原样
6. 合并完成后把目标窗口切到前台

- 合并关闭的源窗口已通过 `_mergingSourceWindows` 标记排除，不再污染内存中的「最近关闭」列表与会话快照。

**已自动验证**（`ETU-verify\verify-merge.ps1` / `verify-merge-off.ps1`，真实窗口 + 真实进程）

| 场景 | 操作 | 结果 |
| --- | --- | --- |
| 开关开启 | 桌面上 7 个散落窗口（4 个是你的 + 3 个测试窗口），启动程序 | **7 个窗口 → 1 个窗口、7 个标签页**，标题「System32 和 6 个其他选项卡」，6 个原有路径全部保留 ✓ |
| 开关关闭 | 新开 2 个窗口（共 3 个），启动程序 | 12 秒后仍是 3 个窗口，**没有发生合并** ✓ |
| 界面 | 已安装版本的「首选项」页 | 「开机自动启动」「启动时合并已打开的窗口」两项都已渲染 ✓ |

> 测试期间你的 4 个文件夹窗口被合并进了一个窗口（这是功能本身的效果，文件夹没丢）。想还原成独立窗口：把标签页拖出来即可。

**测试脚本的关键前提**：`ReuseTabs` 必须保持 `true` 才有意义 —— 合并路径专门绕过了"复用已有标签页"，否则程序会切到那个**即将被关闭**的标签页，导致文件夹丢失。

---

## 12. 新增「启动时恢复上次打开的文件夹」（v2.5.6-perf）

> 这是把原来那个几乎不起作用的「恢复之前的窗口」**改造**而成：设置里仍然只有**一个**开关、位置不变，但行为和可靠性都换了。

**设置位置**：设置窗口 →「首选项」→「应用设置」→ **启动时恢复上次打开的文件夹**（在「启动时合并已打开的窗口」下面，**默认开启**）

**什么时候记录**

| 时机 | 说明 |
| --- | --- |
| 关机 / 重启 | 会话结束时**同步写盘**，不依赖延迟保存 |
| 注销 | 同上 |
| 退出程序（托盘 Exit） | 同上 |
| **关掉所有资源管理器窗口**（程序还在托盘） | 关到最后一个窗口时立即写盘 |

**下次启动怎么恢复**

- 启动后约 **1–2 秒**弹出确认框「是否恢复之前打开的窗口？」→ 点「是」逐个开成标签页；点「否」什么都不做
- **已经有窗口开着也会问** —— 这正是原来失效的地方
- 问过一次就清掉快照，不会反复打扰
- 若同时开了「启动时合并已打开的窗口」，**恢复优先**：不再额外合并一次，避免同一批文件夹被搬来搬去

**顺带解决的性能问题**

为了准确记录"每个标签页在哪个文件夹"，程序现在会为每个标签页持续维护当前位置。这正好消掉了 `PERFORMANCE-REPORT.md` 第六节"未改动项 #1"：`SearchForTab` 以前会对**每个已开标签页**做一次跨进程 COM 调用，现在走缓存。这也是当初"打开新文件夹卡顿"最可疑的成因之一。

**存储变化**

- 会话快照存在新键 `SessionWindows` 里，和"关闭历史"（`ClosedWindows`）**彻底分开**，所以它不会再出现在标签页搜索的"已关闭"列表里
- 旧的 `RestorePreviousWindows` 键已被 `RememberOpenFolders` 取代；旧值会被忽略，新键默认 `true`

**已自动验证**（`ETU-verify\verify-session.ps1`）

| 步骤 | 结果 |
| --- | --- |
| 干净起点 → 开 2 个文件夹 → 启动程序 → 关掉所有窗口 | 剩余窗口 0，`SessionWindows` 写入 **2 条**，与关闭前路径完全一致 ✓ |
| 重新启动程序 | 确认框 **2.0 秒**出现，按钮「是」「否」齐全 ✓ |
| 点「是」 | 两个文件夹全部恢复，收成 1 个窗口的 2 个标签页 ✓ |

**尚未验证的一项（需要你确认）**：真实的**关机 / 注销**路径。本环境发不出真正的会话结束信号，我只能保证 `SessionEnding` 里的写盘是同步的（`PersistWindows()` → `FlushSettings()`），而这段写盘逻辑与上面已验证的"关闭全部窗口"是同一个方法。**请在下一次真实关机/重启后确认：开机时是否弹出了恢复提示。**

---

## 附：环境相关

- 我在 `%LOCALAPPDATA%\dotnet-sdk9` 装了一份 .NET 9 SDK（**没有**写系统目录、没有改环境变量、没有动你的 git 配置），仅用于构建验证。
- 构建/测试用的全部东西都在 `G:\wwwwwweichengxu\ETU-verify\`（仓库之外）：`src` 是指向仓库源码的目录链接，`baseline` 是 `git archive HEAD` 导出的未修改源码。
- 仓库变更已整理提交到 `perf/2.5.7` 分支，工作树保持干净。
- 优化版 exe 没有代码签名，但它是本地构建的（无网络来源标记），正常不会触发 SmartScreen。
