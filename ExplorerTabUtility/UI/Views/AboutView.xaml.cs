using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Managers;

namespace ExplorerTabUtility.UI.Views;

// ReSharper disable once RedundantExtendsListEntry
public partial class AboutView : UserControl
{
    private const string MaintainerUrl = "https://github.com/chuanchuan911";
    private const string ProjectUrl = Constants.ProjectUrl;
    private const string IssuesUrl = Constants.IssuesUrl;
    private const string UpstreamUrl = Constants.UpstreamUrl;

    public AboutView()
    {
        InitializeComponent();
        LoadApplicationInfo();
    }

    private void LoadApplicationInfo()
    {
        var version = GetVersion();
        var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

        TxtVersion.Text = version;
        TxtVersionInfo.Text = version;
        TxtRuntime.Text = $"{GetRuntimeDescription()} ({arch})";
    }

    private static string GetVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var infoVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVersion))
            return infoVersion!.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? infoVersion : $"v{infoVersion}";

        var version = assembly.GetName().Version;
        return version == null ? "v1.0.0" : $"v{version.Major}.{version.Minor}.{version.Build}";
    }

    private static string GetRuntimeDescription()
    {
#if NET481
        // FrameworkDescription on .NET Framework reports the full build number, which is noisy here.
        return ".NET Framework 4.8.1";
#else
        return RuntimeInformation.FrameworkDescription;
#endif
    }

    private void OpenProjectPage(object sender, RoutedEventArgs e) => OpenUrl(ProjectUrl);
    private void OpenProjectPageLink(object sender, MouseButtonEventArgs e) => OpenUrl(ProjectUrl);
    private void OpenMaintainerLink(object sender, MouseButtonEventArgs e) => OpenUrl(MaintainerUrl);
    private void OpenUpstreamLink(object sender, MouseButtonEventArgs e) => OpenUrl(UpstreamUrl);
    private void OpenIssuesPage(object sender, RoutedEventArgs e) => OpenUrl(IssuesUrl);
    private void CheckForUpdatesClick(object sender, RoutedEventArgs e) => UpdateManager.CheckForUpdates();

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore
        }
    }
}
