using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Win32;
using ExplorerTabUtility.WinAPI;
using ExplorerTabUtility.Managers;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Models;
using ExplorerTabUtility.UI.Views.Controls;

namespace ExplorerTabUtility.UI.Views;

// ReSharper disable once RedundantExtendsListEntry
public partial class MainWindow : Window
{
    private readonly HookManager _hookManager;
    private readonly ProfileManager _profileManager;
    private readonly SystemTrayIcon _notifyIconManager;
    private nint _handle;
    private bool _isInitializingLanguage;

    public MainWindow()
    {
        InitializeComponent();

        // Set initial size from settings
        Width = SettingsManager.FormSize.Width;
        Height = SettingsManager.FormSize.Height;

        _profileManager = new ProfileManager(ProfilesPanel);
        _hookManager = new HookManager(_profileManager);
        _notifyIconManager = new SystemTrayIcon(_profileManager, _hookManager, ShowWindow);

        SetupEventHandlers();
        StartHooks();

        // Startup is stored in the registry rather than in settings.json.
        CbStartWithWindows.IsChecked = RegistryManager.IsStartupEnabled;
        CbMergeOpenWindows.IsChecked = SettingsManager.MergeOpenWindowsOnStartup;
        CbAutoUpdate.IsChecked = SettingsManager.AutoUpdate;
        CbThemeIssue.IsChecked = SettingsManager.HaveThemeIssue;
        CbHideTrayIcon.IsChecked = SettingsManager.IsTrayIconHidden;
        CbAutoSaveProfiles.IsChecked = SettingsManager.SaveProfilesOnExit;
        CbSaveClosedHistory.IsChecked = SettingsManager.SaveClosedHistory;
        CbRememberOpenFolders.IsChecked = SettingsManager.RememberOpenFolders;
        UpdateTrayIconVisibility(false);
        InitializeLanguageSelector();

        if (SettingsManager.AutoUpdate)
            UpdateManager.CheckForUpdates();

        // Show the window if this is the first run
        if (SettingsManager.IsFirstRun)
        {
            SettingsManager.IsFirstRun = false;
            Show();
        }
    }

    private void SetupEventHandlers()
    {
        Application.Current.Exit += OnApplicationExit;
        LocalizationManager.LanguageChanged += OnLanguageChanged;
        _hookManager.OnVisibilityToggled += ToggleWindowVisibility;
        _notifyIconManager.StartupStateChanged += SyncStartupCheckBox;

        BtnNewProfile.Click += BtnNewProfile_Click;
        BtnImport.Click += BtnImport_Click;
        BtnExport.Click += BtnExport_Click;
        BtnSave.Click += BtnSave_Click;
        CbAutoSaveProfiles.Checked += CbAutoSaveProfiles_CheckedChanged;
        CbAutoSaveProfiles.Unchecked += CbAutoSaveProfiles_CheckedChanged;
        CbSaveClosedHistory.Checked += CbSaveClosedHistory_CheckedChanged;
        CbSaveClosedHistory.Unchecked += CbSaveClosedHistory_CheckedChanged;
        CbRememberOpenFolders.Checked += CbRememberOpenFolders_CheckedChanged;
        CbRememberOpenFolders.Unchecked += CbRememberOpenFolders_CheckedChanged;
        CbStartWithWindows.Checked += CbStartWithWindows_CheckedChanged;
        CbStartWithWindows.Unchecked += CbStartWithWindows_CheckedChanged;
        CbMergeOpenWindows.Checked += CbMergeOpenWindows_CheckedChanged;
        CbMergeOpenWindows.Unchecked += CbMergeOpenWindows_CheckedChanged;
        CbAutoUpdate.Checked += CbAutoUpdate_CheckedChanged;
        CbAutoUpdate.Unchecked += CbAutoUpdate_CheckedChanged;
        CbThemeIssue.Checked += CbThemeIssue_CheckedChanged;
        CbThemeIssue.Unchecked += CbThemeIssue_CheckedChanged;
        CbHideTrayIcon.Checked += CbHideTrayIcon_CheckedChanged;
        CbHideTrayIcon.Unchecked += CbHideTrayIcon_CheckedChanged;

        // Window events
        SizeChanged += MainWindow_SizeChanged;
        Closing += MainWindow_Closing;
        Deactivated += MainWindow_Deactivated;

        // Custom title bar event handlers
        TitleBar.MouseLeftButtonDown += TitleBar_MouseLeftButtonDown;
        MinimizeButton.Click += MinimizeButton_Click;
        MaximizeButton.Click += MaximizeButton_Click;
        CloseButton.Click += CloseButton_Click;
    }

