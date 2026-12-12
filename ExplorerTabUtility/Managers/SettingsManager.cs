using System;
using System.IO;
using System.Windows;
using System.Text.Json;
using System.Threading;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using ExplorerTabUtility.Models;
using ExplorerTabUtility.Helpers;

namespace ExplorerTabUtility.Managers;

public static class SettingsManager
{
    private static readonly AppSettings Settings;
    public static event EventHandler<PropertyChangedEventArgs>? StaticPropertyChanged;

    private static readonly string SettingsFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Constants.AppName,
        Constants.SettingsFileName);

    /// <summary>
    /// Writes are coalesced: every property setter used to serialise the whole settings object and
    /// rewrite the file synchronously. Window resizing alone called that dozens of times per second
    /// on the UI thread.
    /// </summary>
    private const int SaveDebounceMs = 500;

    private static readonly object SaveLock = new();
    private static readonly Timer SaveTimer = new(SaveSettingsNow, null, Timeout.Infinite, Timeout.Infinite);
    private static int _savePending;

    static SettingsManager()
    {
        var directory = Path.GetDirectoryName(SettingsFilePath);
        Directory.CreateDirectory(directory!);

        if (!File.Exists(SettingsFilePath))
        {
            Settings = new AppSettings();
            return;
        }

        try
        {
            var json = File.ReadAllText(SettingsFilePath);
            Settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
        }
        catch (Exception)
        {
            Settings = new AppSettings();
        }
    }

    private static void NotifyStaticPropertyChanged([CallerMemberName] string propertyName = "")
    {
        StaticPropertyChanged?.Invoke(null, new PropertyChangedEventArgs(propertyName));
    }

    public static bool IsMouseHookActive
    {
        get => Settings.MouseHook;
        set
        {
            lock (SaveLock) Settings.MouseHook = value;
            SaveSettings();
            NotifyStaticPropertyChanged();
        }
    }

    public static bool IsKeyboardHookActive
    {
        get => Settings.KeyboardHook;
        set
        {
            lock (SaveLock) Settings.KeyboardHook = value;
            SaveSettings();
            NotifyStaticPropertyChanged();
        }
    }

    public static bool IsWindowHookActive
    {
        get => Settings.WindowHook;
        set
        {
            lock (SaveLock) Settings.WindowHook = value;
            SaveSettings();
            NotifyStaticPropertyChanged();
        }
    }

    public static bool ReuseTabs
    {
        get => Settings.ReuseTabs;
        set
        {
            lock (SaveLock) Settings.ReuseTabs = value;
            SaveSettings();
            NotifyStaticPropertyChanged();
        }
    }

    public static string HotKeyProfiles
    {
        get => Settings.HotKeyProfiles;
        set
        {
            lock (SaveLock) Settings.HotKeyProfiles = value;
            SaveSettings();
        }
    }

    public static Size FormSize
    {
        get => Settings.FormSize;
        set
        {
            lock (SaveLock) Settings.FormSize = value;
            SaveSettings();
        }
    }

    public static bool SaveProfilesOnExit
    {
        get => Settings.SaveProfilesOnExit;
        set
        {
            lock (SaveLock) Settings.SaveProfilesOnExit = value;
            SaveSettings();
        }
    }

    public static bool IsFirstRun
    {
        get => Settings.IsFirstRun;
        set
        {
            lock (SaveLock) Settings.IsFirstRun = value;
            SaveSettings();
        }
    }

    public static bool IsTrayIconHidden
    {
        get => Settings.IsTrayIconHidden;
        set
        {
            lock (SaveLock) Settings.IsTrayIconHidden = value;
            SaveSettings();
        }
    }

    public static bool HaveThemeIssue
    {
        get => Settings.HaveThemeIssue;
        set
        {
            lock (SaveLock) Settings.HaveThemeIssue = value;
            SaveSettings();
        }
    }

    public static bool AutoUpdate
    {
        get => Settings.AutoUpdate;
        set
        {
            lock (SaveLock) Settings.AutoUpdate = value;
            SaveSettings();
        }
    }

    public static bool SaveClosedHistory
    {
        get => Settings.SaveClosedWindows;
        set
        {
            lock (SaveLock) Settings.SaveClosedWindows = value;
            SaveSettings();
        }
    }

    /// <summary>
    /// Remember the folders that are open when a session ends - shutdown, logoff, application exit,
    /// or closing every Explorer window - and offer to reopen them on the next start.
    /// </summary>
    public static bool RememberOpenFolders
    {
        get => Settings.RememberOpenFolders;
        set
        {
            lock (SaveLock) Settings.RememberOpenFolders = value;
            SaveSettings();
        }
    }

    /// <summary>
    /// Snapshot of the folders that were open when the last session ended. Kept separately from
    /// <see cref="ClosedWindows"/> so the "recently closed" list stays a list of actually closed
    /// tabs.
    /// </summary>
    public static WindowRecord[]? SessionWindows
    {
        get => Settings.SessionWindows;
        set
        {
            lock (SaveLock) Settings.SessionWindows = value;
            SaveSettings();
        }
    }

    /// <summary>
    /// Merge the File Explorer windows that are already open when the application starts into a
    /// single window with tabs.
    /// </summary>
    public static bool MergeOpenWindowsOnStartup
    {
        get => Settings.MergeOpenWindowsOnStartup;
        set
        {
            lock (SaveLock) Settings.MergeOpenWindowsOnStartup = value;
            SaveSettings();
        }
    }

    public static WindowRecord[]? ClosedWindows
    {
        get => Settings.ClosedWindows;
        set
        {
            lock (SaveLock) Settings.ClosedWindows = value;
            SaveSettings();
        }
    }

    /// <summary>
    /// UI language code ("en" / "zh-CN"). Empty means "not chosen yet", in which case the operating
    /// system's UI language is used - see <see cref="LocalizationManager.ResolveLanguage"/>.
    /// </summary>
    public static string Language
    {
        get => Settings.Language;
        set
        {
            lock (SaveLock) Settings.Language = value;
            SaveSettings();
        }
    }


    /// <summary>
    /// Requests a settings flush. The actual write is coalesced and happens on a background
    /// thread shortly after the last change, so callers (including UI event handlers) never
    /// block on disk IO.
    /// </summary>
    public static void SaveSettings()
    {
        if (Interlocked.Exchange(ref _savePending, 1) == 1) return;

        SaveTimer.Change(SaveDebounceMs, Timeout.Infinite);
    }

    /// <summary>
    /// Writes any pending changes immediately. Must be called before the process exits.
    /// </summary>
    public static void FlushSettings()
    {
        // Runs on the shutdown path, so it must not be able to throw either.
        try
        {
            SaveTimer.Change(Timeout.Infinite, Timeout.Infinite);
            SaveSettingsNow(null);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to flush settings: {ex.Message}");
        }
    }

    private static void SaveSettingsNow(object? state)
    {
        try
        {
            // Keep serialisation and file replacement inside the same lock so a debounced timer
            // callback and a synchronous FlushSettings() call can never race or overwrite newer
            // state with an older snapshot.
            lock (SaveLock)
            {
                Interlocked.Exchange(ref _savePending, 0);
                var json = JsonSerializer.Serialize(Settings);
                WriteSettingsAtomically(json);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to save settings: {ex.Message}");
        }
    }

    private static void WriteSettingsAtomically(string json)
    {
        var directory = Path.GetDirectoryName(SettingsFilePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        // Write to a sibling temp file first and replace atomically so an abrupt shutdown or
        // process termination mid-write cannot truncate settings.json.
        var tempPath = SettingsFilePath + ".tmp";
        try
        {
            File.WriteAllText(tempPath, json);

            if (File.Exists(SettingsFilePath))
            {
                try
                {
                    File.Replace(tempPath, SettingsFilePath, null, ignoreMetadataErrors: true);
                    return;
                }
                catch (IOException)
                {
                    // Fall back below if File.Replace is rejected by the filesystem or an active reader.
                }
                catch (UnauthorizedAccessException)
                {
                }

                File.Copy(tempPath, SettingsFilePath, overwrite: true);
                return;
            }

            File.Move(tempPath, SettingsFilePath);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* best effort */ }
            }
        }
    }
}

