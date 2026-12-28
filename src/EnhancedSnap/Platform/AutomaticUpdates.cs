using EnhancedSnap.Core.Diagnostics;
using EnhancedSnap.Core.Settings;
using EnhancedSnap.Core.Updates;

namespace EnhancedSnap.Engine.Platform;

/// <summary>Runs opt-in release checks off the UI thread, never launches installers.</summary>
internal static class AutomaticUpdates
{
    public static async Task RunAsync(UpdateMode mode, bool elevated, Action<Version, bool> notice, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                // Elevated runs may query public metadata only: no downloads or writes to the per-user cache.
                if (elevated || GitHubUpdates.BeginAutomaticCheck(DateTimeOffset.UtcNow))
                {
                    try
                    {
                        if (await GitHubUpdates.CheckAsync(token).ConfigureAwait(false) is { } update)
                        {
                            bool downloaded = false;
                            if (mode == UpdateMode.Download && !elevated && GitHubUpdates.IsMsiInstall
                                && update is { Installer: not null, Checksums: not null })
                            {
                                try
                                {
                                    await GitHubUpdates.DownloadInstallerAsync(update, token).ConfigureAwait(false);
                                    downloaded = true;
                                }
                                catch (Exception ex) when (!token.IsCancellationRequested)
                                {
                                    Log.Warn($"Automatic update download failed: {ex.GetType().Name}");
                                }
                            }

                            notice(update.Version, downloaded);
                        }
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        Log.Warn($"Automatic update check failed: {ex.GetType().Name}");
                    }
                }

                // Cheap local check every hour when enabled, at most one network request per day.
                await Task.Delay(TimeSpan.FromHours(elevated ? 24 : 1), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
