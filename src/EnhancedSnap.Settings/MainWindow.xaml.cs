using System.Runtime.InteropServices;
using EnhancedSnap.Core;
using EnhancedSnap.Core.Diagnostics;
using EnhancedSnap.Core.Interop;
using EnhancedSnap.Core.Localization;
using EnhancedSnap.Core.Settings;
using EnhancedSnap.Settings.Pages;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;

namespace EnhancedSnap.Settings;

public sealed partial class MainWindow : Window
{
    private SettingsWindowSize _restoredSize;
    private SettingsWindowSize _lastObservedSize;
    private bool _sizeDirty;
    private const double MinimalPaneButtonInsetEpx = 44;

    public MainWindow(SettingsPage startPage)
    {
        InitializeComponent();

        // Before the window shows: the taskbar names its button, jump list and pin "Enhanced Snap" (Prob14).
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Services.TaskbarIdentity.Apply(hwnd);
        Closed += (_, _) => Services.TaskbarIdentity.Clear(hwnd);

        // A new wallpaper announced while the window is open: the desktop previews follow at once.
        Services.WindowMessages.WatchWallpaper(hwnd, () =>
        {
            bool shown = Services.WallpaperPreview.HasViewers;
            Log.Info($"Desktop wallpaper changed{(shown ? ": desktop previews read it again" : "; no desktop preview on screen")}");
            if (shown)
            {
                Services.WallpaperPreview.Refresh(DispatcherQueue);
            }
        }, () => CaptureNormalSize(persist: true));

        // On Win10, use the system title bar and the solid theme surface.
        if (AppInfo.SupportsWindows11Effects)
        {
            SystemBackdrop = new MicaBackdrop();
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        }
        else
        {
            AppTitleBar.Visibility = Visibility.Collapsed;
            TitleBarRow.Height = new GridLength(0);
        }

        AppWindow.SetIcon(Path.Combine(AppInfo.BaseDirectory, "Assets", "EnhancedSnap.ico"));
        Nav.Loaded += (_, _) =>
        {
            UpdateForScale();
            Nav.XamlRoot.Changed += (_, _) => UpdateForScale();
        };
        Nav.Loaded += (_, _) =>
        {
            UpdateContentInset();
            ApplySettingsItemText(); // NavigationView creates its Settings item with its template
        };
        Nav.DisplayModeChanged += (_, _) =>
        {
            UpdateContentInset();
            ApplySettingsItemText();
        };
        Nav.PaneOpened += (_, _) => ApplySettingsItemText();
        Nav.PaneClosed += (_, _) => ApplySettingsItemText();
        ApplyMinimumSize();

        _restoredSize = SettingsWindowSize.Load();
        SizeAndCenter();
        AppWindow.Changed += OnWindowChanged;
        AppWindow.Closing += (_, _) => CaptureNormalSize(persist: true);
        Closed += (_, _) => SaveRememberedSize();
        ApplyTexts();
        ApplyTheme();
        App.ViewModel.LanguageChanged += OnLanguageChanged;
        App.ViewModel.ThemeChanged += ApplyTheme;
        Closed += (_, _) =>
        {
            App.ViewModel.LanguageChanged -= OnLanguageChanged;
            App.ViewModel.ThemeChanged -= ApplyTheme;
        };
        Activated += OnActivated;
        Select(startPage);
    }

    /// <summary>The next Settings navigation opens its About section (--page about, the former About page).</summary>
    private bool _showAboutNext;

    /// <summary>
    /// "App appearance": the window's content and its caption buttons follow the chosen theme at once. Snapping overlays
    /// belong to the engine and keep following Windows, as Windows Snap's do.
    /// </summary>
    private void ApplyTheme()
    {
        var theme = App.ViewModel.Current.Theme;
        if (Content is FrameworkElement root)
        {
            root.RequestedTheme = theme switch
            {
                AppTheme.Light => ElementTheme.Light,
                AppTheme.Dark => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };
        }

        if (AppInfo.SupportsWindows11Effects)
        {
            AppWindow.TitleBar.PreferredTheme = theme switch
            {
                AppTheme.Light => TitleBarTheme.Light,
                AppTheme.Dark => TitleBarTheme.Dark,
                _ => TitleBarTheme.UseDefaultAppMode,
            };
        }
    }