internal class AppSettings
{
    public bool MouseHook { get; set; }
    public bool KeyboardHook { get; set; } = true;
    public bool WindowHook { get; set; } = true;
    public bool ReuseTabs { get; set; } = true;
    public Size FormSize { get; set; } = new(852, 402);
    public bool SaveProfilesOnExit { get; set; } = true;
    public bool IsFirstRun { get; set; } = true;
    public bool IsTrayIconHidden { get; set; }
    public bool HaveThemeIssue { get; set; }
    public bool AutoUpdate { get; set; }
    public string HotKeyProfiles { get; set; } = Constants.DefaultHotKeyProfiles;
    public bool SaveClosedWindows { get; set; }
    /// <summary>
    /// Remember the folders open at the end of a session. Note this key replaces the old
    /// "RestorePreviousWindows" flag, which never actually worked when windows were already open.
    /// </summary>
    public bool RememberOpenFolders { get; set; } = true;

    /// <summary>Folders that were open when the previous session ended.</summary>
    public WindowRecord[]? SessionWindows { get; set; }

    /// <summary>Merge the File Explorer windows that are already open when the app starts.</summary>
    public bool MergeOpenWindowsOnStartup { get; set; } = true;
    public WindowRecord[]? ClosedWindows { get; set; }

    /// <summary>UI language code ("en" / "zh-CN"); empty = follow the operating system.</summary>
    public string Language { get; set; } = string.Empty;
}