    private void StartHooks()
    {
        if (SettingsManager.IsWindowHookActive) _hookManager.StartWindowHook();
        if (SettingsManager.IsMouseHookActive) _hookManager.StartMouseHook();
        if (SettingsManager.IsKeyboardHookActive) _hookManager.StartKeyboardHook();
        _hookManager.SetReuseTabs(SettingsManager.ReuseTabs);
    }

    /// <summary>Populates and selects the active language without treating it as a user change.</summary>
    private void InitializeLanguageSelector()
    {
        _isInitializingLanguage = true;
        try
        {
            CbLanguage.Items.Clear();
            ComboBoxItem? activeItem = null;

            foreach (var option in LocalizationManager.AvailableLanguages)
            {
                var item = new ComboBoxItem
                {
                    Content = option.NativeName,
                    Tag = option.Code
                };
                CbLanguage.Items.Add(item);

                if (string.Equals(option.Code, LocalizationManager.CurrentLanguage, StringComparison.OrdinalIgnoreCase))
                    activeItem = item;
            }

            if (activeItem != null)
                CbLanguage.SelectedItem = activeItem;
        }
        finally
        {
            _isInitializingLanguage = false;
        }
    }

    private void CbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingLanguage) return;
        if (CbLanguage.SelectedItem is not ComboBoxItem { Tag: string code }) return;
        if (code == LocalizationManager.CurrentLanguage) return;

        SettingsManager.Language = code;
        LocalizationManager.Apply(code);
    }

    /// <summary>
    /// The tray menu and the hotkey profile rows are built in code, so they do not follow
    /// DynamicResource and have to be rebuilt when the language changes. Rebuilding the profile
    /// panel reuses the temporary profile objects, so unsaved edits are kept.
    /// </summary>
    private void OnLanguageChanged()
    {
        _profileManager.RefreshPanel();
        _notifyIconManager.UpdateMenuItems(autoCheckParent: false);
    }

    private void SyncStartupCheckBox()
    {
        Dispatcher.BeginInvoke(() => CbStartWithWindows.IsChecked = RegistryManager.IsStartupEnabled);
    }

    private void ToggleWindowVisibility()
    {
        if (Visibility == Visibility.Visible)
            HideWindow();
        else
            ShowWindow();
    }

    private void ShowWindow()
    {
        Dispatcher.Invoke(() =>
        {
            var startupEnabled = RegistryManager.IsStartupEnabled;
            CbStartWithWindows.IsChecked = startupEnabled;
            _notifyIconManager.SyncStartupState();
            Show();
        });
        WinApi.RestoreWindowToForeground(_handle);
    }

    private void HideWindow(bool exit = false)
    {
        Dispatcher.BeginInvoke(Hide);

        if (CbAutoSaveProfiles.IsChecked != true) return;

        _profileManager.SaveProfiles();
        _notifyIconManager.UpdateMenuItems(autoCheckParent: !exit);
        UpdateTrayIconVisibility(false);
    }

    private void BtnNewProfile_Click(object? _, RoutedEventArgs __) => _profileManager.AddProfile();

    private void BtnImport_Click(object? _, RoutedEventArgs __)
    {
        var ofd = new OpenFileDialog
        {
            FileName = Constants.HotKeyProfilesFileName,
            Filter = Constants.JsonFileFilter
        };

        if (ofd.ShowDialog() != true) return;
        var jsonString = System.IO.File.ReadAllText(ofd.FileName);
        _profileManager.ImportProfiles(jsonString);
        _notifyIconManager.UpdateMenuItems();
        UpdateTrayIconVisibility(false);
    }

    private void BtnExport_Click(object? _, RoutedEventArgs __)
    {
        var sfd = new SaveFileDialog
        {
            FileName = Constants.HotKeyProfilesFileName,
            Filter = Constants.JsonFileFilter
        };

        if (sfd.ShowDialog() != true) return;
        using var openFile = sfd.OpenFile();
        var jsonString = _profileManager.ExportProfiles();
        var bytes = System.Text.Encoding.UTF8.GetBytes(jsonString);
        openFile.Write(bytes, 0, bytes.Length);
    }

    private void BtnSave_Click(object? _, RoutedEventArgs __)
    {
        _profileManager.SaveProfiles();
        _notifyIconManager.UpdateMenuItems();
        UpdateTrayIconVisibility(false);
    }

    private void CbAutoSaveProfiles_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.SaveProfilesOnExit = CbAutoSaveProfiles.IsChecked ?? false;
    }

    private void CbStartWithWindows_CheckedChanged(object? _, RoutedEventArgs __)
    {
        var wanted = CbStartWithWindows.IsChecked == true;

        // The registry is the source of truth. Only write to it when the state really has to
        // change, which also stops the re-entrant notification below from flipping it twice.
        if (wanted == RegistryManager.IsStartupEnabled) return;

        RegistryManager.ToggleStartup();

        // The same option exists in the tray menu, so keep its check mark in step.
        _notifyIconManager.SyncStartupState();

        var actual = RegistryManager.IsStartupEnabled;
        if (actual == wanted) return;

        // Writing the Run key can fail (policy, permissions) - show the real state instead of
        // leaving the box ticked for something that did not happen.
        CbStartWithWindows.IsChecked = actual;
    }

    private void CbMergeOpenWindows_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.MergeOpenWindowsOnStartup = CbMergeOpenWindows.IsChecked ?? false;
    }

    private void CbAutoUpdate_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.AutoUpdate = CbAutoUpdate.IsChecked ?? false;
    }

    private void CbThemeIssue_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.HaveThemeIssue = CbThemeIssue.IsChecked ?? false;
    }

    private void CbSaveClosedHistory_CheckedChanged(object? _, RoutedEventArgs __)
    {
        SettingsManager.SaveClosedHistory = CbSaveClosedHistory.IsChecked ?? false;
    }

    private void CbRememberOpenFolders_CheckedChanged(object? _, RoutedEventArgs __)
    {
        var enabled = CbRememberOpenFolders.IsChecked ?? false;
        SettingsManager.RememberOpenFolders = enabled;
        _hookManager.SetRememberOpenFolders(enabled);
    }

    private void CbHideTrayIcon_CheckedChanged(object? _, RoutedEventArgs __) => UpdateTrayIconVisibility(true);

    private void UpdateTrayIconVisibility(bool showAlert)
    {
        // Check for valid toggle visibility profile
        var profile = _profileManager
            .GetProfiles()
            .FirstOrDefault(p =>
                p is { IsEnabled: true, Action: HotKeyAction.ToggleVisibility } &&
                (p.IsMouse ? SettingsManager.IsMouseHookActive : SettingsManager.IsKeyboardHookActive));

        var canToggleVisibility = profile != null;
        var isChecked = CbHideTrayIcon.IsChecked == true;
        if (isChecked && showAlert && !SettingsManager.IsTrayIconHidden)
        {
            var message = canToggleVisibility
                ? LocalizationManager.Format("L_Msg_ShowAppHotkey", profile!.HotKeys!.HotKeysToString(profile.IsDoubleClick))
                : LocalizationManager.Get("L_Msg_NeedToggleHotkey");

            CustomMessageBox.Show(this, message, Constants.DisplayName);
        }

        var newCheckedState = canToggleVisibility && isChecked;
        CbHideTrayIcon.IsChecked = newCheckedState;
        SettingsManager.IsTrayIconHidden = newCheckedState;
        _notifyIconManager.SetTrayIconVisibility(visible: !newCheckedState);
    }

    private void MainWindow_Deactivated(object? _, EventArgs __)
    {
        // Find the focused HotKeyProfileControl, if any
        foreach (var child in ProfilesPanel.Children)
        {
            if (child is not HotKeyProfileControl control) continue;
            if (!control.TxtHotKeys.IsFocused) continue;

            control.TxtName.Focus();
            break;
        }
    }

    private void MainWindow_SizeChanged(object? _, SizeChangedEventArgs __)
    {
        if (WindowState == WindowState.Normal)
            SettingsManager.FormSize = new Size(Width, Height);
    }

    private void MainWindow_Closing(object? _, System.ComponentModel.CancelEventArgs e)
    {
        // ALT + F4 / App exit
        e.Cancel = true;
        HideWindow(exit: true);
    }

    private void OnApplicationExit(object _, ExitEventArgs __)
    {
        LocalizationManager.LanguageChanged -= OnLanguageChanged;
        _notifyIconManager.Dispose();
        _hookManager.Dispose();
    }

    private void TitleBar_MouseLeftButtonDown(object _, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
            return;

        if (e.ClickCount == 2)
        {
            MaximizeRestore();
            return;
        }

        // Handle dragging
        if (WindowState != WindowState.Maximized)
        {
            DragMove();
            return;
        }

        WinApi.SendMessage(_handle, 0xA1, 2, 0);
    }

    private void MaximizeButton_Click(object? _, RoutedEventArgs __) => MaximizeRestore();
    private void MinimizeButton_Click(object? _, RoutedEventArgs __) => HideWindow();
    private void CloseButton_Click(object? _, RoutedEventArgs __) => HideWindow();

    private void MaximizeRestore()
    {
        MaxHeight = SystemParameters.MaximizedPrimaryScreenHeight;
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
    }
}