    /// <summary>NavigationView names its Settings item in Windows' language; the app may use another one.</summary>
    private void ApplySettingsItemText()
    {
        if (Nav.SettingsItem is NavigationViewItem settings)
        {
            string text = Strings.Current.Nav_Settings;
            settings.Content = text;
            ToolTipService.SetToolTip(settings, text);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(settings, text);
        }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _backgroundTimer;

    // AppIcon-<n>.png: the small sizes are drawn for their size, so use the one made for this scale.
    private static readonly int[] TitleIconSizes = [16, 20, 24, 28, 32, 36, 40, 48];
    private double _scale;

    /// <summary>
    /// What is sized in physical pixels follows the window's display scale: the title bar icon and the minimum size.
    /// XamlRoot.Changed also fires on every resize, so only a new scale does anything.
    /// </summary>
    private void UpdateForScale()
    {
        double scale = Nav.XamlRoot?.RasterizationScale ?? 1;
        if (scale == _scale)
        {
            return;
        }

        _scale = scale;
        if (AppInfo.SupportsWindows11Effects)
        {
            UpdateTitleIcon(scale);
        }

        ApplyMinimumSize();
    }

    /// <summary>16 epx title bar icon from the PNG rendered for the window's display scale (no resampling blur).</summary>
    private void UpdateTitleIcon(double scale)
    {
        int needed = (int)Math.Round(16 * scale);
        int size = TitleIconSizes.FirstOrDefault(s => s >= needed, TitleIconSizes[^1]);
        TitleIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri($"ms-appx:///Assets/AppIcon-{size}.png"));
    }

