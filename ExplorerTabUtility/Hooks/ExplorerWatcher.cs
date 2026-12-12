using Shell32;
using SHDocVw;
using System;
using System.Linq;
using System.Windows;
using System.Threading;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Interop;
using ExplorerTabUtility.Managers;
using ExplorerTabUtility.Models;
using ExplorerTabUtility.WinAPI;
using ExplorerTabUtility.UI.Views;

namespace ExplorerTabUtility.Hooks;

using WindowEntry = DualKeyEntry<InternetExplorer, nint?, WindowInfo>;

public class ExplorerWatcher : IHook
{
    private static bool _instanceRunning;
    private static Guid _shellBrowserGuid = typeof(IShellBrowser).GUID;
    private static int _lastShellProcessId;

    /// <summary>
    /// Cheap liveness probe handed to <see cref="ProcessWatcher"/>.
    /// <para>
    /// The taskbar window is recreated whenever the shell (explorer.exe) restarts, so comparing
    /// the process that owns it is enough to know whether the expensive process enumeration has to
    /// run right away. This replaces a full system-wide process snapshot every 500 ms with two
    /// user32 calls.
    /// </para>
    /// </summary>
    private static bool HasShellProcessChanged()
    {
        var taskbar = WinApi.FindWindow("Shell_TrayWnd", null);
        var processId = 0;

        if (taskbar != 0 && WinApi.GetWindowThreadProcessId(taskbar, out var taskbarProcessId) > 0)
            processId = (int)taskbarProcessId;

        if (processId == _lastShellProcessId) return false;

        // Also reports a change when the taskbar disappears, which is exactly when the shell is
        // shutting down and a scan is required.
        _lastShellProcessId = processId;
        return true;
    }

    private ShellWindows _shellWindows = null!;
    private volatile ShellPathComparer? _shellPathComparer;
    private volatile StaTaskScheduler? _staTaskScheduler;
    private nint _mainWindowHandle;
    private bool _startupHandled;
    private readonly ConcurrentDictionary<nint, byte> _processedHWnds = new();
    private readonly ConcurrentDictionary<nint, byte> _mergingSourceWindows = new();
    private readonly DualKeyDictionary<InternetExplorer, nint?, WindowInfo> _windowEntryDict = [];
    private readonly List<WindowRecord> _closedWindows = new();
    private readonly object _windowEntryDictLock = new(), _closedWindowsLock = new(), _processLock = new();

    /// <summary>
    /// Folders closed within the recent burst window (<see cref="SessionCloseBurstWindowMs"/>).
    /// Keeping a short time window captures multi-tab / multi-window shutdown bursts (including
    /// closing all Explorer windows one by one), while expiring folders that the user closed
    /// manually hours earlier during the day.
    /// </summary>
    private readonly List<(WindowRecord Record, long ClosedAtTicks)> _recentSessionClosed = new();

    /// <summary>Session loaded from settings, waiting to be offered to the user.</summary>
    private readonly List<WindowRecord> _sessionToRestore = new();
    private readonly object _sessionLock = new();

    /// <summary>Upper bound for the remembered session, so a long day cannot grow it forever.</summary>
    private const int MaxSessionWindows = 40;

    /// <summary>
    /// Time window (ms) during which recently closed folders are treated as part of the same
    /// session-ending burst (closing a multi-tab window, closing remaining windows, or Windows
    /// shutting down Explorer windows right before SessionEnding).
    /// </summary>
    private const int SessionCloseBurstWindowMs = 10_000;
    private readonly SemaphoreSlim _toOpenWindowsLock = new(1);
    private readonly ProcessWatcher _processWatcher;
    private int _mainExplorerProcessId;
    private Timer? _explorerCheckTimer;
    private bool _disposed;

    private nint _eventObjectShowHookId;
    private WinEventDelegate? _eventObjectShowHookCallback;
    private DShellWindowsEvents_WindowRegisteredEventHandler? _windowRegisteredHandler;

    private string _defaultLocation = null!;
    private bool _reuseTabs = true;
    private bool _isForcingTabs;
    public bool IsHookActive => _isForcingTabs;
    public event Action? OnShellInitialized;

    public ExplorerWatcher()
    {
        if (_instanceRunning)
            throw new InvalidOperationException("Only one instance of ExplorerWatcher is allowed at a time.");
        _instanceRunning = true;

        _processWatcher = new ProcessWatcher("explorer", fullScanProbe: HasShellProcessChanged);
        _processWatcher.ProcessTerminated += OnExplorerProcessTerminated;
        StartExplorerProcessCheck();
    }

    public void StartHook()
    {
        if (_isForcingTabs) return;
        _isForcingTabs = true;
    }

    public void StopHook()
    {
        if (!_isForcingTabs) return;
        _isForcingTabs = false;
    }
    public void SetReuseTabs(bool reuseTabs) => _reuseTabs = reuseTabs;

    /// <summary>
    /// Applies a live change to the "restore folders from last session" setting: attaches
    /// navigation tracking to already-open tabs when turned on, or detaches it and clears any
    /// stored session snapshot when turned off.
    /// </summary>
    public void SetRememberOpenFolders(bool enabled)
    {
        var entries = SnapshotWindowEntries();
        if (enabled)
        {
            foreach (var (window, info) in entries)
                AttachNavigationTracking(window, info);
            return;
        }

        foreach (var (window, info) in entries)
            DetachNavigationTracking(window, info);

        lock (_sessionLock)
        {
            _recentSessionClosed.Clear();
            _sessionToRestore.Clear();
        }

        if (SettingsManager.SessionWindows != null)
            SettingsManager.SessionWindows = null;
    }

    public void ClearClosedWindows()
    {
        lock (_closedWindowsLock)
            _closedWindows.Clear();
    }

    public IReadOnlyCollection<WindowRecord> GetWindows()
    {
        var result = new List<WindowRecord>();

        // Snapshot the keys inside the lock, then collect the data outside of it. Reading a
        // location is a COM round trip into explorer.exe per window, and holding the entry lock
        // for that long stalled the new-window registration path.
        InternetExplorer[] openWindows;
        lock (_windowEntryDictLock)
            openWindows = [.. _windowEntryDict.Keys];

        foreach (var ie in openWindows)
        {
            try
            {
                var location = GetLocation(ie);
                if (string.IsNullOrWhiteSpace(location)) continue;
                result.Add(new WindowRecord(location, new IntPtr(ie.HWND), GetSelectedItems(ie), ie.LocationName));
            }
            catch
            {
                // The window can be gone by the time its details are read.
            }
        }

        // Add closed windows in reverse order (last closed on top)
        lock (_closedWindowsLock)
            result.AddRange(_closedWindows.AsEnumerable().Reverse());

        return result.GroupBy(w => w.Location).Select(g => g.First()).ToList();
    }

    public async Task SwitchTo(string location, nint windowHandle = 0, string[]? selectedItems = null, bool asTab = true, bool duplicate = false)
    {
        var windowToOpen = new WindowRecord(location, windowHandle, selectedItems);
        if (!asTab)
        {
            await OpenNewWindowWithSelection(windowToOpen);
            return;
        }

        await OpenTabNavigateWithSelection(windowToOpen, windowHandle, duplicate, true);
    }
    
