using System.Diagnostics;
using EnhancedSnap.Core;
using EnhancedSnap.Core.Localization;
using EnhancedSnap.Core.Platform;
using EnhancedSnap.Settings.Services;
using EnhancedSnap.Core.Updates;
using EnhancedSnap.Core.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace EnhancedSnap.Settings.Pages;

/// <summary>Settings: app appearance (theme, language) and About (feedback, files, license, repository).</summary>
public sealed partial class AppSettingsPage : Page
{
    private UpdateRelease? _update;
    private CancellationTokenSource? _pageLifetime;

    public AppSettingsPage()
    {
        InitializeComponent();
        VersionText.Text = S.Format(S.About_Version, AppInfo.Version);
        if (AppInfo.IsPackaged)
        {
            GitHubUpdateControls.Visibility = Visibility.Collapsed;
            StoreUpdateMessage.Visibility = Visibility.Visible;
        }

        Loaded += (_, _) => _pageLifetime ??= new CancellationTokenSource();
        Unloaded += (_, _) =>
        {
            _pageLifetime?.Cancel();
            _pageLifetime?.Dispose();
            _pageLifetime = null;
        };
    }

    public Strings S { get; } = Strings.Current;

    public SettingsViewModel Vm => App.ViewModel;

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (AppInfo.IsPackaged || _pageLifetime is null) return;
        var token = _pageLifetime.Token;
        CheckUpdatesButton.IsEnabled = false;
        ApplyUpdateButton.Visibility = Visibility.Collapsed;
        OpenReleaseButton.Visibility = Visibility.Collapsed;
        UpdateProgressBar.Visibility = Visibility.Collapsed;
        _update = null;
        UpdateStatusText.Text = S.Update_Checking;
        try
        {
            _update = await GitHubUpdates.CheckAsync(token);
            if (token.IsCancellationRequested) return;
            if (_update is null)
            {
                UpdateStatusText.Text = S.Update_Current;
                return;
            }
            bool canInstall = CanUseMsi(_update);
            UpdateStatusText.Text = S.Format(canInstall ? S.Update_Available : S.Update_UseRelease, _update.Version);
            ApplyUpdateButton.Content = canInstall ? S.Update_Install : S.Update_OpenRelease;
            ApplyUpdateButton.Visibility = Visibility.Visible;
            OpenReleaseButton.Visibility = canInstall ? Visibility.Visible : Visibility.Collapsed;
            Log.Info($"Update { _update.Version }: MSI installation={GitHubUpdates.IsMsiInstall}, elevated={GitHubUpdates.IsElevated}, matching installer={_update.Installer is not null}, checksum={_update.Checksums is not null}");
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                Log.Warn($"Update check failed: {ex.GetType().Name}");
                UpdateStatusText.Text = S.Update_CheckFailed;
            }
        }
        finally
        {
            if (!token.IsCancellationRequested) CheckUpdatesButton.IsEnabled = true;
        }
    }

    private static bool CanUseMsi(UpdateRelease release) =>
        GitHubUpdates.IsMsiInstall && release is { Installer: not null, Checksums: not null };

    private async void ApplyUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_update is not { } update || _pageLifetime is null) return;
        var token = _pageLifetime.Token;
        CheckUpdatesButton.IsEnabled = false;
        ApplyUpdateButton.IsEnabled = false;
        try
        {
            if (!CanUseMsi(update))
            {
                if (!await Windows.System.Launcher.LaunchUriAsync(update.ReleaseUrl))
                    UpdateStatusText.Text = S.Update_InstallFailed;
                return;
            }

            UpdateStatusText.Text = S.Update_Verifying;
            UpdateProgressBar.Value = 0;
            UpdateProgressBar.Visibility = Visibility.Visible;
            var progress = new Progress<int>(value =>
            {
                if (!token.IsCancellationRequested && UpdateProgressBar.Visibility == Visibility.Visible)
                    UpdateProgressBar.Value = value;
            });
            // This path is only reached after clicking Download and install. Elevated manual updates
            // stage the MSI in a protected administrator-only cache, not the background user cache.
            var installer = await GitHubUpdates.DownloadInstallerAsync(update, token, interactive: true, progress: progress);
            if (token.IsCancellationRequested) return;
            // Shell open preserves Windows Installer's UI, OS checks and Internet zone marking.
            // Never call msiexec with a silent switch or remove the unsigned-publisher warning.
            await using var verified = await installer.OpenVerifiedAsync(token);
            token.ThrowIfCancellationRequested();
            using var launched = Process.Start(new ProcessStartInfo(installer.Path) { UseShellExecute = true });
            UpdateStatusText.Text = S.Update_OpenedInstaller;
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                Log.Warn($"Update preparation failed: {ex.GetType().Name}");
                UpdateStatusText.Text = S.Update_InstallFailed;
            }
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                CheckUpdatesButton.IsEnabled = true;
                ApplyUpdateButton.IsEnabled = true;
                UpdateProgressBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        if (_update is { } update)
            await Windows.System.Launcher.LaunchUriAsync(update.ReleaseUrl);
    }

    /// <summary>Navigation parameter true: opened as About (--page about), so the About section opens.</summary>
    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is true)
        {
            ShowAbout();
        }
    }

    /// <summary>Opens the About section and scrolls it into view.</summary>
    public void ShowAbout()
    {
        AboutExpander.IsExpanded = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => AboutExpander.StartBringIntoView());
    }

    private void Feedback_Click(object sender, RoutedEventArgs e) => Open(Feedback.IssueUrl());

    private void License_Click(object sender, RoutedEventArgs e) => Open(AppInfo.RepositoryFileUrl("LICENSE"));

    private void ThirdParty_Click(object sender, RoutedEventArgs e) => Open(AppInfo.RepositoryFileUrl("THIRD-PARTY-NOTICES.md"));

    private void Privacy_Click(object sender, RoutedEventArgs e) => Open(AppInfo.RepositoryFileUrl("PRIVACY.md"));

    private void Repository_Click(object sender, RoutedEventArgs e) => Open(AppInfo.RepositoryUrl);

    private void OpenData_Click(object sender, RoutedEventArgs e) => OpenFolder(AppInfo.DataDirectory);

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => OpenFolder(AppInfo.LogDirectory);

    private void Quit_Click(object sender, RoutedEventArgs e)
    {
        EngineClient.Quit();
        App.Window?.Close();
    }

    private static async void Open(string url) => await Windows.System.Launcher.LaunchUriAsync(new Uri(url));

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        string shown = AppInfo.ExplorerPath(path); // the Store package keeps the files it creates in its own folder
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{shown}\"") { UseShellExecute = false })?.Dispose();
    }
}