    /// <summary>
    /// 520 × 480 epx in the physical pixels the presenter takes. Set again whenever the display scale changes: kept from
    /// the monitor the window opened on, a move to one with a larger scale would let it shrink below what the pages are
    /// laid out for.
    /// </summary>
    private void ApplyMinimumSize()
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = Scale(SettingsWindowSize.MinimumWidth);
            presenter.PreferredMinimumHeight = Scale(SettingsWindowSize.MinimumHeight);
        }
    }

    /// <summary>
    /// Under 640 epx the NavigationView is Minimal and its pane button floats over the content's top-left corner: the
    /// pages then start below it, so it never sits on a page title. Left and right keep their equal gutters.
    /// </summary>
    private void UpdateContentInset() =>
        ContentFrame.Margin = Nav.DisplayMode == NavigationViewDisplayMode.Minimal ? new Thickness(0, MinimalPaneButtonInsetEpx, 0, 0) : new Thickness(0);

    /// <summary>In the background for 5 s → efficiency mode and a trimmed working set; one-shot, no polling.</summary>
    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            if (_backgroundTimer is null)
            {
                _backgroundTimer = DispatcherQueue.CreateTimer();
                _backgroundTimer.Interval = TimeSpan.FromSeconds(5);
                _backgroundTimer.IsRepeating = false;
                _backgroundTimer.Tick += (_, _) => Services.BackgroundFootprint.Enter();
            }

            _backgroundTimer.Start();
        }
        else
        {
            _backgroundTimer?.Stop();
            Services.BackgroundFootprint.Leave();

            // Back from Windows Settings with a new wallpaper, or the next picture of a slideshow: re-read it, but only
            // while a desktop preview is on screen (the pages with one also read it when they open).
            if (Services.WallpaperPreview.HasViewers)
            {
                Services.WallpaperPreview.Refresh(DispatcherQueue);
            }
        }
    }

    /// <summary>Called when a second launch (tray click, Start menu) asks this instance to come forward.</summary>
    public void BringToFront(SettingsPage page)
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }

        Activate();
        Win32.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        Select(page);
    }

    public void Select(SettingsPage page)
    {
        if (page is SettingsPage.Settings or SettingsPage.About)
        {
            _showAboutNext = page == SettingsPage.About;
            if (Nav.SettingsItem is null)
            {
                // Before the NavigationView's template is applied its Settings item doesn't exist yet.
                RoutedEventHandler? once = null;
                once = (_, _) =>
                {
                    Nav.Loaded -= once;
                    Select(page);
                };
                Nav.Loaded += once;
                return;
            }

            if (ContentFrame.Content is AppSettingsPage open && _showAboutNext)
            {
                _showAboutNext = false;
                open.ShowAbout(); // already there: no navigation follows
            }

            Nav.SelectedItem = Nav.SettingsItem;
            return;
        }

        Nav.SelectedItem = page switch
        {
            SettingsPage.Layouts => NavLayouts,
            SettingsPage.Appearance => NavAppearance,
            SettingsPage.Keyboard => NavKeyboard,
            SettingsPage.Apps => NavApps,
            _ => NavGeneral,
        };
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.IsSettingsSelected)
        {
            bool showAbout = _showAboutNext;
            _showAboutNext = false;
            if (ContentFrame.CurrentSourcePageType != typeof(AppSettingsPage))
            {
                ContentFrame.Navigate(typeof(AppSettingsPage), showAbout, new EntranceNavigationTransitionInfo());
                ContentFrame.BackStack.Clear();
            }
            else if (showAbout && ContentFrame.Content is AppSettingsPage open)
            {
                open.ShowAbout();
            }

            return;
        }

        if (args.SelectedItem is not NavigationViewItem { Tag: string tag })
        {
            return;
        }

        Type pageType = tag switch
        {
            "Layouts" => typeof(LayoutsPage),
            "Appearance" => typeof(AppearancePage),
            "Keyboard" => typeof(KeyboardPage),
            "Apps" => typeof(AppsPage),
            _ => typeof(GeneralPage),
        };

        if (ContentFrame.CurrentSourcePageType != pageType)
        {
            ContentFrame.Navigate(pageType, null, new EntranceNavigationTransitionInfo());
            ContentFrame.BackStack.Clear();
        }
    }

    private void OnLanguageChanged()
    {
        ApplyTexts();
        if (ContentFrame.CurrentSourcePageType is { } current)
        {
            ContentFrame.Navigate(current, null, new SuppressNavigationTransitionInfo());
            ContentFrame.BackStack.Clear();
        }
    }

    private void ApplyTexts()
    {
        var s = Strings.Current;
        Title = s.AppName;
        TitleText.Text = s.AppName;
        NavGeneral.Content = s.Nav_General;
        NavLayouts.Content = s.Nav_Layouts;
        NavAppearance.Content = s.Nav_Appearance;
        NavKeyboard.Content = s.Nav_Keyboard;
        NavApps.Content = s.Nav_Apps;
        ApplySettingsItemText();
    }

    private void SizeAndCenter()
    {
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        uint dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        var (width, height) = _restoredSize.FitForDisplay(dpi, work.Width, work.Height);
        _lastObservedSize = SettingsWindowSize.FromPhysical(width, height, dpi);
        AppWindow.MoveAndResize(new RectInt32(work.X + ((work.Width - width) / 2), work.Y + ((work.Height - height) / 2), width, height));
    }

    private void OnWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidSizeChange)
        {
            CaptureNormalSize(persist: false);
        }
    }

    // Read the HWND itself at WM_EXITSIZEMOVE / WM_CLOSE, while it still exists. The WinUI
    // Changed event may miss a resize or be delivered before its AppWindow.Size is current.
    private void CaptureNormalSize(bool persist)
    {
        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (hwnd != 0 && !IsZoomed(hwnd) && !IsIconic(hwnd) && GetWindowRect(hwnd, out var rect))
        {
            uint dpi = GetDpiForWindow(hwnd);
            var normal = SettingsWindowSize.FromPhysical(rect.Right - rect.Left, rect.Bottom - rect.Top, dpi);
            if (normal.IsValid && normal != _lastObservedSize)
            {
                _lastObservedSize = normal;
                _restoredSize = normal;
                _sizeDirty = true;
            }
        }

        if (persist)
        {
            SaveRememberedSize();
        }
    }

    private void SaveRememberedSize()
    {
        if (_sizeDirty && _restoredSize.Save())
        {
            _sizeDirty = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect
    {
        public int Left, Top, Right, Bottom;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hwnd, out WindowRect rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsZoomed(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint hwnd);

    private int Scale(int epx) => (int)Math.Round(epx * GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hwnd);
}