    public nint SearchForTab(string targetPath)
    {
        var comparer = _shellPathComparer;
        if (comparer == null || string.IsNullOrWhiteSpace(targetPath)) return 0;

        nint targetPidl = 0;
        try
        {
            targetPidl = comparer.GetPidlFromPath(targetPath);
            if (targetPidl == 0) return 0;

            var candidates = new List<(InternetExplorer Window, string? Location, nint TabHandle)>();
            lock (_windowEntryDictLock)
            {
                foreach (var (window, windowInfo, tabHandle) in _windowEntryDict)
                {
                    // Make sure it is not the newly created window
                    if (!Helper.IsTimeUp(windowInfo.CreatedAt, 2_000) || !tabHandle.HasValue || tabHandle.Value == 0)
                        continue;

                    candidates.Add((window, windowInfo.Location, tabHandle.Value));
                }
            }

            foreach (var (window, cachedLocation, tabHandle) in candidates)
            {
                string comparePath;
                try
                {
                    comparePath = cachedLocation ?? GetLocation(window);
                }
                catch
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(comparePath)) continue;

                if (comparer.IsEquivalent(targetPath, comparePath, targetPidl))
                    return tabHandle;
            }

            return 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            if (targetPidl != 0)
                Marshal.FreeCoTaskMem(targetPidl);
        }
    }
    public async Task SelectTabByHandle(nint windowHandle, nint tabHandle)
    {
        var tabs = Helper.GetAllExplorerTabs(windowHandle).ToArray();
        if (tabs.Length == 0) return;

        var activeTab = tabs[0];
        for (var i = 0; i < tabs.Length; i++)
        {
            if (activeTab == tabHandle) break;

            SelectTabByIndex(windowHandle, i);

            // ReSharper disable once AccessToModifiedClosure
            activeTab = await Helper.DoUntilConditionAsync(
                () => WinApi.FindWindowEx(windowHandle, 0, "ShellTabWindowClass", null),
                h => h != activeTab);
        }
    }
    public void SelectLastTab(nint windowHandle)
    {
        var count = WinApi.CountWindowsEx("ShellTabWindowClass", windowHandle);
        SelectTabByIndex(windowHandle, count - 1);
    }
    public void SelectTabByIndex(nint windowHandle, int index)
    {
        // Send 0xA221 magic command (CTRL + 1...n)
        WinApi.SendMessage(windowHandle, WinApi.WM_COMMAND, 0xA221, index + 1);
    }
    public async Task RequestToOpenNewTab(nint windowHandle, bool bringToFront = false, bool lockToOpenWindows = true)
    {
        if (bringToFront && windowHandle == 0)
            windowHandle = GetMainWindowHWnd(0);

        if (windowHandle == 0)
        {
            await OpenNewWindowWithSelection(new WindowRecord(string.Empty), lockToOpenWindows);
            return;
        }

        var tabHandle = WinApi.FindWindowEx(windowHandle, 0, "ShellTabWindowClass", null);
        if (tabHandle == 0) return;

        // Send 0xA21B magic command (CTRL + T)
        WinApi.PostMessage(tabHandle, WinApi.WM_COMMAND, 0xA21B, 0);

        if (bringToFront)
            WinApi.RestoreWindowToForeground(windowHandle);
    }
    public async Task Open(string? location, bool asTab, nint windowHandle, int delay = 0)
    {
        if (delay > 0)
            await Task.Delay(delay);

        var normalizedPath = Helper.NormalizeLocation(location ?? string.Empty);
        
        if (normalizedPath.StartsWith("http", StringComparison.OrdinalIgnoreCase) ||
            normalizedPath.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
            System.IO.File.Exists(normalizedPath))
        {
            try
            {
                Helper.BypassWinForegroundRestrictions();
                Process.Start(new ProcessStartInfo(normalizedPath) { UseShellExecute = true });
                return;
            }
            catch
            {
                //
            }
        }
        
        if (!asTab)
        {
            await OpenNewWindowWithSelection(new WindowRecord(normalizedPath));
            return;
        }

        if (string.IsNullOrWhiteSpace(normalizedPath) && !_reuseTabs)
        {
            await RequestToOpenNewTab(windowHandle, bringToFront: true);
            return;
        }

        if (GetTrackedWindowCount() > 0)
        {
            OpenNewTab(windowHandle, normalizedPath);
            return;
        }

        await OpenNewWindowWithSelection(new WindowRecord(normalizedPath));
    }
    public void OpenNewTab(nint windowHandle, string location)
    {
        _ = OpenTabNavigateWithSelection(new WindowRecord(location, windowHandle), windowHandle);
    }
    public async Task DuplicateActiveTab(nint windowHandle, bool asTab)
    {
        var activeTabHandle = GetActiveTabHandle(windowHandle);
        if (activeTabHandle == 0) return;

        var window = GetWindowByTabHandle(activeTabHandle);
        if (window == null) return;

        var location = TryGetCachedLocation(window) ?? GetLocation(window);
        if (string.IsNullOrWhiteSpace(location)) return;
        var selectedItems = GetSelectedItems(window);
        var windowRecord = new WindowRecord(location, windowHandle, selectedItems);

        if (!asTab)
        {
            await OpenNewWindowWithSelection(windowRecord);
            return;
        }

        await OpenTabNavigateWithSelection(windowRecord, windowHandle, isDuplicate: true);
    }
    public async Task ReopenClosedTab(bool asTab, nint windowHandle = 0)
    {
        WindowRecord? closedWindow;
        lock (_closedWindowsLock)
        {
            closedWindow = _closedWindows.LastOrDefault(w => !IsDefaultLocation(w.Location));
            if (closedWindow == null) return;
            _closedWindows.Remove(closedWindow);
        }

        if (!asTab)
        {
            closedWindow.CreatedAt = Environment.TickCount;
            await OpenNewWindowWithSelection(closedWindow);
            return;
        }

        await OpenTabNavigateWithSelection(closedWindow, windowHandle);
    }
    public async Task DetachCurrentTab(nint windowHandle)
    {
        if (WinApi.CountWindowsEx("ShellTabWindowClass", windowHandle, 2) < 2)
            return;

        var activeTabHandle = GetActiveTabHandle(windowHandle);
        if (activeTabHandle == 0) return;

        var window = GetWindowByTabHandle(activeTabHandle);
        if (window == null) return;

        var location = TryGetCachedLocation(window) ?? GetLocation(window);
        if (string.IsNullOrWhiteSpace(location)) return;
        var selectedItems = GetSelectedItems(window);
        var windowRecord = new WindowRecord(location, windowHandle, selectedItems);

        // Send 0xA021 magic command (CTRL + W)
        WinApi.SendMessage(activeTabHandle, WinApi.WM_COMMAND, 0xA021, 1);

        await OpenNewWindowWithSelection(windowRecord);
    }
    public void SetTargetWindow(nint windowHandle)
    {
        if (Helper.IsFileExplorerWindow(windowHandle))
            _mainWindowHandle = windowHandle;
    }
    public void NavigateBackForward(nint windowHandle, bool isForward)
    {
        var activeTabHandle = GetActiveTabHandle(windowHandle);
        if (activeTabHandle == 0) return;

        var window = GetWindowByTabHandle(activeTabHandle);
        try
        {
            if (isForward) window?.GoForward();
            else window?.GoBack();
        }
        catch
        {
            // Will throw if there is no further history
        }
    }

    private void PreventWindowHiding(nint hWnd)
    {
        if (_processedHWnds.TryAdd(hWnd, 0))
        {
            // Schedule removal after a short delay
            _ = Task.Delay(7_000).ContinueWith(t => _processedHWnds.TryRemove(hWnd, out _), TaskScheduler.Default);
        }
    }
    private void OnWindowShown(nint hWinEventHook, uint eventType, nint hWnd, int idObject, int idChild, uint dwEventThread, uint dWmsEventTime)
    {
        if (!_isForcingTabs || idObject != 0 || idChild != 0) return;
        
        // Check if the hWnd was processed by OnShellWindowRegistered
        if (_processedHWnds.TryRemove(hWnd, out _)) return;
        
        if (!WinApi.IsWindowHasClassName(hWnd, "CabinetWClass")) return;

        if (GetTrackedWindowCount() < 2 || Helper.IsCtrlShiftDown()) return;
        Helper.HideWindow(hWnd, SettingsManager.HaveThemeIssue);
    }
    private InternetExplorer? GetRecentlyCreatedWindow(out WindowInfo? windowInfo)
    {
        // When a new window is registered, it's typically the last in the collection
        var count = _shellWindows.Count;
        for (var i = count - 1; i >= 0; i--)
        {
            if (_shellWindows.Item(i) is not InternetExplorer window) continue;

            lock (_windowEntryDictLock)
            {
                // ContainsPrimary is an O(1) hash lookup. Keys.Contains was a linear scan of the
                // whole collection and ran once per window on every polling iteration.
                if (_windowEntryDict.ContainsPrimary(window)) continue;
                if (window.GetProperty("seenBefore") is not null) continue;
                window.PutProperty("seenBefore", true);

                windowInfo = new WindowInfo();
                _windowEntryDict.Add(window, windowInfo);

                if (_windowEntryDict.Count == 1)
                    _mainWindowHandle = new IntPtr(window.HWND);

                return window;
            }
        }

        windowInfo = null;
        return null;
    }
    private async void OnShellWindowRegistered(int __)
    {
        var showAgain = true;
        nint hWnd = 0;
        try
        {
            var shouldOpenAsWindow = Helper.IsCtrlShiftDown();

            WindowInfo windowInfo = null!;
            var window = await Helper.DoUntilNotDefaultAsync(() => GetRecentlyCreatedWindow(out windowInfo!), 2_500, 70);
            if (window == null) return;

            _ = GetTabHandle(window);

            hWnd = new IntPtr(window.HWND);
            
            if (shouldOpenAsWindow)
            {
                PreventWindowHiding(hWnd);
                HookWindowEvents(window, windowInfo);
                return;
            }
            
            var location = GetLocation(window);

            //Control Panel
            if (location.StartsWith("shell:::{26EE0668-A00A-44D7-9371-BEB064C98683}"))
            {
                PreventWindowHiding(hWnd);
                RemoveWindowAndUnhookEvents(window, windowInfo);
                return;
            }

            // Check if this is a single tab window and there are other windows
            var shouldReopenAsTab = (_isForcingTabs || _reuseTabs) &&
                                    GetTrackedWindowCount() > 1 &&
                                    hWnd != _mainWindowHandle &&
                                    WinApi.CountWindowsEx("ShellTabWindowClass", hWnd, 2) == 1;

            if (shouldReopenAsTab)
                Helper.HideWindow(hWnd, SettingsManager.HaveThemeIssue);
            else
                PreventWindowHiding(hWnd);

            // Check if it is a detached tab
            var isRecentlyClosed = TryGetRecentlyClosedWindow(location, out var closedWindow);
            if (isRecentlyClosed)
                SelectItems(window, closedWindow!.SelectedItems);

            shouldReopenAsTab = shouldReopenAsTab && !isRecentlyClosed;

            if (shouldReopenAsTab)
            {
                showAgain = false;

                _ = OpenTabNavigateWithSelection(new WindowRecord(location, hWnd, GetSelectedItems(window)), _mainWindowHandle);

                window.Quit();
                RemoveWindowAndUnhookEvents(window, windowInfo);
                return;
            }

            // OnQuit might fire after ShellWindowRegistered in case of reattached tab (and there were selected files)
            if (!isRecentlyClosed)
            {
                isRecentlyClosed = await Helper.DoUntilNotDefaultAsync(() => TryGetRecentlyClosedWindow(location, out closedWindow), 700, 50);
                if (isRecentlyClosed)
                    SelectItems(window, closedWindow!.SelectedItems);
            }

            HookWindowEvents(window, windowInfo);
        }
        catch {/**/}
        finally
        {
            // hWnd stays 0 when the window could not be identified. There is nothing to restore in
            // that case, yet the old code still polled ShowWindow on an invalid handle for 1.5 s.
            if (showAgain && hWnd != 0)
            {
                await Helper.DoUntilNotDefaultAsync(() => Helper.ShowWindow(hWnd, removeCache: false), 1_500, 200);

                if (!SettingsManager.HaveThemeIssue)
                    Helper.UpdateWindowLayered(hWnd, remove: true);

                // OnWindowShown might fire after ShellWindowRegistered and hide it again, keep the cache, wait a bit, then remove it.
                _ = Task.Delay(3000).ContinueWith(t => Helper.HiddenWindows.TryRemove(hWnd, out _), TaskScheduler.Default);
            }
        }
    }
    private void HookWindowEvents(InternetExplorer window, WindowInfo windowInfo)
    {
        // Create strongly-typed handlers so we can remove them later
        windowInfo.OnQuitHandler = () =>
        {
            try
            {
                nint hostHwnd = 0;
                try { hostHwnd = new IntPtr(window.HWND); }
                catch { /* window may already be tearing down */ }

                var location = windowInfo.Location;
                if (string.IsNullOrWhiteSpace(location))
                {
                    try { location = GetLocation(window); }
                    catch { /* ignored */ }
                }

                var locationName = windowInfo.Name;
                if (string.IsNullOrWhiteSpace(locationName))
                {
                    try { locationName = window.LocationName; }
                    catch { /* ignored */ }
                }

                var isMergingSource = hostHwnd != 0 && _mergingSourceWindows.ContainsKey(hostHwnd);

                if (!isMergingSource && !string.IsNullOrWhiteSpace(location))
                {
                    var windowRecord = new WindowRecord(location!, hostHwnd, name: locationName ?? string.Empty);

                    // Home, This PC, etc are excluded from selection capture and session snapshots.
                    if (!IsDefaultLocation(location))
                    {
                        try { windowRecord.SelectedItems = GetSelectedItems(window); }
                        catch { /* ignored */ }

                        TrackSessionWindow(windowRecord);
                    }

                    lock (_closedWindowsLock) _closedWindows.Add(windowRecord);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error handling window quit: {ex.Message}");
            }
            finally
            {
                RemoveWindowAndUnhookEvents(window, windowInfo);

                // Closing the last window ends the Explorer session: snapshot the burst of folders
                // that just closed, without wiping the in-memory recently-closed list so ReopenClosed
                // still works immediately afterwards.
                if (IsWindowEntryDictEmpty())
                    SaveSessionSnapshotOnAllClosed();
            }
        };

        try
        {
            // Subscribe
            window.OnQuit += windowInfo.OnQuitHandler;
            if (SettingsManager.RememberOpenFolders)
                AttachNavigationTracking(window, windowInfo);

            // Make sure the window is still alive (User might have closed it immediately after opening it)
            _ = window.HWND;
        }
        catch
        {
            RemoveWindowAndUnhookEvents(window, windowInfo);
        }
    }

    private void AttachNavigationTracking(InternetExplorer window, WindowInfo windowInfo)
    {
        lock (windowInfo)
        {
            if (windowInfo.OnNavigateHandler != null) return;

            DWebBrowserEvents2_NavigateComplete2EventHandler handler = (object _, ref object _) =>
            {
                try
                {
                    windowInfo.Location = GetLocation(window);
                    windowInfo.Name = window.LocationName;
                }
                catch
                {
                    // Window can close mid-navigation.
                }
            };

            try
            {
                windowInfo.Location = GetLocation(window);
                windowInfo.Name = window.LocationName;
                window.NavigateComplete2 += handler;
                windowInfo.OnNavigateHandler = handler;
            }
            catch
            {
                // Window can disappear before tracking is attached.
            }
        }
    }

    private static void DetachNavigationTracking(InternetExplorer window, WindowInfo windowInfo)
    {
        DWebBrowserEvents2_NavigateComplete2EventHandler? handler;
        lock (windowInfo)
        {
            handler = windowInfo.OnNavigateHandler;
            windowInfo.OnNavigateHandler = null;
        }

        if (handler == null) return;

        try
        {
            window.NavigateComplete2 -= handler;
        }
        catch
        {
            // Ignore COM teardown failures.
        }
    }

    private void RemoveWindowAndUnhookEvents(InternetExplorer window, WindowInfo windowInfo)
    {
        // Only the caller that actually removes the entry from the dictionary unhooks and releases
        // the COM reference. This guarantees a window cannot be double-released when OnQuit races
        // with DisposeShellObjects or explorer.exe termination.
        bool removed;
        lock (_windowEntryDictLock)
            removed = _windowEntryDict.Remove(window);

        if (!removed) return;

        ReleaseTrackedWindow(window, windowInfo);
    }

    private static void ReleaseTrackedWindow(InternetExplorer window, WindowInfo windowInfo)
    {
        DetachNavigationTracking(window, windowInfo);

        DWebBrowserEvents2_OnQuitEventHandler? quitHandler;
        lock (windowInfo)
        {
            quitHandler = windowInfo.OnQuitHandler;
            windowInfo.OnQuitHandler = null;
        }
        if (quitHandler != null)
        {
            try
            {
                window.OnQuit -= quitHandler;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to unsubscribe from a window's OnQuit event: {ex.Message}");
            }
        }

        try
        {
            Marshal.ReleaseComObject(window);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to release an InternetExplorer COM object: {ex.Message}");
        }
    }

    /// <summary>
    /// Offers to reopen the folders that were open when the last session ended. Called once, right
    /// after the shell has been initialised, so the question appears at startup instead of waiting
    /// for the user to open a window first. Returns true if the user chose to restore.
    /// </summary>
    private async Task<bool> RestoreLastSessionAsync()
    {
        List<WindowRecord> pending;
        lock (_sessionLock)
        {
            if (_sessionToRestore.Count == 0) return false;

            pending = [.. _sessionToRestore];
            _sessionToRestore.Clear();
        }

        var accepted = await ShowRestorePromptAsync() == MessageBoxResult.Yes;

        // The snapshot has now been offered. It is written again on exit, on logoff and when the last
        // window closes, so clearing it here does not lose anything.
        SettingsManager.SessionWindows = null;
        SettingsManager.FlushSettings();

        if (!accepted) return false;

        // If no File Explorer window is open yet, open the first folder and wait for its host
        // window and initial tab to appear before opening the remaining folders as tabs. Without
        // waiting, records without selected items return immediately after ShellExecute and the
        // loop races to spawn multiple competing windows.
        var targetWindow = GetMainWindowHWnd(0);
        var startIndex = 0;

        if (targetWindow == 0 && pending.Count > 0)
        {
            pending[0].CreatedAt = Environment.TickCount;
            targetWindow = await OpenNewWindowWithSelection(pending[0], waitForWindow: true);
            if (targetWindow != 0)
            {
                _mainWindowHandle = targetWindow;
                await Helper.DoUntilNotDefaultAsync(
                    () => WinApi.FindWindowEx(targetWindow, 0, "ShellTabWindowClass", null),
                    3_000, 50);
            }
            startIndex = 1;
        }

        for (var i = startIndex; i < pending.Count; i++)
        {
            await OpenTabNavigateWithSelection(pending[i], targetWindow);
            if (targetWindow == 0)
                targetWindow = GetMainWindowHWnd(0);
        }

        return true;
    }

    /// <summary>
    /// Shows the "restore" question on the WPF dispatcher thread. Asking from a worker thread used to
    /// create the dialog on the dedicated STA thread, where it could end up behind other windows.
    /// </summary>
    private static Task<MessageBoxResult> ShowRestorePromptAsync()
    {
        static MessageBoxResult Ask() => CustomMessageBox.Show(
            LocalizationManager.Get("L_Msg_RestoreWindows"),
            LocalizationManager.Get("L_App_Title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        var dispatcher = Application.Current?.Dispatcher;

        if (dispatcher == null)
        {
            try { return Task.FromResult(Ask()); }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to ask about restoring the session: {ex.Message}");
                return Task.FromResult(MessageBoxResult.No);
            }
        }

        if (dispatcher.CheckAccess()) return Task.FromResult(Ask());

        var tcs = new TaskCompletionSource<MessageBoxResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        dispatcher.BeginInvoke(new Action(() =>
        {
            try { tcs.TrySetResult(Ask()); }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to ask about restoring the session: {ex.Message}");
                tcs.TrySetResult(MessageBoxResult.No);
            }
        }));

        return tcs.Task;
    }

    /// <summary>
    /// Startup either recreates the previous session (with the user's consent) or merges whatever is
    /// already open. If the user declines restoring the previous session, still merge already-open
    /// windows as configured.
    /// </summary>
    private async Task HandleStartupAsync()
    {
        var hasSession = false;
        lock (_sessionLock) hasSession = _sessionToRestore.Count > 0;

        if (hasSession && await RestoreLastSessionAsync())
            return;

        await MergeOpenWindowsOnStartupAsync();
    }
    /// <summary>
    /// Merges the File Explorer windows that were already open when the application started into a
    /// single window, so that a desktop full of folder windows becomes one window with tabs.
    /// </summary>
    private async Task MergeOpenWindowsOnStartupAsync()
    {
        if (!SettingsManager.MergeOpenWindowsOnStartup) return;

        try
        {
            // Explorer restores its own windows during the first seconds after logon, so take stock
            // of them a moment later instead of racing it.
            await Task.Delay(1_200);

            // Snapshot the tracked tabs together with the window that hosts them.
            var groups = new Dictionary<nint, List<WindowRecord>>();
            var incompleteHosts = new HashSet<nint>();

            var entries = SnapshotWindowEntries();

            foreach (var (window, _) in entries)
            {
                nint hostWindow = 0;
                string location, name;
                string[]? selectedItems;

                try
                {
                    hostWindow = ResolveHostWindow(window);
                    location = GetLocation(window);
                    name = window.LocationName;
                    selectedItems = GetSelectedItems(window);
                }
                catch (Exception ex)
                {
                    // A window can disappear or fail COM while we are looking at it. Mark its host
                    // incomplete so we never close a source window whose tabs were not all captured.
                    if (hostWindow != 0) incompleteHosts.Add(hostWindow);
                    Debug.WriteLine($"Skipping a window while merging: {ex.Message}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(location))
                {
                    if (hostWindow != 0) incompleteHosts.Add(hostWindow);
                    continue;
                }

                if (!groups.TryGetValue(hostWindow, out var records))
                {
                    records = [];
                    groups[hostWindow] = records;
                }

                records.Add(new WindowRecord(location, hostWindow, selectedItems, name));
            }

            if (groups.Count < 2) return;

            // Keep the window that already hosts the most tabs, so the largest group stays put.
            var target = groups.OrderByDescending(pair => pair.Value.Count).First().Key;
            if (!Helper.IsFileExplorerWindow(target)) target = GetMainWindowHWnd(0);
            if (target == 0) return;

            var movedAny = false;

            // KeyValuePair.Deconstruct does not exist on net481, hence the explicit members.
            foreach (var group in groups)
            {
                if (group.Key == target) continue;
                if (incompleteHosts.Contains(group.Key))
                {
                    Debug.WriteLine($"Skipping source window 0x{group.Key:X}: at least one tab could not be read.");
                    continue;
                }
                if (await MoveTabsIntoWindow(group.Key, group.Value, target)) movedAny = true;
            }

            if (movedAny) WinApi.RestoreWindowToForeground(target);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to merge the open windows: {ex.Message}");
        }
    }

    /// <summary>
    /// Re-opens every tab of <paramref name="source"/> in <paramref name="target"/>, then closes the
    /// source window. Returns false - and leaves the source window alone - when any tab was not
    /// captured or could not be moved, so closing a window can never lose a folder.
    /// </summary>
    private async Task<bool> MoveTabsIntoWindow(nint source, List<WindowRecord> records, nint target)
    {
        var sourceTabCount = WinApi.CountWindowsEx("ShellTabWindowClass", source);
        if (sourceTabCount <= 0 || records.Count < sourceTabCount)
        {
            Debug.WriteLine($"Skipping source window 0x{source:X}: captured {records.Count} of {sourceTabCount} tabs.");
            return false;
        }

        var tabsBefore = WinApi.CountWindowsEx("ShellTabWindowClass", target);

        foreach (var record in records)
            await OpenTabNavigateWithSelection(record, target, avoidTabReuse: true);

        var added = WinApi.CountWindowsEx("ShellTabWindowClass", target) - tabsBefore;
        if (added < sourceTabCount)
        {
            Debug.WriteLine($"Not closing the source window: expected {sourceTabCount} new tabs, got {added}.");
            return false;
        }

        _mergingSourceWindows.TryAdd(source, 0);
        _ = Task.Delay(5_000).ContinueWith(t => _mergingSourceWindows.TryRemove(source, out _), TaskScheduler.Default);
        WinApi.PostMessage(source, WinApi.WM_CLOSE, 0, 0);
        return true;
    }

    private async Task<nint> OpenNewWindowWithSelection(WindowRecord windowToOpen, bool duplicate = true, bool lockToOpenWindows = true, bool waitForWindow = false)
    {
        if (lockToOpenWindows)
            await _toOpenWindowsLock.WaitAsync();

        try
        {
            lock (_closedWindowsLock)
                _closedWindows.Add(windowToOpen);

            var hasSelection = windowToOpen.SelectedItems?.Length > 0;
            var shouldWait = hasSelection || waitForWindow;

            nint[]? currentWindows = null;
            if (shouldWait)
                currentWindows = Helper.GetAllExplorerWindows().ToArray();

            Helper.BypassWinForegroundRestrictions();

            var location = string.IsNullOrWhiteSpace(windowToOpen.Location) ? _defaultLocation : windowToOpen.Location;
            await RunInStaThread(() =>
            {
                Shell? shell = null;
                try
                {
                    shell = new Shell();
                    shell.ShellExecute(location, "", "", duplicate ? "opennewwindow" : "open");
                }
                finally
                {
                    if (shell != null)
                        Marshal.ReleaseComObject(shell);
                }
            });

            if (!shouldWait) return 0;

            var newWindowHandle = await Helper.ListenForNewExplorerWindowAsync(currentWindows ?? [], waitForWindow ? 5_000 : 1_000);
            if (newWindowHandle == 0) return 0;

            if (hasSelection)
            {
                var window = FindTrackedWindowByHwnd(newWindowHandle);
                if (window != null)
                    SelectItems(window, windowToOpen.SelectedItems);
            }

            return newWindowHandle;
        }
        finally
        {
            if (lockToOpenWindows)
                _toOpenWindowsLock.Release();
        }
    }
    private async Task OpenTabNavigateWithSelection(WindowRecord windowToOpen, nint windowHandle = 0, bool isDuplicate = false, bool forceTabReuse = false, bool avoidTabReuse = false)
    {
        await _toOpenWindowsLock.WaitAsync();
        try
        {
            // avoidTabReuse is set when merging windows: switching to the tab that is about to be
            // closed with its window would silently lose that folder.
            if (!avoidTabReuse && (_reuseTabs || forceTabReuse) && !isDuplicate && GetTrackedWindowCount() > 0)
            {
                var existingTab = SearchForTab(windowToOpen.Location);
                if (existingTab != 0)
                {
                    windowHandle = WinApi.GetParent(existingTab);
                    await SelectTabByHandle(windowHandle, existingTab);
                    WinApi.RestoreWindowToForeground(windowHandle);
                    return;
                }
            }

            // Get the main window
            var mainWindowHWnd = Helper.IsFileExplorerWindow(windowHandle)
                ? windowHandle
                : GetMainWindowHWnd(windowToOpen.Handle);

            if (mainWindowHWnd == 0)
            {
                await OpenNewWindowWithSelection(windowToOpen, lockToOpenWindows: false);
                return;
            }

            // Store the current tabs
            var currentTabs = Helper.GetAllExplorerTabs(mainWindowHWnd).ToArray();

            // Request to open a new tab
            await RequestToOpenNewTab(mainWindowHWnd, lockToOpenWindows: false);

            // Wait for the new tab
            var newTabHandle = await Helper.ListenForNewExplorerTabAsync(mainWindowHWnd, currentTabs, 2_000);
            if (newTabHandle == 0) return;

            // Get the window object
            var window = await Helper.DoUntilNotDefaultAsync(() => GetWindowByTabHandle(newTabHandle), 2_000, 50);
            if (window == null) return;

            // Nothing to apply after navigation: do not wait for the navigation to finish.
            // The completion wait below can hold this method - and the tab-creation lock with it -
            // for up to five seconds, which used to delay every folder opened meanwhile.
            if (windowToOpen.SelectedItems is not { Length: > 0 })
            {
                await Navigate(window, windowToOpen.Location);
                WinApi.RestoreWindowToForeground(mainWindowHWnd);
                return;
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            DWebBrowserEvents2_NavigateComplete2EventHandler navigateHandler = null!;
            navigateHandler = (object _, ref object _) =>
            {
                try { window.NavigateComplete2 -= navigateHandler; } catch { /* ignored */ }
                tcs.TrySetResult(true);
                SelectItems(window, windowToOpen.SelectedItems);
            };

            window.NavigateComplete2 += navigateHandler;
            try
            {
                await Navigate(window, windowToOpen.Location);
                WinApi.RestoreWindowToForeground(mainWindowHWnd);
                await Task.WhenAny(tcs.Task, Task.Delay(5000));
            }
            catch
            {
                tcs.TrySetResult(false);
            }
            finally
            {
                // Always detach the temporary handler if navigation timed out or threw, so it
                // cannot leak or fire later when the user navigates elsewhere in the same tab.
                if (!tcs.Task.IsCompleted)
                {
                    try { window.NavigateComplete2 -= navigateHandler; } catch { /* ignored */ }
                }
            }
        }
        finally
        {
            _toOpenWindowsLock.Release();
        }
    }
    private bool TryGetRecentlyClosedWindow(string location, out WindowRecord? closedWindow, int maxAge = 2_000)
    {
        var comparer = _shellPathComparer;
        if (comparer == null || string.IsNullOrWhiteSpace(location))
        {
            closedWindow = null;
            return false;
        }

        nint targetPidl = 0;
        try
        {
            targetPidl = comparer.GetPidlFromPath(location);
            lock (_closedWindowsLock)
            {
                var now = Environment.TickCount;
                for (var i = _closedWindows.Count - 1; i >= 0; i--)
                {
                    var record = _closedWindows[i];
                    if ((uint)unchecked(now - (int)record.CreatedAt) > (uint)maxAge) break;
                    if (!comparer.IsEquivalent(location, record.Location, targetPidl)) continue;
                    _closedWindows.RemoveAt(i);
                    closedWindow = record;
                    return true;
                }
            }
            closedWindow = null;
            return false;
        }
        catch
        {
            closedWindow = null;
            return false;
        }
        finally
        {
            if (targetPidl != 0)
                Marshal.FreeCoTaskMem(targetPidl);
        }
    }
    private nint GetMainWindowHWnd(nint otherThan)
    {
        if (Helper.IsFileExplorerWindow(_mainWindowHandle))
            return _mainWindowHandle;

        // Get another handle other than the newly created one. (In case if it is still alive.)
        // Single pass: the previous LINQ version materialised the window list twice (Reverse +
        // OrderByDescending) and re-enumerated every window's tabs with a full iterator pipeline.
        // Ties keep the later window, which is the last one in the z-index just like before.
        nint best = 0;
        var bestTabCount = -1;

        foreach (var hWnd in WinApi.FindAllWindowsEx("CabinetWClass"))
        {
            if (hWnd == otherThan) continue;

            var tabCount = WinApi.CountWindowsEx("ShellTabWindowClass", hWnd);
            if (tabCount < bestTabCount) continue;

            bestTabCount = tabCount; // The one with the most tabs first
            best = hWnd;
        }

        _mainWindowHandle = best;

        if (_mainWindowHandle != 0) return _mainWindowHandle;

        return Helper.IsFileExplorerWindow(otherThan) ? otherThan : 0;
    }
    private Task<nint> GetTabHandle(InternetExplorer window)
    {
        lock (_windowEntryDictLock)
        {
            if (_windowEntryDict.TryGetValue(window, out WindowEntry entry) && entry.OptionalKey is { } handle and > 0)
                return Task.FromResult(handle);
        }

        // Schedule the operation on STA
        return RunInStaThread(() =>
        {
            // ReSharper disable once SuspiciousTypeConversion.Global
            if (window is not Interop.IServiceProvider sp) return 0;

            sp.QueryService(ref _shellBrowserGuid, ref _shellBrowserGuid, out var shellBrowser);
            if (shellBrowser == null) return 0;

            try
            {
                shellBrowser.GetWindow(out var hWnd);
                if (hWnd == 0) return 0;

                lock (_windowEntryDictLock)
                {
                    if (_windowEntryDict.ContainsPrimary(window))
                    {
                        try
                        {
                            _windowEntryDict.UpdateOptionalKey(window, hWnd);
                        }
                        catch (ArgumentException)
                        {
                            // The handle is already claimed by another entry. This call is fire-and-forget,
                            // so letting the exception escape produced unobserved task failures.
                        }
                    }
                }

                return hWnd;
            }
            finally
            {
                Marshal.ReleaseComObject(shellBrowser);
            }
        });
    }
    private static nint GetActiveTabHandle(nint windowHandle)
    {
        // Active tab always at the top of the z-index
        return WinApi.FindWindowEx(windowHandle, 0, "ShellTabWindowClass", null);
    }
    private InternetExplorer? GetWindowByTabHandle(nint tabHandle)
    {
        if (tabHandle == 0) return null;
        lock (_windowEntryDictLock)
            return _windowEntryDict.TryGetValue(tabHandle, out InternetExplorer? foundWindow) ? foundWindow : null;
    }
    private static string[]? GetSelectedItems(InternetExplorer window)
    {
        try
        {
            if (window.Document is not ShellFolderView view) return null;
            var selectedItems = view.SelectedItems();
            if (selectedItems == null) return null;
            var count = selectedItems.Count;
            if (count == 0) return null;

            var result = new string[count];
            for (var i = 0; i < count; i++)
            {
                result[i] = selectedItems.Item(i).Name;
            }

            return result;
        }
        catch
        {
            return null;
        }
    }
    private static void SelectItems(InternetExplorer window, string[]? names)
    {
        if (names == null || names.Length == 0) return;

        try
        {
            if (window.Document is not ShellFolderView document) return;

            for (var i = 0; i < names.Length; i++)
            {
                var name = names[i];
                object item = document.Folder.ParseName(name);
                if (item == null) continue;
                document.SelectItem(ref item, 1);
            }
        }
        catch
        {
            // Target items may no longer exist or the view may have navigated away.
        }
    }
    private static string GetLocation(InternetExplorer window)
    {
        var path = window.LocationURL;
        if (!string.IsNullOrWhiteSpace(path)) return Helper.NormalizeLocation(path);

        // Recycle Bin, This PC, etc. Non-folder views (or mid-navigation) may have a null or
        // non-ShellFolderView Document, so guard instead of force-dereferencing.
        if (window.Document is ShellFolderView { Folder: Folder2 folder })
        {
            path = folder.Self?.Path;
            if (!string.IsNullOrWhiteSpace(path))
                return Helper.NormalizeLocation(path!);
        }

        return string.Empty;
    }
    private async Task Navigate(InternetExplorer window, string path)
    {
        if (!path.Contains("#") && !path.Contains("%23"))
        {
            window.Navigate2(path);
            return;
        }

        var folder = await RunInStaThread(() =>
        {
            Shell? shell = null;
            Folder? folder;
            try
            {
                shell = new Shell();
                folder = shell.NameSpace(path);
            }
            finally
            {
                if (shell != null)
                    Marshal.ReleaseComObject(shell);
            }
            return folder;
        });

        try
        {
            if (folder != null)
                window.Navigate2(folder);
        }
        finally
        {
            if (folder != null)
                Marshal.ReleaseComObject(folder);
        }
    }
    private Task RunInStaThread(Action action, TaskCreationOptions tco = default, CancellationToken ct = default)
    {
        var scheduler = _staTaskScheduler;
        if (scheduler == null || _disposed) return Task.CompletedTask;

        try
        {
            return Task.Factory.StartNew(action, ct, tco, scheduler);
        }
        catch (Exception ex) when (ex is TaskSchedulerException or ObjectDisposedException or InvalidOperationException)
        {
            return Task.CompletedTask;
        }
    }
    private Task<T?> RunInStaThread<T>(Func<T?> action, TaskCreationOptions tco = default, CancellationToken ct = default)
    {
        var scheduler = _staTaskScheduler;
        if (scheduler == null || _disposed) return Task.FromResult<T?>(default);

        try
        {
            return Task.Factory.StartNew(action, ct, tco, scheduler);
        }
        catch (Exception ex) when (ex is TaskSchedulerException or ObjectDisposedException or InvalidOperationException)
        {
            return Task.FromResult<T?>(default);
        }
    }
    
    private void StartExplorerProcessCheck() => _explorerCheckTimer = new Timer(CheckForMainExplorer, null, 0, 1000);
    private void CheckForMainExplorer(object? state)
    {
        if (!Helper.TryGetMainExplorerProcessId(out var explorerProcessId)) return;
        
        _explorerCheckTimer?.Dispose();
        _explorerCheckTimer = null;
        
        lock (_processLock)
        {
            if (_mainExplorerProcessId != 0) return;
            
            _mainExplorerProcessId = explorerProcessId;
            InitializeShellObjects();
            OnShellInitialized?.Invoke();

            // Only on the first start of the application - not after an explorer.exe restart, where
            // restoring or merging would be an unexpected side effect.
            if (!_startupHandled)
            {
                _startupHandled = true;
                _ = HandleStartupAsync();
            }
        }
    }
    private void OnExplorerProcessTerminated(object? s, ProcessEventArgs e)
    {
        // Main explorer.exe process (_shellWindows must be restarted)
        lock (_processLock)
        {
            if (e.ProcessId == _mainExplorerProcessId)
            {
                _mainExplorerProcessId = 0;
                DisposeShellObjects();
                StartExplorerProcessCheck();
                return;
            }
        }
        
        // Other explorer.exe processes
        var deadWindows = new List<(InternetExplorer Window, WindowInfo Info)>();
        var entries = SnapshotWindowEntries();
        if (entries.Count == 0) return;

        foreach (var (window, info) in entries)
        {
            try
            {
                _ = window.HWND;
            }
            catch
            {
                deadWindows.Add((window, info));
            }
        }

        foreach (var (window, info) in deadWindows)
        {
            bool removed;
            lock (_windowEntryDictLock)
                removed = _windowEntryDict.Remove(window);

            if (!removed) continue;

            if (!string.IsNullOrWhiteSpace(info.Location))
            {
                var record = new WindowRecord(info.Location!, name: info.Name ?? string.Empty);
                lock (_closedWindowsLock)
                    _closedWindows.Add(record);

                if (!IsDefaultLocation(info.Location))
                    TrackSessionWindow(record);
            }

            ReleaseTrackedWindow(window, info);
        }
    }

    private void InitializeShellObjects()
    {
        _shellPathComparer = new ShellPathComparer();
        _staTaskScheduler = new StaTaskScheduler();
        _shellWindows = new ShellWindows();

        _defaultLocation = Helper.GetDefaultExplorerLocation(_shellPathComparer);
        
        if (SettingsManager.ClosedWindows != null)
            lock (_closedWindowsLock) _closedWindows.AddRange(SettingsManager.ClosedWindows);

        // The folders of the previous session, offered to the user once the startup work runs.
        if (!_startupHandled && SettingsManager.RememberOpenFolders && SettingsManager.SessionWindows is { Length: > 0 } session)
            lock (_sessionLock) _sessionToRestore.AddRange(session);

        // Hook the global "WindowRegistered" event
        _windowRegisteredHandler = OnShellWindowRegistered;
        _shellWindows.WindowRegistered += _windowRegisteredHandler;

        // Hook the global "OBJECT_SHOW" event. WINEVENT_SKIPOWNPROCESS keeps our own windows out of
        // a hook that otherwise fires for every object shown anywhere in the session.
        _eventObjectShowHookCallback = OnWindowShown;
        _eventObjectShowHookId = WinApi.SetWinEventHook(WinApi.EVENT_OBJECT_SHOW, WinApi.EVENT_OBJECT_SHOW, 0, _eventObjectShowHookCallback, 0, 0, WinApi.WINEVENT_SKIPOWNPROCESS);

        // Hook the event handlers for already-open windows
        var count = _shellWindows.Count;
        for (var i = 0; i < count; i++)
        {
            if (_shellWindows.Item(i) is not InternetExplorer window)
                continue;

            WindowInfo windowInfo;
            lock (_windowEntryDictLock)
            {
                if (_windowEntryDict.ContainsPrimary(window)) continue;
                try
                {
                    if (window.GetProperty("seenBefore") is not null) continue;
                    window.PutProperty("seenBefore", true);
                }
                catch
                {
                    continue;
                }

                windowInfo = new WindowInfo();
                _windowEntryDict.Add(window, windowInfo);
            }

            _ = GetTabHandle(window);
            HookWindowEvents(window, windowInfo);
        }

        // Note: the previous implementation cleared the pending restore markers here whenever any
        // window happened to be open at startup. That silently disabled the feature in exactly the
        // case it is useful for, so the snapshot is now offered regardless of what is open.
    }
    private void DisposeShellObjects()
    {
        // Teardown must never be able to take the process down, and it must survive being reached
        // twice: HookManager.Dispose() is invoked from both Application.Exit and SessionEnding.
        //
        // Observed in the field (crash report from a user, Windows event log entry ".NET Runtime"
        // id 1026): on shutdown the process was terminated by an unhandled CLR exception - error
        // code 0xe0434352, which also made Windows report that the app was preventing shutdown. The
        // stack was
        //     ExplorerWatcher.DisposeShellObjects()
        //   -> SHDocVw.ShellWindowsClass.remove_WindowRegistered(...)
        //   -> InvalidCastException: unable to cast __ComObject to IConnectionPoint;
        //      QueryInterface failed with RPC_E_WRONG_THREAD (0x8001010E)
        // i.e. precisely the '_shellWindows.WindowRegistered -= _windowRegisteredHandler' line
        // below. The same code exists unchanged in upstream v2.5.0.
        //
        // The exact COM failure could not be reproduced locally: an out-of-process experiment
        // showed that subscribing from an MTA thread and unsubscribing from an STA thread works on
        // its own, so the trigger is still unknown and probably depends on the COM state of the
        // process during logoff. The fix therefore deliberately does not depend on knowing it -
        // every step is isolated so no teardown failure can escape, while still releasing every COM
        // object. Not unsubscribing is harmless here because this ShellWindows instance is
        // discarded immediately afterwards and recreated on the next shell restart.
        try
        {
            PersistWindowsOnTeardown();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to persist windows during teardown: {ex.Message}");
        }

        // Write it out immediately. On logoff/shutdown Windows kills the process very soon after
        // this point, so the normal debounced save would never reach the disk.
        try
        {
            SettingsManager.FlushSettings();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to flush the session snapshot during teardown: {ex.Message}");
        }

        // Unhook the global "WindowRegistered" event
        if (_windowRegisteredHandler != null && _shellWindows != null)
        {
            try
            {
                _shellWindows.WindowRegistered -= _windowRegisteredHandler;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to unsubscribe from WindowRegistered: {ex.Message}");
            }

            _windowRegisteredHandler = null;
        }

        // Unhook the global "OBJECT_SHOW" event
        if (_eventObjectShowHookCallback != null)
        {
            try
            {
                WinApi.UnhookWinEvent(_eventObjectShowHookId);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to unhook the WinEvent hook: {ex.Message}");
            }

            _eventObjectShowHookCallback = null;
        }

        // Snapshot and clear under the lock so concurrent OnQuit callbacks cannot double-release
        // the same COM objects while we tear them down.
        List<(InternetExplorer Window, WindowInfo Info)> trackedEntries;
        lock (_windowEntryDictLock)
        {
            trackedEntries = new List<(InternetExplorer, WindowInfo)>(_windowEntryDict.Count);
            foreach (var (window, windowInfo) in _windowEntryDict)
                trackedEntries.Add((window, windowInfo));
            _windowEntryDict.Clear();
        }

        foreach (var (window, windowInfo) in trackedEntries)
            ReleaseTrackedWindow(window, windowInfo);

        // Release the ShellWindows COM object
        var shellWindows = _shellWindows;
        _shellWindows = null!;
        if (shellWindows != null)
        {
            try
            {
                Marshal.ReleaseComObject(shellWindows);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to release the ShellWindows COM object: {ex.Message}");
            }
        }

        // Both are null when the shell was never initialised, which happens when the app is closed
        // while explorer.exe is restarting and CheckForMainExplorer has not succeeded yet.
        var shellPathComparer = _shellPathComparer;
        _shellPathComparer = null!;
        try
        {
            shellPathComparer?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to dispose the shell path comparer: {ex.Message}");
        }

        var staTaskScheduler = _staTaskScheduler;
        _staTaskScheduler = null!;
        try
        {
            staTaskScheduler?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to dispose the STA task scheduler: {ex.Message}");
        }
    }

    /// <summary>
    /// Persists the recent close burst when the last Explorer window closes, without clearing the
    /// in-memory recently-closed list (so ReopenClosed continues to work right away).
    /// </summary>
    private void SaveSessionSnapshotOnAllClosed()
    {
        if (SettingsManager.SaveClosedHistory)
        {
            List<WindowRecord> closedSnapshot;
            lock (_closedWindowsLock) closedSnapshot = [.. _closedWindows];
            SettingsManager.ClosedWindows = DistinctByLocation(closedSnapshot, 100);
        }

        if (!SettingsManager.RememberOpenFolders) return;

        var burst = DrainRecentSessionClosed();
        if (burst.Count == 0) return;

        SettingsManager.SessionWindows = DistinctByLocation(burst, MaxSessionWindows);
    }

    private void PersistWindowsOnTeardown()
    {
        // ---- recently closed history ----
        var closedHistory = new List<WindowRecord>();
        lock (_closedWindowsLock)
        {
            if (SettingsManager.SaveClosedHistory) closedHistory.AddRange(_closedWindows);
            _closedWindows.Clear();
        }

        SettingsManager.ClosedWindows = SettingsManager.SaveClosedHistory
            ? DistinctByLocation(closedHistory, 100)
            : [];

        // ---- session snapshot (what to offer on the next start) ----
        if (!SettingsManager.RememberOpenFolders)
        {
            lock (_sessionLock) _recentSessionClosed.Clear();
            if (SettingsManager.SessionWindows != null)
                SettingsManager.SessionWindows = null;
            return;
        }

        var session = new List<WindowRecord>();

        // Still-open windows. Prefer cached Location/Name kept fresh by NavigateComplete2 to avoid
        // unnecessary cross-process COM calls during logoff/shutdown.
        foreach (var (window, info) in SnapshotWindowEntries())
        {
            var location = info.Location;
            var name = info.Name;

            if (string.IsNullOrWhiteSpace(location))
            {
                try
                {
                    location = GetLocation(window);
                    name ??= window.LocationName;
                }
                catch
                {
                    continue;
                }
            }

            if (string.IsNullOrWhiteSpace(location) || IsDefaultLocation(location))
                continue;

            session.Add(new WindowRecord(location!, name: name ?? string.Empty));
        }

        // Include folders closed within the recent burst window (e.g. Windows closing Explorer
        // windows right before sending SessionEnding to us).
        session.AddRange(DrainRecentSessionClosed());

        // Only overwrite the persisted snapshot when we actually captured open/just-closed folders.
        // If all Explorer windows were already closed earlier, SaveSessionSnapshotOnAllClosed has
        // already persisted that session and exiting afterwards must not wipe it with an empty array.
        if (session.Count > 0)
            SettingsManager.SessionWindows = DistinctByLocation(session, MaxSessionWindows);
    }

    /// <summary>Remembers a recently closed folder for the current close burst.</summary>
    private void TrackSessionWindow(WindowRecord record)
    {
        if (!SettingsManager.RememberOpenFolders) return;
        if (string.IsNullOrWhiteSpace(record.Location)) return;

        var nowTicks = Stopwatch.GetTimestamp();
        lock (_sessionLock)
        {
            PruneStaleSessionClosedLocked();
            _recentSessionClosed.RemoveAll(e => string.Equals(e.Record.Location, record.Location, StringComparison.OrdinalIgnoreCase));
            _recentSessionClosed.Add((record, nowTicks));

            if (_recentSessionClosed.Count > MaxSessionWindows)
                _recentSessionClosed.RemoveRange(0, _recentSessionClosed.Count - MaxSessionWindows);
        }
    }

    private List<WindowRecord> DrainRecentSessionClosed()
    {
        lock (_sessionLock)
        {
            PruneStaleSessionClosedLocked();
            var result = _recentSessionClosed.Select(e => e.Record).ToList();
            _recentSessionClosed.Clear();
            return result;
        }
    }

    private void PruneStaleSessionClosedLocked()
    {
        _recentSessionClosed.RemoveAll(e => Helper.IsTimeUp(e.ClosedAtTicks, SessionCloseBurstWindowMs));
    }

    private bool IsDefaultLocation(string? location)
    {
        return !string.IsNullOrWhiteSpace(_defaultLocation) &&
               string.Equals(location, _defaultLocation, StringComparison.OrdinalIgnoreCase);
    }

    private int GetTrackedWindowCount()
    {
        lock (_windowEntryDictLock) return _windowEntryDict.Count;
    }

    private bool IsWindowEntryDictEmpty()
    {
        lock (_windowEntryDictLock) return _windowEntryDict.Count == 0;
    }

    private string? TryGetCachedLocation(InternetExplorer window)
    {
        lock (_windowEntryDictLock)
            return _windowEntryDict.TryGetValue(window, out WindowInfo? info) ? info.Location : null;
    }

    private List<(InternetExplorer Window, WindowInfo Info)> SnapshotWindowEntries()
    {
        lock (_windowEntryDictLock)
        {
            var entries = new List<(InternetExplorer, WindowInfo)>(_windowEntryDict.Count);
            foreach (var (window, info) in _windowEntryDict)
                entries.Add((window, info));
            return entries;
        }
    }

    private InternetExplorer? FindTrackedWindowByHwnd(nint hWnd)
    {
        InternetExplorer[] windows;
        lock (_windowEntryDictLock)
            windows = [.. _windowEntryDict.Keys];

        foreach (var w in windows)
        {
            try
            {
                if (new IntPtr(w.HWND) == hWnd) return w;
            }
            catch
            {
                // Window may have closed.
            }
        }

        return null;
    }

    private static nint ResolveHostWindow(InternetExplorer window)
    {
        nint handle = new IntPtr(window.HWND);
        if (handle == 0 || Helper.IsFileExplorerWindow(handle)) return handle;

        var parent = WinApi.GetParent(handle);
        return parent != 0 ? parent : handle;
    }

    /// <summary>Keeps the last record per location and trims the result to the most recent entries.</summary>
    private static WindowRecord[] DistinctByLocation(List<WindowRecord> records, int max)
    {
        var distinct = records
            .GroupBy(w => w.Location, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToArray();

        return distinct.Skip(Math.Max(0, distinct.Length - max)).ToArray();
    }

    public void Dispose()
    {
        // HookManager.Dispose is reached both from Application.Exit and from SessionEnding, so this
        // can be called twice on a single exit; tearing the shell objects down twice would release
        // the same COM objects again.
        if (_disposed) return;
        _disposed = true;

        DisposeShellObjects();
        _instanceRunning = false;
        _processWatcher.Dispose();
        GC.SuppressFinalize(this);
    }
}