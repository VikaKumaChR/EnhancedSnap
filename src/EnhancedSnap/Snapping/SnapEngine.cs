using System.Runtime.InteropServices;
using EnhancedSnap.Core.Diagnostics;
using EnhancedSnap.Core.Geometry;
using EnhancedSnap.Core.Interop;
using EnhancedSnap.Core.Layouts;
using EnhancedSnap.Core.Localization;
using EnhancedSnap.Core.Settings;
using EnhancedSnap.Engine.Groups;
using EnhancedSnap.Engine.Input;
using EnhancedSnap.Engine.Native;
using EnhancedSnap.Engine.Overlay;
using EnhancedSnap.Engine.Platform;
using EnhancedSnap.Engine.Ui;
using static EnhancedSnap.Engine.Native.NativeMethods;

namespace EnhancedSnap.Engine.Snapping;

/// <summary>
/// The snapping brain. Replaces Windows Snap end to end: drag to edges/corners, the snap bar, the snap
/// layouts flyout (maximize-button hover and Win + Z), Snap Assist, snap groups with an Edge-style frame and
/// shared dividers, Win + Arrow, and Shift + drag zones. Runs on the engine's UI thread, entirely event driven:
/// per-drag hooks/timers exist only while a window is being dragged or a flyout is open.
/// </summary>
internal sealed unsafe class SnapEngine : IInputPolicy, IDisposable
{
    public const nuint DragTimerId = 11;
    public const nuint FlyoutTimerId = 12;
    public const nuint SurfacesTimerId = 14;
    private const uint DragTimerMs = 33;
    private const uint CancelNativeMove = 0x001F; // WM_CANCELMODE
    private const uint RestartNativeMove = 0x00A1; // WM_NCLBUTTONDOWN
    private const nuint CaptionHit = 2; // HTCAPTION
    private const int NativeRestartGraceMs = 200;
    private const uint SurfacesIdleMs = 60_000; // GPU devices of the text popups are kept this long after the last one closes
    private const long SnapBarRestMs = 300;     // under a display above, the pointer rests this long at the top first
    private const float PeekShowEpx = 200;      // the pop down peeks once the dragged pointer is this close to the top
    private const float PeekHideEpx = 224;      // …and goes again beyond this, a little further, so the line doesn't flicker it
    private const float SnapBarNearEpx = 56;    // the expanded pop down keeps the pointer this far around it

    private static SnapEngine? _instance;
    private static readonly nint[] ResizeCursors =
    [
        LoadCursor(0, IDC_SIZENWSE), LoadCursor(0, IDC_SIZENESW), LoadCursor(0, IDC_SIZEWE), LoadCursor(0, IDC_SIZENS),
    ];

    private readonly nint _host;
    private readonly SystemState _system;
    private readonly CompositionHost _composition;
    private readonly MonitorModel _monitors = new();
    private readonly SnapTracker _tracker = new();
    private readonly OverlayManager _overlays;
    private readonly GroupManager _groups;
    private readonly DrawingSurfaces _surfaces;
    private readonly Action<string> _notifyElevated;
    private readonly HashSet<string> _elevatedNotified = new(StringComparer.OrdinalIgnoreCase);
    private AppSettings _settings;
    private nint _moveSizeHook;
    private nint _locationHook;
    private DragSession? _drag;
    // Written by the low-level input thread before Windows sees the physical button-down.
    private sealed record PrimaryPress(nint Hwnd, RectI Frame, PointI Point);
    private PrimaryPress? _primaryPress;
    private ResizeSession? _resize;
    private nint _resizing;
    private LayoutFlyout? _flyout;      // snap layouts on the maximize button (hover) and Win + Z
    private LayoutFlyout? _snapBar;     // the pop down at the top while a window is dragged
    private bool _flyoutSticky;
    private int _flyoutAwayTicks;
    private SnapBarSet _snapBarSet;     // the set both menus open with: the one picked last in either, until the engine restarts
    private volatile bool _snapBarOpen; // the pop down is all the way down while a window is dragged: the wheel switches its sets
    private volatile bool _windowsSnapOn;
    private volatile bool _testWindowsSnapOn; // test mode: as if the user had switched Windows Snap back on
    private DragSession? _testDrag;     // test mode: a drag driven by debug commands, without real input
    private SnapAssist? _assist;
    private (SnapGroup Group, int Zone)? _assistTarget;
    private volatile bool _popupOpen;

    public SnapEngine(nint host, AppSettings settings, SystemState system, CompositionHost composition, Action<string> notifyElevated)
    {
        _host = host;
        _settings = settings;
        _system = system;
        _composition = composition;
        _overlays = new OverlayManager(composition);
        _groups = new GroupManager(composition, _monitors, _tracker, system, () => _settings);
        _surfaces = new DrawingSurfaces(composition.Compositor);
        _notifyElevated = notifyElevated;
        _snapBarSet = settings.SnapBarLayouts.StartSet;
        _windowsSnapOn = WindowsSnapOverride.IsWindowsSnapOn();
    }

    // ------------------------------------------------------------------ IInputPolicy (called on the hook thread)

    public bool HandleWinZ { get { var s = _settings; return s.Enabled && s.ReplaceWindowsSnap && s.LayoutsOnMaximizeHover && TakeoverActive; } }

    public bool ShouldHandleWinZ(nint hwnd) => HandleWinZ && WindowRules.IsSnappable(hwnd, Volatile.Read(ref _settings).ExcludedApps);

    public bool WatchMaximizeHover { get { var s = _settings; return s.Enabled && s.ReplaceWindowsSnap && s.LayoutsOnMaximizeHover && TakeoverActive; } }

    public bool PopupOpen => _popupOpen;

    public bool SnapBarOpen => _snapBarOpen;

    public nint SwitcherProxy(nint hwnd) => _groups.SwitcherProxy(hwnd);

    public void CapturePrimaryPress(POINT point)
    {
        // Only read native window geometry; never query the target's window procedure
        // or the UI-thread-owned snap tracker from the global hook.
        var settings = Volatile.Read(ref _settings);
        PrimaryPress? press = null;
        if (settings.Enabled && settings.RestoreSizeOnUnsnap)
        {
            nint hit = WindowFromPoint(point);
            nint hwnd = hit == 0 ? 0 : GetAncestor(hit, GA_ROOT);
            var cursor = new PointI(point.X, point.Y);
            if (hwnd != 0 && WindowPlacer.GetFrame(hwnd) is { } frame && frame.Contains(cursor))
                press = new PrimaryPress(hwnd, frame, cursor);
        }
        Volatile.Write(ref _primaryPress, press);
    }

    public void ReleasePrimaryPress() => Volatile.Write(ref _primaryPress, null);

    /// <summary>Which hooks the input thread needs for the current settings.</summary>
    public (bool Keyboard, bool Mouse) InputNeeds(AppSettings s) => (
        s.Enabled && (s.OverrideWinArrows || s.ReplaceWindowsSnap || s.GroupsInTaskbar),
        s.Enabled && (s.RestoreSizeOnUnsnap || (s.ReplaceWindowsSnap && TakeoverActive && (s.LayoutsOnMaximizeHover || s.SnapAssist || s.SnapBar))));

    /// <summary>
    /// Whether Windows Snap is out of the way, so Enhanced Snap's snap bar, edges, flyout and Snap Assist may show: it is
    /// off (Enhanced Snap turned it off, or the user had), or this is test mode, which never touches it. When the user
    /// switches Windows Snap back on they stand down, so the two never show at once. Test mode can pretend it was
    /// switched back on (debug command 13, argument 6) to check that.
    /// </summary>
    private bool TakeoverActive => WindowRules.TestWindowTitle is not null ? !_testWindowsSnapOn : !_windowsSnapOn;

    /// <summary>Windows Snap was switched on or off (from the engine host, after it applied the setting).</summary>
    public void OnWindowsSnapChanged(bool on)
    {
        if (_windowsSnapOn == on)
        {
            return;
        }

        _windowsSnapOn = on;
        Log.Info($"Windows Snap is {(on ? "on" : "off")}: Enhanced Snap's snap bar, edges and flyout are {(TakeoverActive ? "active" : "standing down")}");
        if (!TakeoverActive)
        {
            HidePopups();
            _overlays.HideAll(animate: false);
        }
    }

    /// <summary>Alt + Tab (or Win + Tab) pressed in a group window; the input thread held the Tab back.</summary>
    public void OnSwitcher(bool altTab, nint proxy) => _groups.BeginSwitch(proxy, altTab);

    public void OnSwitcherEnd() => _groups.EndSwitch();

    public void Start()
    {
        _instance = this;
        _monitors.Rebuild(_settings);
        _overlays.Sync(_monitors.Monitors, Palette());
        _groups.Start();
        UpdateHooks();
        Log.Info("Displays: " + string.Join("; ", _monitors.Monitors.Select(m =>
            $"{m.Display.GdiDeviceName} work={m.Display.WorkArea} dpi={m.Display.Dpi} layout={m.Layout.Id}")));
    }

    // ------------------------------------------------------------------ settings & system changes

    public void ApplySettings(AppSettings settings)
    {
        var previous = _settings;
        Volatile.Write(ref _settings, settings);
        if (previous.SnapBarLayouts.StartSet != settings.SnapBarLayouts.StartSet
            || !SnapBarCatalog.AvailableSets(settings).Contains(_snapBarSet))
        {
            _snapBarSet = settings.SnapBarLayouts.StartSet;
        }

        UpdateHooks();
        _monitors.Rebuild(settings);
        _overlays.Sync(_monitors.Monitors, Palette());
        if (!settings.Enabled)
        {
            HidePopups();
        }

        if (previous.Corners != settings.Corners)
        {
            foreach (var record in _tracker.Records)
            {
                if (settings.Corners == CornerStyle.System)
                {
                    SetDwmInt(record.Hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_DEFAULT);
                }
                else
                {
                    WindowPlacer.ApplyCorners(record.Hwnd, settings.Corners);
                }
            }
        }

        if (settings.KeepWindowsInZones)
        {
            ReapplyAll(requireInPlace: true); // live: moving the gap slider re-flows snapped windows
        }

        _groups.RefreshAll();
    }

    public void OnDisplayChanged()
    {
        CancelDrag();
        HidePopups();
        _monitors.Rebuild(_settings);
        _overlays.Sync(_monitors.Monitors, Palette());
        if (_settings.KeepWindowsInZones)
        {
            ReapplyAll(requireInPlace: false);
        }

        _groups.RefreshAll();
    }

    public void OnVisualStateChanged()
    {
        _overlays.Sync(_monitors.Monitors, Palette());
        _groups.RefreshAll();
    }

    /// <summary>Convert windows Windows Snap had arranged into Enhanced Snap groups (rounded, spaced).</summary>
    public void AdoptArrangedWindows()
    {
        var arranged = WindowIcons.SnappableWindows(_settings.ExcludedApps, h => IsWindowArranged(h) && !IsIconic(h));
        foreach (var byMonitor in arranged.GroupBy(h => _monitors.FromWindow(h)?.Id ?? string.Empty))
        {
            var monitor = _monitors.FindById(byMonitor.Key);
            if (monitor is null)
            {
                continue;
            }

            var windows = byMonitor.Where(h => WindowPlacer.GetFrame(h) is not null).ToList();
            var fractions = windows.Select(h => GroupGeometry.ToFraction(WindowPlacer.GetFrame(h)!.Value, monitor.Display.WorkArea, 0)).ToArray();
            var layout = new LayoutDefinition("adopted-" + Guid.NewGuid().ToString("N")[..8], fractions, isCustom: true);
            for (int i = 0; i < windows.Count; i++)
            {
                SnapInto(windows[i], monitor, layout, [i], isFill: false, previousZones: null, assist: false);
            }

            Log.Info($"Adopted {windows.Count} window(s) arranged by Windows Snap on {monitor.Display.GdiDeviceName}");
        }
    }

    public void Preview(nint monitorHandle)
    {
        if (_drag is not null || !_settings.Enabled)
        {
            return;
        }

        MonitorZones? only = null;
        if (monitorHandle != 0)
        {
            only = _monitors.FromHandle(monitorHandle);
            if (only is null)
            {
                _monitors.Rebuild(_settings);
                _overlays.Sync(_monitors.Monitors, Palette());
                only = _monitors.FromHandle(monitorHandle);
            }
        }

        _overlays.Preview(only, TimeSpan.FromMilliseconds(1400));
    }

    public void OnTimer(nuint id)
    {
        switch (id)
        {
            case DragTimerId:
                UpdateDrag();
                TryRestoreDuringDrag();
                break;
            case FlyoutTimerId:
                CheckFlyoutHover();
                break;
            case SurfacesTimerId:
                KillTimer(_host, SurfacesTimerId);
                if (_assist?.IsVisible != true && _flyout?.IsVisible != true && _snapBar?.IsVisible != true)
                {
                    _surfaces.Release();
                }

                break;
        }
    }

    /// <summary>A text popup closed: one-shot timer (re-armed by every close) before the GPU devices are freed.</summary>
    private void ScheduleSurfaceRelease()
    {
        if (_surfaces.HasDevices)
        {
            SetTimer(_host, SurfacesTimerId, SurfacesIdleMs, 0);
        }
    }

    private OverlayPalette Palette() => OverlayPalette.Create(_system, _settings);

    private bool Replacing => _settings.Enabled && _settings.ReplaceWindowsSnap && TakeoverActive;

    private void UpdateHooks()
    {
        bool wanted = _settings.Enabled;
        if (wanted && _moveSizeHook == 0)
        {
            _moveSizeHook = SetWinEventHook(EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MOVESIZEEND, 0, &OnWinEvent, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            if (_moveSizeHook == 0)
            {
                Log.Error("SetWinEventHook(MOVESIZE) failed");
            }
        }
        else if (!wanted && _moveSizeHook != 0)
        {
            UnhookWinEvent(_moveSizeHook);
            _moveSizeHook = 0;
            CancelDrag();
        }
    }

    // ------------------------------------------------------------------ drag & drop

    [UnmanagedCallersOnly]
    private static void OnWinEvent(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        var self = _instance;
        if (self is null || hwnd == 0 || idObject != OBJID_WINDOW || idChild != CHILDID_SELF)
        {
            return;
        }

        try
        {
            switch (eventType)
            {
                case EVENT_SYSTEM_MOVESIZESTART:
                    self.OnMoveSizeStart(hwnd);
                    break;
                case EVENT_SYSTEM_MOVESIZEEND:
                    self.OnMoveSizeEnd(hwnd);
                    break;
                case EVENT_OBJECT_LOCATIONCHANGE when self._drag?.Hwnd == hwnd:
                    self.UpdateDrag();
                    break;
                case EVENT_OBJECT_LOCATIONCHANGE when self._resize?.Hwnd == hwnd:
                    self.UpdateJointResize();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"WinEvent 0x{eventType:X} failed", ex);
        }
    }

    private void OnMoveSizeStart(nint hwnd)
    {
        // The old move loop was ended so its cached snapped dimensions would stop competing
        // with us. The restarted loop belongs to this same gesture, not a new drag.
        if (_drag is { } resumed && resumed.Hwnd == hwnd && resumed.RestartInitiated && !resumed.RestartEventSeen
            && (resumed.RestoreHandoff is MoveHandoff.RestartPosted or MoveHandoff.Manual or MoveHandoff.Resumed))
        {
            resumed.RestartEventSeen = true;
            resumed.RestoreHandoff = MoveHandoff.Resumed;
            Win32.GetCursorPos(out var resumedCursor);
            if (WindowPlacer.GetFrame(hwnd) is { } resumedFrame)
                Log.Info($"Unsnap: native move restarted; anchorY={resumed.GrabCursor.Y - resumed.StartFrame.Top}, actualY={resumedCursor.Y - resumedFrame.Top}");
            else
                Log.Info("Unsnap: native move restarted");
            return;
        }

        var settings = _settings;
        if (!settings.Enabled || !WindowRules.IsSnappable(hwnd, settings.ExcludedApps))
        {
            Log.Debug($"MoveSizeStart 0x{hwnd:X} ignored (not snappable)");
            return;
        }

        CancelDrag();
        HidePopups();
        var frame = WindowPlacer.GetFrame(hwnd) ?? default;
        var group = _groups.Of(hwnd);

        if (IsResizeCursor())
        {
            if (group is not null && group.Members.Count >= 2)
            {
                // Joint resize: neighbours follow the edge being dragged (Windows "resize adjacent windows").
                _resize = new ResizeSession(hwnd, group, frame);
                _groups.ActiveResize = hwnd;
                InstallLocationHook(hwnd);
                EfficiencyMode.SetCurrentThreadHighQos(true);
            }
            else
            {
                _resizing = hwnd;
            }

            return;
        }

        Log.Debug($"MoveSizeStart 0x{hwnd:X} frame={frame}");
        Win32.GetCursorPos(out var cursor);
        var session = new DragSession(hwnd, frame, new PointI(cursor.X, cursor.Y));

        // WinEvent callbacks are asynchronous: the move loop may already have translated the window
        // before MOVESIZESTART is handled. Capture the remembered size before detaching the group,
        // and check the snapped dimensions rather than requiring the old screen coordinates.
        if (settings.RestoreSizeOnUnsnap && !IsZoomed(hwnd)
            && _tracker.TryGet(hwnd, out var record)
            && UnsnapGeometry.CanRestore(frame, record.Frame, group is not null)
            && _tracker.TryGetFloating(hwnd, out var floating))
        {
            session.OriginalFloating = floating;
            var press = Volatile.Read(ref _primaryPress);
            if (IsKeyDown(VK_LBUTTON) && press is not null && press.Hwnd == hwnd)
            {
                // MOVESIZESTART arrives asynchronously and may see the mouse already
                // below the title bar. Translate the original physical press Y to this frame.
                session.GrabCursor = UnsnapGeometry.PreserveVerticalGrab(frame, session.StartCursor, press.Frame, press.Point);
                Log.Info($"Unsnap: captured press Y={session.GrabCursor.Y - frame.Top}, move-start Y={session.StartCursor.Y - frame.Top}");
            }
        }

        if (group is not null)
        {
            _groups.Leave(hwnd); // the frame closes around the remaining windows right away
        }

        // Wait for real motion before handing off the native move loop. Never repeatedly
        // resize while Windows owns the old snapped rectangle.

        _drag = session;
        InstallLocationHook(hwnd);
        SetTimer(_host, DragTimerId, DragTimerMs, 0);
        EfficiencyMode.SetCurrentThreadHighQos(true);
        UpdateDrag();
    }

    private void TryRestoreDuringDrag()
    {
        if (_drag is not { OriginalFloating: { } floating } drag)
        {
            return;
        }

        bool held = IsKeyDown(VK_LBUTTON);
        Win32.GetCursorPos(out var point);
        var cursor = new PointI(point.X, point.Y);

        // If a custom title bar does not accept a fresh native caption move, finish this gesture
        // ourselves, moving only the already-restored frame (SWP_NOSIZE). No resize tug-of-war.
        if (drag.RestoreHandoff is MoveHandoff.RestartPosted or MoveHandoff.Manual)
        {
            if (!held)
            {
                if (!IsInNativeMoveSize(drag.Hwnd))
                {
                    OnMoveSizeEnd(drag.Hwnd);
                }
                return;
            }
            if (IsInNativeMoveSize(drag.Hwnd))
            {
                drag.RestoreHandoff = MoveHandoff.Resumed;
                return;
            }
            if (drag.RestoreHandoff == MoveHandoff.RestartPosted &&
                Environment.TickCount64 - drag.HandoffAt < NativeRestartGraceMs)
            {
                return;
            }
            drag.RestoreHandoff = MoveHandoff.Manual;
            if (IsKeyDown(VK_ESCAPE))
            {
                WindowPlacer.RestoreFloatingFrame(drag.Hwnd, drag.StartFrame);
                CancelDrag();
                return;
            }
            if (WindowPlacer.GetFrame(drag.Hwnd) is { } actual)
            {
                var target = UnsnapGeometry.FrameUnderCursor(drag.StartFrame, drag.GrabCursor, cursor, actual.Width, actual.Height);
                if (actual.Left != target.Left || actual.Top != target.Top)
                {
                    WindowPlacer.MoveFloatingFrame(drag.Hwnd, target);
                }
            }
            return;
        }

        // Only the old loop's end may perform the one-time resize. If cancel fails,
        // let the normal drop-time fallback restore the size rather than fighting the loop.
        if (drag.RestoreHandoff == MoveHandoff.CancelPosted)
        {
            if (drag.OldMoveEnded && !IsInNativeMoveSize(drag.Hwnd))
            {
                if (held)
                    CompleteRestoreHandoff(drag);
                else
                    OnMoveSizeEnd(drag.Hwnd);
            }
            return;
        }

        if (drag.RestoreHandoff != MoveHandoff.None || !held || !_settings.RestoreSizeOnUnsnap
            || IsZoomed(drag.Hwnd) || IsIconic(drag.Hwnd))
        {
            return;
        }

        uint dpi = (uint)(_monitors.FromPoint(cursor)?.Display.Dpi ?? MonitorDpi(drag.Hwnd));
        bool moved = Math.Abs(cursor.X - drag.StartCursor.X) > GetSystemMetricsForDpi(SM_CXDRAG, dpi)
            || Math.Abs(cursor.Y - drag.StartCursor.Y) > GetSystemMetricsForDpi(SM_CYDRAG, dpi);
        if (!moved || !IsInNativeMoveSize(drag.Hwnd) || WindowPlacer.GetFrame(drag.Hwnd) is not { } current)
        {
            return;
        }

        double factor = dpi / (double)Math.Max(1, floating.Dpi);
        int width = (int)Math.Round(floating.Width * factor);
        int height = (int)Math.Round(floating.Height * factor);
        if (Math.Abs(current.Width - width) <= 2 && Math.Abs(current.Height - height) <= 2)
        {
            drag.RestoreHandoff = MoveHandoff.Resumed;
            return;
        }

        drag.RestoreHandoff = MoveHandoff.CancelPosted;
        if (!Win32.PostMessage(drag.Hwnd, CancelNativeMove, 0, 0))
        {
            drag.RestoreHandoff = MoveHandoff.Abandoned;
        }
    }

    /// <summary>Called only after the previous native move loop actually ended, and only once per gesture.</summary>
    private void CompleteRestoreHandoff(DragSession drag)
    {
        if (drag.RestoreHandoff != MoveHandoff.CancelPosted || drag.OriginalFloating is not { } floating
            || !IsKeyDown(VK_LBUTTON) || IsInNativeMoveSize(drag.Hwnd))
        {
            return;
        }

        Win32.GetCursorPos(out var point);
        var cursor = new PointI(point.X, point.Y);
        double factor = (_monitors.FromPoint(cursor)?.Display.Dpi ?? MonitorDpi(drag.Hwnd)) / (double)Math.Max(1, floating.Dpi);
        int width = (int)Math.Round(floating.Width * factor);
        int height = (int)Math.Round(floating.Height * factor);
        var target = UnsnapGeometry.FrameUnderCursor(drag.StartFrame, drag.GrabCursor, cursor, width, height);

        // Set the state before SetWindowPos: a LocationChange may be delivered immediately.
        drag.RestartInitiated = true;
        drag.RestoreHandoff = MoveHandoff.RestartPosted;
        drag.HandoffAt = Environment.TickCount64;
        WindowPlacer.RestoreFloatingFrame(drag.Hwnd, target);
        Log.Info($"Unsnap: old move ended, restored window once to {width}x{height}; anchorY={drag.GrabCursor.Y - drag.StartFrame.Top}");

        // SetWindowPos can take a few milliseconds in another process. If the pointer
        // moved while the resize was being applied, align once (move only) BEFORE
        // posting the new caption press, so that the native loop inherits the same grip.
        Win32.GetCursorPos(out var latest);
        if (IsKeyDown(VK_LBUTTON) && WindowPlacer.GetFrame(drag.Hwnd) is { } restored && !restored.IsEmpty)
        {
            cursor = new PointI(latest.X, latest.Y);
            var aligned = UnsnapGeometry.FrameUnderCursor(drag.StartFrame, drag.GrabCursor, cursor, restored.Width, restored.Height);
            if (restored.Left != aligned.Left || restored.Top != aligned.Top)
                WindowPlacer.MoveFloatingFrame(drag.Hwnd, aligned, asynchronous: false);
            Log.Info($"Unsnap: pre-restart anchorY={cursor.Y - aligned.Top}");
        }

        // At the same pointer location, re-enter the native caption move with the new size.
        // Only post when the original physical button is still down.
        if (IsKeyDown(VK_LBUTTON) && cursor.X is >= short.MinValue and <= short.MaxValue
            && cursor.Y is >= short.MinValue and <= short.MaxValue)
        {
            nint packed = (nint)(((cursor.Y & 0xFFFF) << 16) | (cursor.X & 0xFFFF));
            if (Win32.PostMessage(drag.Hwnd, RestartNativeMove, CaptionHit, packed))
            {
                return;
            }
        }

        drag.RestoreHandoff = MoveHandoff.Manual;
    }

    private void InstallLocationHook(nint hwnd)
    {
        uint thread = Win32.GetWindowThreadProcessId(hwnd, out uint pid);
        _locationHook = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, 0, &OnWinEvent, pid, thread, WINEVENT_OUTOFCONTEXT);
    }

    private void UpdateDrag()
    {
        var drag = _drag;
        if (drag is null)
        {
            return;
        }

        if (!IsWindow(drag.Hwnd))
        {
            CancelDrag();
            return;
        }

        Win32.GetCursorPos(out var p);
        DragStep(drag, new PointI(p.X, p.Y), IsKeyDown(VK_SHIFT), IsKeyDown(VK_CONTROL));
    }

    /// <summary>One step of a drag with the pointer at <paramref name="cursor"/> (also test mode's simulated drag steps).</summary>
    private void DragStep(DragSession drag, PointI cursor, bool shift, bool ctrl)
    {
        var settings = _settings;
        bool zonesActive = settings.Activation == ActivationMode.HoldShift ? shift : !shift;
        var monitor = _monitors.FromPoint(cursor);
        if (monitor is null || monitor.Zones.Length == 0)
        {
            return;
        }

        // UPDATE: Non-primary mouse button / middle button activation and mouse-wheel layout switching (FancyZones parity).
        if (zonesActive)
        {
            drag.Edge = null;
            HideSnapBar(animate: true);
            UpdateZones(drag, monitor, cursor, ctrl, settings);
            return;
        }

        if (drag.ZonesActive)
        {
            drag.ZonesActive = false;
            drag.Selection = [];
            drag.SpanAnchor = -1;
            _overlays.HideAll(animate: true);
        }

        if (!Replacing)
        {
            HideSnapBar(animate: false);
            return; // Windows Snap still owns edges and the snap bar
        }

        // The move loop starts as soon as a title bar is pressed: a plain click there is no drag, and doesn't bring up
        // the pop down. Like Windows', it waits until the pointer has moved past the drag threshold.
        if (!drag.Moved)
        {
            uint dpi = (uint)monitor.Display.Dpi;
            drag.Moved = Math.Abs(cursor.X - drag.StartCursor.X) > GetSystemMetricsForDpi(SM_CXDRAG, dpi)
                || Math.Abs(cursor.Y - drag.StartCursor.Y) > GetSystemMetricsForDpi(SM_CYDRAG, dpi);
            if (settings.SnapBar)
            {
                UpdateArmed(drag, monitor, cursor, null); // where the press is decides, not where the threshold is passed
            }
        }

        if (drag.Moved && StepSnapBar(drag, monitor, cursor, settings))
        {
            return; // the expanded pop down has the pointer
        }

        // Screen edges first (sides → halves, corners → quarters, top → fill), then the empty space of a group
        // under the pointer (Windows Snap fills that gap when the window is dropped there).
        var target = settings.EdgeSnapping ? EdgeTarget(monitor, cursor) : null;
        if (target is null && settings.JoinGroupOnDrag && _groups.EmptyZoneAt(cursor, monitor.Id) is { } gap)
        {
            target = new EdgeSnap(monitor, gap.Group.Layout, gap.Zone, gap.Rect, gap.Group);
        }

        if (target != drag.Edge)
        {
            drag.Edge = target;
            _overlays.ShowTarget(monitor, target?.Rect, drag.Hwnd);
        }
    }

    private void UpdateZones(DragSession drag, MonitorZones monitor, PointI cursor, bool ctrl, AppSettings settings)
    {
        if (!drag.ZonesActive || drag.Monitor?.Id != monitor.Id)
        {
            if (drag.Monitor?.Id != monitor.Id)
            {
                drag.SpanAnchor = -1;
                drag.Selection = [];
            }

            drag.ZonesActive = true;
            drag.Monitor = monitor;
            _overlays.ShowFor(monitor, settings.ShowZonesOnAllMonitors, drag.Hwnd);
        }

        int zone = ZoneMath.HitTest(monitor.Zones, cursor);
        int[] selection;
        if (ctrl && settings.SpanWithCtrl && zone >= 0)
        {
            if (drag.SpanAnchor < 0)
            {
                drag.SpanAnchor = drag.Selection.Length == 1 ? drag.Selection[0] : zone;
            }

            selection = ZoneMath.SpanSelection(monitor.Zones, drag.SpanAnchor, zone);
        }
        else
        {
            drag.SpanAnchor = -1;
            selection = zone >= 0 ? [zone] : [];
        }

        if (!selection.AsSpan().SequenceEqual(drag.Selection))
        {
            Log.Debug($"Drag target {monitor.Display.GdiDeviceName} zones=[{string.Join(',', selection)}] cursor={cursor}");
            drag.Selection = selection;
            _overlays.SetTarget(monitor, selection.Length > 0 ? ZoneMath.UnionOf(monitor.Zones, selection) : null);
        }
    }

    /// <summary>Windows-style edge snapping: sides → halves, corners → quarters, top → rounded fill.</summary>
    private EdgeSnap? EdgeTarget(MonitorZones monitor, PointI cursor)
    {
        float scale = (float)monitor.Display.Scale;
        var b = monitor.Display.Bounds;
        int reach = Math.Max(2, (int)(6 * scale));
        int corner = Math.Max((int)(96 * scale), b.Height / 8);
        bool left = cursor.X <= b.Left + reach && !HasMonitorAt(new PointI(b.Left - 2, cursor.Y));
        bool right = cursor.X >= b.Right - 1 - reach && !HasMonitorAt(new PointI(b.Right + 1, cursor.Y));
        bool top = cursor.Y <= b.Top + reach && !HasMonitorAt(new PointI(cursor.X, b.Top - 2));
        bool topCorner = cursor.Y <= b.Top + corner;
        bool bottomCorner = cursor.Y >= b.Bottom - corner;

        LayoutDefinition? layout = null;
        int zone = -1;
        if (left || right)
        {
            if (topCorner || bottomCorner)
            {
                layout = LayoutCatalog.FindBuiltIn(LayoutCatalog.Quarters);
                zone = (topCorner ? 0 : 2) + (right ? 1 : 0);
            }
            else
            {
                layout = LayoutCatalog.FindBuiltIn(LayoutCatalog.Halves);
                zone = right ? 1 : 0;
            }
        }
        else if (top)
        {
            layout = LayoutCatalog.FindBuiltIn(LayoutCatalog.Full);
            zone = 0;
        }

        return layout is null ? null : new EdgeSnap(monitor, layout, zone, TargetRect(monitor, layout, [zone]));
    }

    private bool HasMonitorAt(PointI point) =>
        Win32.MonitorFromPoint(new POINT(point.X, point.Y), Win32.MONITOR_DEFAULTTONULL) != 0;

    /// <summary>
    /// The pop down while a window is dragged, like Windows' snap bar: it peeks — only its bottom edge shows at the top
    /// of the screen — once the pointer comes within <see cref="PeekShowEpx"/> of the top, slides all the way down when
    /// the pointer reaches the top (<see cref="SnapBarTriggered"/>), back up to peeking when the pointer leaves it, and
    /// away beyond <see cref="PeekHideEpx"/>. Returns true while the expanded pop down has the pointer (no edge target
    /// then: the pointer at the top would otherwise preview a fill under it).
    /// </summary>
    private bool StepSnapBar(DragSession drag, MonitorZones monitor, PointI cursor, AppSettings settings)
    {
        var bar = _snapBar is { IsShown: true } shown ? shown : null;
        if (bar is not null && (!settings.SnapBar || bar.Monitor?.Id != monitor.Id))
        {
            HideSnapBar(animate: true); // turned off, or the pointer went to another display
            bar = null;
        }

        if (!settings.SnapBar)
        {
            return false;
        }

        if (bar is { IsExpanded: true })
        {
            bar.UpdatePointer(cursor); // ZoneHovered previews the hovered zone on screen
            var panel = bar.PanelBounds;
            int near = (int)(SnapBarNearEpx * monitor.Display.Scale);
            bool nearPanel = cursor.Y <= panel.Bottom + near && cursor.X >= panel.Left - near && cursor.X <= panel.Right + near;
            if (nearPanel || InSnapBarBand(monitor, cursor, out _)) // the band too: on an ultrawide it reaches past the panel
            {
                drag.Edge = null;
                return true;
            }

            bar.Collapse();
            _snapBarOpen = false;
        }

        if (SnapBarTriggered(drag, monitor, cursor, bar))
        {
            _overlays.HideAll(animate: false);
            drag.Edge = null;
            if (bar is null)
            {
                ShowSnapBar(drag.Hwnd, monitor, expand: true);
            }
            else
            {
                bar.Expand();
                Log.Debug($"Snap bar expanded: {bar.Describe()}");
            }

            _snapBarOpen = _snapBar?.SetCount > 1; // the wheel is held back only when it has another set to show
            _snapBar?.UpdatePointer(cursor);
            return true;
        }

        bool peek = PeekWanted(drag, monitor, cursor, shown: bar is not null);
        if (peek && bar is null)
        {
            ShowSnapBar(drag.Hwnd, monitor, expand: false);
        }
        else if (!peek && bar is not null)
        {
            HideSnapBar(animate: true);
        }

        return false;
    }

    /// <summary>
    /// Whether the pop down peeks: the pointer within <see cref="PeekShowEpx"/> of the top of the work area (Windows'
    /// peeks as soon as a dragged window nears the top), until it is beyond <see cref="PeekHideEpx"/>. Below another
    /// display a pointer on its way up only passes through: it has to stay within reach for <see cref="SnapBarRestMs"/>.
    /// </summary>
    private bool PeekWanted(DragSession drag, MonitorZones monitor, PointI cursor, bool shown)
    {
        int reach = (int)((shown ? PeekHideEpx : PeekShowEpx) * monitor.Display.Scale);
        if (cursor.Y > monitor.Display.WorkArea.Top + reach)
        {
            drag.PeekSince = 0;
            return false;
        }

        if (shown || !HasMonitorAt(new PointI(cursor.X, monitor.Display.Bounds.Top - 2)))
        {
            return true;
        }

        long now = Environment.TickCount64;
        if (drag.PeekSince == 0)
        {
            drag.PeekSince = now;
        }

        return now - drag.PeekSince >= SnapBarRestMs;
    }

    /// <summary>
    /// The pointer reached the top centre of a display (the middle 36 %), or the edge of the peeking pop down: it slides
    /// all the way down. Against the screen's own top edge at once — the edge stops the pointer, so a 4 epx band is easy
    /// to hit. Where another display sits above, nothing stops it there and a pointer on its way up just passes through:
    /// the band is 12 epx and the pointer has to rest in it for <see cref="SnapBarRestMs"/> first (the drag timer keeps
    /// checking while it rests). A drag that starts in the band (a maximized window taken by its title bar) has to leave
    /// it first, or the pop down would open under the pointer before the window has moved.
    /// </summary>
    private bool SnapBarTriggered(DragSession drag, MonitorZones monitor, PointI cursor, LayoutFlyout? bar)
    {
        bool centre = InSnapBarBand(monitor, cursor, out bool displayAbove);
        bool strip = cursor.Y <= monitor.Display.WorkArea.Top + (int)(LayoutFlyout.PeekVisibleEpx * monitor.Display.Scale);
        bool edge = strip && bar is { IsPeeking: true } && cursor.X >= bar.PanelBounds.Left && cursor.X < bar.PanelBounds.Right;
        UpdateArmed(drag, monitor, cursor, bar);
        if (!centre && !edge)
        {
            drag.SnapBarSince = 0;
            return false;
        }

        if (!drag.SnapBarArmed)
        {
            return false;
        }

        if (!displayAbove)
        {
            return true;
        }

        long now = Environment.TickCount64;
        if (drag.SnapBarSince == 0)
        {
            drag.SnapBarSince = now;
        }

        return now - drag.SnapBarSince >= SnapBarRestMs;
    }

    /// <summary>
    /// Arms the drag once the pointer is clear of what opens the pop down: the top centre band, and the strip its peeking
    /// edge takes — under the panel once it shows, anywhere before it does, as it is about to show there. Checked from the
    /// press on, before the pointer moves past the drag threshold, so where the drag starts decides.
    /// </summary>
    private void UpdateArmed(DragSession drag, MonitorZones monitor, PointI cursor, LayoutFlyout? bar)
    {
        if (drag.SnapBarArmed || InSnapBarBand(monitor, cursor, out _))
        {
            return;
        }

        bool strip = cursor.Y <= monitor.Display.WorkArea.Top + (int)(LayoutFlyout.PeekVisibleEpx * monitor.Display.Scale);
        bool underPeek = strip && (bar is null || (cursor.X >= bar.PanelBounds.Left && cursor.X < bar.PanelBounds.Right));
        drag.SnapBarArmed = !underPeek;
    }

    /// <summary>The top centre of a display, its middle 36 %: 4 epx against the screen's own top edge, 12 below another display.</summary>
    private bool InSnapBarBand(MonitorZones monitor, PointI cursor, out bool displayAbove)
    {
        var bounds = monitor.Display.Bounds;
        displayAbove = HasMonitorAt(new PointI(cursor.X, bounds.Top - 2));
        return cursor.Y <= bounds.Top + (int)((displayAbove ? 12 : 4) * monitor.Display.Scale)
            && Math.Abs(cursor.X - bounds.CenterX) <= bounds.Width * 0.18;
    }

    /// <summary>Where a zone of a layout lands on a monitor: an existing group's (resized) zone, else the template.</summary>
    private RectI TargetRect(MonitorZones monitor, LayoutDefinition layout, int[] zones)
    {
        var group = _groups.Groups.Where(g => g.MonitorId == monitor.Id && g.Layout.Id == layout.Id).OrderByDescending(g => g.LastUsed).FirstOrDefault();
        if (group is not null)
        {
            return _groups.MemberRect(group, zones);
        }

        var s = _settings;
        var rects = ZoneMath.ComputeZones(layout, monitor.Display.WorkArea, monitor.Display.Scale, s.Gap, s.Margin);
        return ZoneMath.UnionOf(rects, zones);
    }

    private void OnMoveSizeEnd(nint hwnd)
    {
        if (_resize is { } resize && resize.Hwnd == hwnd)
        {
            FinishJointResize(resize);
            return;
        }

        if (_resizing == hwnd)
        {
            _resizing = 0;
            if (_tracker.TryGet(hwnd, out var resized) && !SnapTracker.IsInPlace(resized))
            {
                _groups.Leave(hwnd);
                _tracker.Remove(hwnd);
            }

            return;
        }

        var drag = _drag;
        if (drag is null || drag.Hwnd != hwnd)
        {
            return;
        }

        // Our deliberate cancel is not a drop. Wait until the old move loop has exited,
        // resize once, then continue the original mouse gesture.
        if (drag.RestoreHandoff == MoveHandoff.CancelPosted && IsKeyDown(VK_LBUTTON) && !IsKeyDown(VK_ESCAPE))
        {
            drag.OldMoveEnded = true;
            CompleteRestoreHandoff(drag);
            return;
        }

        if ((drag.RestoreHandoff is MoveHandoff.RestartPosted or MoveHandoff.Manual)
            && IsKeyDown(VK_LBUTTON) && !IsKeyDown(VK_ESCAPE))
        {
            return;
        }

        UpdateDrag(); // final modifier/cursor state
        var flyoutTarget = _snapBar is { IsShown: true, IsExpanded: true } bar ? bar.Hovered : null;
        var flyoutMonitor = flyoutTarget is not null ? _snapBar?.Monitor : null;
        EndDragSession();
        HideSnapBar(animate: true);
        _overlays.HideAll(animate: true);

        Win32.GetCursorPos(out var p);
        var cursor = new PointI(p.X, p.Y);
        var frame = WindowPlacer.GetFrame(hwnd) ?? default;
        long dx = cursor.X - drag.StartCursor.X;
        long dy = cursor.Y - drag.StartCursor.Y;
        bool cancelled = (dx * dx) + (dy * dy) > 64 && frame.NearlyEquals(drag.StartFrame, 1);
        Log.Debug($"MoveSizeEnd 0x{hwnd:X} zonesActive={drag.ZonesActive} zones=[{string.Join(',', drag.Selection)}] edge={drag.Edge?.Layout.Id} cancelled={cancelled}");
        if (cancelled)
        {
            return;
        }

        // If the window is re-snapped, keep its pre-first-snap size even if a lifecycle event
        // removed the tracker record during the drag.
        if (drag.OriginalFloating is { } original)
        {
            _tracker.RememberFloating(hwnd, original);
        }

        if (drag.ZonesActive && drag.Selection.Length > 0 && drag.Monitor is not null)
        {
            SnapInto(hwnd, drag.Monitor, drag.Monitor.Layout, drag.Selection, isFill: false, previousZones: null, assist: true);
            return;
        }

        if (flyoutTarget is { } target && flyoutMonitor is not null)
        {
            SnapInto(hwnd, flyoutMonitor, target.Layout, [target.Zone], isFill: false, previousZones: null, assist: true);
            return;
        }

        if (drag.Edge is { } edge && (edge.Group is null || _settings.JoinGroupOnDrag))
        {
            bool fill = edge.Layout.Id == LayoutCatalog.Full;
            SnapInto(hwnd, edge.Monitor, edge.Layout, [edge.Zone], isFill: fill, previousZones: null, assist: !fill, into: edge.Group);
            return;
        }

        // Dropped outside any target: the system move loop can overwrite the early SetWindowPos.
        // Use the drag's own snapshot, even if the tracking record was already removed.
        if (drag.OriginalFloating is { } floating)
        {
            var (width, height) = ScaleFloating(hwnd, floating);
            if (Math.Abs(frame.Width - width) > 2 || Math.Abs(frame.Height - height) > 2)
            {
                WindowPlacer.RestoreFloatingFrame(hwnd, UnsnapGeometry.FrameUnderCursor(drag.StartFrame, drag.GrabCursor, cursor, width, height));
                Log.Debug($"Unsnap end 0x{hwnd:X}: restoring {width}x{height}");
            }
        }

        _tracker.Remove(hwnd);
    }

    private void UpdateJointResize()
    {
        if (_resize is not { } resize || !_groups.Groups.Contains(resize.Group))
        {
            return;
        }

        var frame = WindowPlacer.GetFrame(resize.Hwnd);
        if (frame is null || !resize.Group.Members.TryGetValue(resize.Hwnd, out var zones))
        {
            return;
        }

        var f = frame.Value;
        var member = resize.Group.MemberFraction(zones);
        foreach (var divider in resize.Group.MemberDividers())
        {
            bool vertical = divider.Orientation == DividerOrientation.Vertical;
            bool overlaps = vertical
                ? Math.Min(member.Bottom, divider.End) - Math.Max(member.Y, divider.Start) > 1e-3
                : Math.Min(member.Right, divider.End) - Math.Max(member.X, divider.Start) > 1e-3;
            if (!overlaps)
            {
                continue;
            }

            // Which of the window's edges sits on this divider, and where is it now?
            int? edge = null;
            if (vertical && Math.Abs(member.Right - divider.Position) < 1e-3 && f.Right != resize.StartFrame.Right)
            {
                edge = f.Right + (Gap(resize.Group) / 2);
            }
            else if (vertical && Math.Abs(member.X - divider.Position) < 1e-3 && f.Left != resize.StartFrame.Left)
            {
                edge = f.Left - (Gap(resize.Group) / 2);
            }
            else if (!vertical && Math.Abs(member.Bottom - divider.Position) < 1e-3 && f.Bottom != resize.StartFrame.Bottom)
            {
                edge = f.Bottom + (Gap(resize.Group) / 2);
            }
            else if (!vertical && Math.Abs(member.Y - divider.Position) < 1e-3 && f.Top != resize.StartFrame.Top)
            {
                edge = f.Top - (Gap(resize.Group) / 2);
            }

            if (edge is { } pixel)
            {
                _groups.FollowEdge(resize.Group, resize.Hwnd, divider, pixel);
                return;
            }
        }
    }

    private int Gap(SnapGroup group)
    {
        var monitor = _monitors.FindById(group.MonitorId);
        return monitor is null ? 0 : ZoneMath.Inner(monitor.Display.WorkArea, monitor.Display.Scale, _settings.Gap, _settings.Margin).Gap;
    }

    private void FinishJointResize(ResizeSession resize)
    {
        _resize = null;
        _groups.ActiveResize = 0;
        if (_locationHook != 0)
        {
            UnhookWinEvent(_locationHook);
            _locationHook = 0;
        }

        EfficiencyMode.SetCurrentThreadHighQos(false);
        if (_groups.Groups.Contains(resize.Group))
        {
            _groups.FinishResize(resize.Group); // snap every member, including the resized one, onto the grid
        }
    }

    private void CancelDrag()
    {
        if (_drag is null)
        {
            return;
        }

        EndDragSession();
        HideSnapBar(animate: false);
        _overlays.HideAll(animate: false);
    }

    private void EndDragSession()
    {
        _drag = null;
        if (_locationHook != 0)
        {
            UnhookWinEvent(_locationHook);
            _locationHook = 0;
        }

        KillTimer(_host, DragTimerId);
        EfficiencyMode.SetCurrentThreadHighQos(false);
    }

    private static bool IsResizeCursor()
    {
        var info = new CURSORINFO { cbSize = (uint)sizeof(CURSORINFO) };
        return GetCursorInfo(ref info) && Array.IndexOf(ResizeCursors, info.hCursor) >= 0;
    }

    // ------------------------------------------------------------------ snap layouts flyout

    /// <summary>The pointer rested on a window's maximize button (from the input thread).</summary>
    public void OnMaximizeHover(nint hwnd)
    {
        if (!WatchMaximizeHover || _drag is not null || _flyout?.IsVisible == true || _assist?.IsVisible == true
            || !WindowRules.IsSnappable(hwnd, _settings.ExcludedApps))
        {
            return;
        }

        var monitor = _monitors.FromWindow(hwnd);
        if (monitor is null)
        {
            return;
        }

        Win32.GetCursorPos(out var p);
        ShowFlyout(hwnd, monitor, new PointI(p.X, p.Y), sticky: false);
    }

    /// <summary>Win + Z: snap layouts for the active window, anchored at its maximize button.</summary>
    public void OnWinZ(nint hwnd)
    {
        if (!HandleWinZ || !WindowRules.IsSnappable(hwnd, _settings.ExcludedApps))
        {
            return;
        }

        var monitor = _monitors.FromWindow(hwnd);
        var frame = WindowPlacer.GetFrame(hwnd);
        if (monitor is null || frame is null)
        {
            return;
        }

        float scale = (float)monitor.Display.Scale;
        var anchor = new PointI(frame.Value.Right - (int)(69 * scale), frame.Value.Top + (int)(16 * scale));
        ShowFlyout(hwnd, monitor, anchor, sticky: true);
    }

    /// <summary>
    /// Snap layouts on the maximize button or Win + Z: snap suggestions, then the same sets as the pop down
    /// (<see cref="SnapBarSetsFor"/>), opening on the one picked last in either.
    /// </summary>
    private void ShowFlyout(nint hwnd, MonitorZones monitor, PointI anchor, bool sticky)
    {
        if (_flyout is null)
        {
            var flyout = new LayoutFlyout(_composition, _surfaces);
            flyout.ZoneHovered += (m, layout, zone) => OnFlyoutZoneHovered(flyout, m, layout, zone);
            flyout.ZoneChosen += OnFlyoutZoneChosen;
            flyout.SuggestionChosen += OnFlyoutSuggestionChosen;
            flyout.SetChanged += (set, how) => OnSetChanged(flyout, "Flyout", set, how);
            _flyout = flyout;
        }

        HideAssist();
        _flyoutSticky = sticky;
        _flyoutAwayTicks = 0;
        var recent = WindowIcons.SnappableWindows(_settings.ExcludedApps, h => h != hwnd && !IsIconic(h));
        var sets = SnapBarSetsFor(monitor);
        _flyout.ShowFor(hwnd, monitor, anchor, _groups.Theme, recent, sets, SnapBarCatalog.IndexOf(sets, _snapBarSet));
        SetTimer(_host, FlyoutTimerId, 120, 0);
        _popupOpen = sticky; // hover flyouts dismiss by pointer; Win + Z ones by Esc / outside click
        Log.Debug($"Flyout on {monitor.Display.GdiDeviceName}: {_flyout.Describe()}");
    }

    /// <summary>The pop down while a window is dragged: one gallery, with the flyout’s last selected group first.</summary>
    private void ShowSnapBar(nint hwnd, MonitorZones monitor, bool expand)
    {
        if (_snapBar is null)
        {
            var bar = new LayoutFlyout(_composition, _surfaces, snapBar: true);
            bar.ZoneHovered += (m, layout, zone) => OnFlyoutZoneHovered(bar, m, layout, zone);
            bar.SetChanged += (set, how) => OnSetChanged(bar, "Snap bar", set, how);
            _snapBar = bar;
        }

        // Some transparency changes are not broadcast with the expected WM_SETTINGCHANGE area.
        // Re-read once per opening, never per drag frame, before resolving the Acrylic fallback.
        if (_system.Refresh())
        {
            OnVisualStateChanged();
        }

        HideAssist();
        var sets = SnapBarSetsFor(monitor);
        _snapBar.ShowBar(hwnd, monitor, _groups.Theme, sets, SnapBarCatalog.IndexOf(sets, _snapBarSet), expand);
        Log.Debug($"Snap bar {(expand ? "expanded" : "peeking")} on {monitor.Display.GdiDeviceName}: {_snapBar.Describe()}");
    }

    /// <summary>
    /// The sets both menus offer on a display — default, top and bottom, the user's own — from one source, so the
    /// maximize button, Win + Z and the drag to the top always offer the same.
    /// </summary>
    private List<SnapBarGroup> SnapBarSetsFor(MonitorZones monitor)
    {
        var work = monitor.Display.WorkArea;
        return SnapBarCatalog.Groups(_settings, work.Width, work.Height, monitor.Display.Scale, monitor.Layout);
    }

    /// <summary>
    /// A set picked in the flyout is shown first in both menus next time, until the engine restarts. It doesn't change the
    /// set they start with (Settings, Layouts): that stays the user's choice.
    /// </summary>
    private void OnSetChanged(LayoutFlyout source, string name, SnapBarSet set, string how)
    {
        _snapBarSet = set;
        Log.Debug($"{name} set by {how}: {source.Describe()}");
    }

    /// <summary>The mouse wheel turned while the pop down was down during a drag (from the input thread): next or previous set.</summary>
    public void OnSnapBarWheel(int step)
    {
        if (_snapBar is { IsShown: true, IsExpanded: true } bar)
        {
            bar.CycleSet(step);
        }
    }

    private void HideFlyout()
    {
        if (_flyout?.IsVisible == true)
        {
            _flyout.Hide();
            _overlays.HideAll(animate: false);
        }

        KillTimer(_host, FlyoutTimerId);
        _popupOpen = _assist?.IsVisible == true;
        ScheduleSurfaceRelease(); // suggestion icons, tab names
    }

    /// <summary>The pop down slides away (or goes at once); a zone it was previewing goes with it.</summary>
    private void HideSnapBar(bool animate)
    {
        _snapBarOpen = false;
        if (_snapBar is not { IsVisible: true } bar)
        {
            return;
        }

        if (bar.Hovered is not null && bar.Monitor is { } monitor)
        {
            _overlays.ShowTarget(monitor, null, 0);
        }

        if (animate)
        {
            bar.HideAnimated();
        }
        else
        {
            bar.Hide();
        }

        ScheduleSurfaceRelease(); // tab names
    }

    private void CheckFlyoutHover()
    {
        if (_flyout is not { IsVisible: true } flyout)
        {
            KillTimer(_host, FlyoutTimerId);
            return;
        }

        if (_flyoutSticky)
        {
            return;
        }

        Win32.GetCursorPos(out var p);
        var cursor = new PointI(p.X, p.Y);
        float scale = (float)(_monitors.FromPoint(cursor)?.Display.Scale ?? 1);
        long dx = cursor.X - flyout.Anchor.X;
        long dy = cursor.Y - flyout.Anchor.Y;
        bool nearAnchor = (dx * dx) + (dy * dy) <= (long)(48 * scale * 48 * scale);
        bool bridge = cursor.Y >= flyout.Anchor.Y && cursor.Y <= flyout.Bounds.Top + 4 && cursor.X >= flyout.Bounds.Left && cursor.X <= flyout.Bounds.Right;
        _flyoutAwayTicks = flyout.Contains(cursor) || nearAnchor || bridge ? 0 : _flyoutAwayTicks + 1;
        if (_flyoutAwayTicks >= 3)
        {
            HideFlyout();
        }
    }

    private void OnFlyoutZoneHovered(LayoutFlyout source, MonitorZones monitor, LayoutDefinition? layout, int zone)
    {
        if (layout is null || zone < 0)
        {
            _overlays.ShowTarget(monitor, null, 0);
            return;
        }

        _overlays.ShowTarget(monitor, TargetRect(monitor, layout, [zone]), source.Hwnd);
        if (_drag is { } drag)
        {
            drag.Edge = null;
        }
    }

    private void OnFlyoutZoneChosen(nint hwnd, MonitorZones monitor, LayoutDefinition layout, int zone)
    {
        HideFlyout();
        if (IsWindow(hwnd))
        {
            SnapInto(hwnd, monitor, layout, [zone], isFill: false, previousZones: null, assist: true);
        }
    }

    /// <summary>A snap suggestion: the window and the suggested apps snap together as one group, the window in front.</summary>
    private void OnFlyoutSuggestionChosen(MonitorZones monitor, SnapSuggestion suggestion)
    {
        HideFlyout();
        nint hwnd = suggestion.Windows[0];
        if (!IsWindow(hwnd) || !SnapInto(hwnd, monitor, suggestion.Layout, [0], isFill: false, previousZones: null, assist: false))
        {
            return;
        }

        var group = _groups.Of(hwnd);
        for (int zone = 1; zone < suggestion.Windows.Length; zone++)
        {
            nint other = suggestion.Windows[zone];
            if (!IsWindow(other))
            {
                continue;
            }

            if (IsIconic(other))
            {
                ShowWindow(other, SW_RESTORE);
            }

            SnapInto(other, monitor, suggestion.Layout, [zone], isFill: false, previousZones: null, assist: false, into: group);
        }

        if (_groups.Of(hwnd) is { } formed)
        {
            _groups.Raise(formed, hwnd);
        }

        Win32.SetForegroundWindow(hwnd);
    }

    // ------------------------------------------------------------------ Snap Assist

    private void StartAssist(SnapGroup group)
    {
        if (!Replacing || !_settings.SnapAssist || !_groups.Groups.Contains(group))
        {
            return;
        }

        int[] empty = [.. group.EmptyZones().Where(z => !_groups.EmptyRect(group, z).IsEmpty)];
        var monitor = _monitors.FindById(group.MonitorId);
        if (empty.Length == 0 || monitor is null)
        {
            HideAssist();
            return;
        }

        var candidates = WindowIcons.SnappableWindows(_settings.ExcludedApps, h => !group.Members.ContainsKey(h));
        if (candidates.Count == 0)
        {
            HideAssist();
            return;
        }

        if (_assist is null)
        {
            _assist = new SnapAssist(_composition, _surfaces);
            _assist.Chosen += OnAssistChosen;
            _assist.Dismissed += HideAssist;
        }

        _assistTarget = (group, empty[0]);
        _assist.ShowIn(_groups.EmptyRect(group, empty[0]), candidates, _groups.Theme, (float)monitor.Display.Scale);
        _popupOpen = true;
    }

    private void OnAssistChosen(nint hwnd)
    {
        if (_assistTarget is not { } target)
        {
            HideAssist();
            return;
        }

        var monitor = _monitors.FindById(target.Group.MonitorId);
        _assist?.Hide();
        _popupOpen = false;
        ScheduleSurfaceRelease();
        if (monitor is null || !IsWindow(hwnd))
        {
            return;
        }

        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
        }

        SnapInto(hwnd, monitor, target.Group.Layout, [target.Zone], isFill: false, previousZones: null, assist: true);
        Win32.SetForegroundWindow(hwnd);
    }

    private void HideAssist()
    {
        _assist?.Hide();
        _assistTarget = null;
        _popupOpen = _flyout?.IsVisible == true && _flyoutSticky;
        ScheduleSurfaceRelease();
    }

    /// <summary>Esc / arrows / Enter while a popup is open (from the input thread).</summary>
    public void OnPopupKey(int vk, bool shift)
    {
        if (_assist?.IsVisible == true)
        {
            _assist.HandleKey(vk, shift);
        }
        else if (_flyout?.IsVisible == true && vk == VK_ESCAPE)
        {
            HideFlyout();
        }
    }

    /// <summary>A mouse button went down anywhere while a popup was open: dismiss if outside it.</summary>
    public void OnPointerDown(PointI point)
    {
        if (_assist?.IsVisible == true && !_assist.Contains(point))
        {
            HideAssist();
        }

        if (_flyout?.IsVisible == true && !_flyout.Contains(point))
        {
            HideFlyout();
        }
    }

    private void HidePopups()
    {
        HideFlyout();
        HideSnapBar(animate: false);
        HideAssist();
    }

    // ------------------------------------------------------------------ keyboard (Win + Arrow)

    /// <summary>Called on the input thread: decide synchronously whether Win + Arrow belongs to us.</summary>
    public bool ShouldHandleWinArrow(nint hwnd, int vk)
    {
        var settings = Volatile.Read(ref _settings);
        if (!settings.Enabled || !(settings.OverrideWinArrows || settings.ReplaceWindowsSnap) || !WindowRules.IsSnappable(hwnd, settings.ExcludedApps))
        {
            return false;
        }

        var state = _tracker.GetState(hwnd);
        return vk switch
        {
            VK_LEFT or VK_RIGHT => true,
            VK_UP => state == WindowSnapState.Zoned,
            VK_DOWN => state is WindowSnapState.Zoned or WindowSnapState.Fill,
            _ => false,
        };
    }

    public void HandleWinArrow(int vk, nint hwnd)
    {
        var settings = _settings;
        if (!settings.Enabled || _drag is not null || !WindowRules.IsSnappable(hwnd, settings.ExcludedApps))
        {
            return;
        }

        HidePopups();
        var direction = vk switch
        {
            VK_LEFT => Direction.Left,
            VK_RIGHT => Direction.Right,
            VK_UP => Direction.Up,
            _ => Direction.Down,
        };

        var state = _tracker.GetState(hwnd);
        _tracker.TryGet(hwnd, out var record);
        var group = _groups.Of(hwnd);
        var monitor = (record is not null && state is WindowSnapState.Zoned or WindowSnapState.Fill
            ? _monitors.FindById(record.MonitorId)
            : null) ?? _monitors.FromWindow(hwnd);
        if (monitor is null || monitor.Zones.Length == 0)
        {
            return;
        }

        var frame = WindowPlacer.GetFrame(hwnd) ?? monitor.Display.WorkArea;

        if (state is WindowSnapState.Floating or WindowSnapState.Maximized || record is null)
        {
            if (direction is Direction.Left or Direction.Right)
            {
                int edge = ZoneMath.FindEdgeZone(monitor.Zones, direction, frame.CenterY);
                if (edge >= 0)
                {
                    SnapInto(hwnd, monitor, monitor.Layout, [edge], isFill: false, previousZones: null, assist: Replacing);
                }
            }

            return;
        }

        if (state == WindowSnapState.Fill)
        {
            switch (direction)
            {
                case Direction.Down when record.PreviousZones is { Length: > 0 } previous && previous.All(i => i < monitor.Zones.Length):
                    SnapInto(hwnd, monitor, monitor.Layout, previous, isFill: false, previousZones: null, assist: false);
                    break;
                case Direction.Down:
                    Unsnap(hwnd, record);
                    break;
                case Direction.Left or Direction.Right:
                    int edge = ZoneMath.FindEdgeZone(monitor.Zones, direction, frame.CenterY);
                    if (edge >= 0)
                    {
                        SnapInto(hwnd, monitor, monitor.Layout, [edge], isFill: false, previousZones: null, assist: false);
                    }

                    break;
                default:
                    ShowWindow(hwnd, SW_SHOWMAXIMIZED);
                    break;
            }

            return;
        }

        // Navigate inside the window's own group layout (with its resized dividers) when it has one.
        var layout = group?.Layout ?? monitor.Layout;
        var rects = group is not null ? _groups.ZoneRects(group) : monitor.Zones;
        int next = ZoneMath.FindNeighbor(rects, record.Frame, direction);
        if (next >= 0)
        {
            // Occupied by another member of the group? Swap places.
            var occupant = group?.Members.FirstOrDefault(m => m.Key != hwnd && m.Value.Length == 1 && m.Value[0] == next).Key ?? 0;
            int[] mine = group?.Members.GetValueOrDefault(hwnd) ?? record.Zones;
            SnapInto(hwnd, monitor, layout, [next], isFill: false, previousZones: null, assist: false);
            if (occupant != 0 && mine.Length > 0)
            {
                SnapInto(occupant, monitor, layout, mine, isFill: false, previousZones: null, assist: false);
            }

            return;
        }

        switch (direction)
        {
            case Direction.Left or Direction.Right when settings.MoveAcrossMonitors:
                var other = _monitors.Neighbor(monitor, direction);
                if (other is { Zones.Length: > 0 })
                {
                    var entryEdge = direction == Direction.Left ? Direction.Right : Direction.Left;
                    int entry = ZoneMath.FindEdgeZone(other.Zones, entryEdge, record.Frame.CenterY);
                    if (entry >= 0)
                    {
                        SnapInto(hwnd, other, other.Layout, [entry], isFill: false, previousZones: null, assist: false);
                    }
                }

                break;
            case Direction.Up:
                // "Rounded maximize": fill the work area inside the margins and keep the corners.
                SnapInto(hwnd, monitor, LayoutCatalog.FindBuiltIn(LayoutCatalog.Full)!, [0], isFill: true, previousZones: record.Zones, assist: false);
                break;
            case Direction.Down:
                Unsnap(hwnd, record);
                break;
        }
    }

    // ------------------------------------------------------------------ placement & bookkeeping

    /// <summary>
    /// Snap a window into zones of a layout on a monitor. The window joins (or forms) that layout's snap group,
    /// so its position follows the group's dividers; optionally continues with Snap Assist.
    /// </summary>
    private bool SnapInto(nint hwnd, MonitorZones monitor, LayoutDefinition layout, int[] zones, bool isFill, int[]? previousZones, bool assist, SnapGroup? into = null)
    {
        if (zones.Length == 0 || zones.Any(z => z < 0 || z >= layout.Zones.Count))
        {
            return false;
        }

        if (!_tracker.TryGetFloating(hwnd, out _))
        {
            var (width, height) = WindowPlacer.GetRestoredFrameSize(hwnd);
            _tracker.RememberFloating(hwnd, new FloatingSize(width, height, MonitorDpi(hwnd)));
        }

        var group = _groups.Join(monitor, layout, zones, hwnd, into);
        _groups.FitMinimums(group, except: hwnd); // make room when an app can't shrink to its zone
        var target = _groups.MemberRect(group, zones);
        var result = WindowPlacer.Place(hwnd, target, _settings.Corners);
        if (result == PlacementResult.Ok)
        {
            var frame = WindowPlacer.GetFrame(hwnd) ?? target;
            _tracker.Set(new SnapRecord(hwnd, monitor.Id, layout.Id, zones, frame, isFill, previousZones, group.Id));
            _groups.Refresh(group, raiseWith: hwnd);
            Log.Debug($"Placed 0x{hwnd:X} into {group} zones=[{string.Join(',', zones)}] target={target} frame={frame}");
            if (assist)
            {
                StartAssist(group);
            }

            return true;
        }

        _groups.Leave(hwnd);
        _tracker.Remove(hwnd);
        if (result == PlacementResult.AccessDenied)
        {
            string name = WindowRules.GetProcessFileName(hwnd) ?? "?";
            Log.Info($"Cannot move elevated window of {name}");
            if (_elevatedNotified.Add(name))
            {
                _notifyElevated(name);
            }
        }
        else
        {
            Log.Warn($"Placement of 0x{hwnd:X} failed: {result}");
        }

        return false;
    }

    private void Unsnap(nint hwnd, SnapRecord record)
    {
        _groups.Leave(hwnd);
        if (_tracker.TryGetFloating(hwnd, out var floating))
        {
            var (width, height) = ScaleFloating(hwnd, floating);
            WindowPlacer.MoveFloating(hwnd, record.Frame, width, height);
        }

        _tracker.Remove(hwnd);
    }

    private void ReapplyAll(bool requireInPlace)
    {
        _tracker.Prune();
        foreach (var record in _tracker.Records.ToList())
        {
            if (IsIconic(record.Hwnd) || IsZoomed(record.Hwnd))
            {
                continue;
            }

            if (requireInPlace && !SnapTracker.IsInPlace(record))
            {
                _groups.Leave(record.Hwnd);
                _tracker.Remove(record.Hwnd); // the user moved it themselves; it is no longer ours to manage
                continue;
            }

            var group = _groups.Of(record.Hwnd);
            if (group is not null)
            {
                var groupTarget = _groups.MemberRect(group, group.Members[record.Hwnd]);
                if (!groupTarget.IsEmpty && !groupTarget.NearlyEquals(record.Frame, 0))
                {
                    WindowPlacer.Place(record.Hwnd, groupTarget, _settings.Corners);
                    _tracker.UpdateFrame(record.Hwnd, WindowPlacer.GetFrame(record.Hwnd) ?? groupTarget);
                }

                continue;
            }

            var monitor = _monitors.FindById(record.MonitorId);
            if (monitor is null || monitor.Zones.Length == 0)
            {
                _tracker.Remove(record.Hwnd);
                continue;
            }

            int[] zones = record.IsFill ? [.. Enumerable.Range(0, monitor.Zones.Length)] : MapZones(record, monitor);
            if (zones.Length == 0)
            {
                _tracker.Remove(record.Hwnd);
                continue;
            }

            var target = record.IsFill ? ZoneMath.Bounds(monitor.Zones) : ZoneMath.UnionOf(monitor.Zones, zones);
            if (target.NearlyEquals(record.Frame, 0) && SnapTracker.IsInPlace(record))
            {
                continue;
            }

            if (WindowPlacer.Place(record.Hwnd, target, _settings.Corners) == PlacementResult.Ok)
            {
                _tracker.UpdateFrame(record.Hwnd, WindowPlacer.GetFrame(record.Hwnd) ?? target);
            }
        }
    }

    /// <summary>Same layout → keep zone indices (gap change). Different layout → zone with the largest overlap.</summary>
    private static int[] MapZones(SnapRecord record, MonitorZones monitor)
    {
        if (record.LayoutId == monitor.Layout.Id && record.Zones.All(i => i >= 0 && i < monitor.Zones.Length))
        {
            return record.Zones;
        }

        int best = -1;
        long bestArea = 0;
        for (int i = 0; i < monitor.Zones.Length; i++)
        {
            long area = monitor.Zones[i].Intersect(record.Frame).Area;
            if (area > bestArea)
            {
                best = i;
                bestArea = area;
            }
        }

        return best >= 0 ? [best] : [];
    }

    private int MonitorDpi(nint hwnd) => _monitors.FromWindow(hwnd)?.Display.Dpi ?? 96;

    private (int Width, int Height) ScaleFloating(nint hwnd, FloatingSize floating)
    {
        double factor = MonitorDpi(hwnd) / (double)Math.Max(1, floating.Dpi);
        return ((int)Math.Round(floating.Width * factor), (int)Math.Round(floating.Height * factor));
    }

    // ------------------------------------------------------------------ test-mode hooks

    /// <summary>
    /// Test mode only (ENHANCEDSNAP_TEST_WINDOW_TITLE): drive placement, groups and popups without injecting
    /// real input on a live desktop. Ignored in normal installs.
    /// </summary>
    public void DebugCommand(uint command, int argument, nint hwnd)
    {
        if (WindowRules.TestWindowTitle is null || !IsWindow(hwnd))
        {
            return;
        }

        var monitor = _monitors.FromWindow(hwnd);
        if (monitor is null)
        {
            return;
        }

        switch (command)
        {
            case 0: // snap into zone of the monitor layout (0xFFFF = fill)
                if (argument == 0xFFFF)
                {
                    SnapInto(hwnd, monitor, LayoutCatalog.FindBuiltIn(LayoutCatalog.Full)!, [0], isFill: true, previousZones: null, assist: false);
                }
                else if (argument >= 0 && argument < monitor.Zones.Length)
                {
                    SnapInto(hwnd, monitor, monitor.Layout, [argument], isFill: false, previousZones: null, assist: false);
                }

                break;
            case 1: // highlight a zone under the window
                if (argument >= 0 && argument < monitor.Zones.Length)
                {
                    _overlays.Preview(monitor, TimeSpan.FromMilliseconds(1600), insertAfter: hwnd, target: monitor.Zones[argument]);
                }

                break;
            case 2: // Win + Arrow (argument = virtual key)
                HandleWinArrow(argument, hwnd);
                break;
            case 3: // move divider (argument / 1000 % 100) of the group to (argument % 1000) / 1000 — a simulated drag;
                    // + 100000: keep the drag open (placeholders visible) until command 8; + 200000: only show its hover bar
                if (_groups.Of(hwnd) is { } group && group.MemberDividers().ElementAtOrDefault(argument / 1000 % 100) is { } divider && divider != default)
                {
                    int mode = argument / 100000;
                    int index = argument / 1000 % 100;
                    if (mode == 2)
                    {
                        _groups.ShowBar(group, index);
                        break;
                    }

                    var (inner, gap) = ZoneMath.Inner(monitor.Display.WorkArea, monitor.Display.Scale, _settings.Gap, _settings.Margin);
                    bool vertical = divider.Orientation == DividerOrientation.Vertical;
                    double center = ZoneMath.FractionToGapCenter(argument % 1000 / 1000.0, vertical ? inner.Left : inner.Top, vertical ? inner.Width : inner.Height, gap);
                    var point = vertical ? new PointI((int)center, inner.Center.Y) : new PointI(inner.Center.X, (int)center);
                    _groups.BeginDividerDrag(group, new DividerHandle(divider, default, default), point);
                    _groups.DragDivider(group, point);
                    if (mode == 1)
                    {
                        _groups.ShowBar(group, index);
                    }
                    else
                    {
                        _groups.EndDividerDrag(group);
                    }
                }

                break;
            case 4: // snap layouts flyout for the window
                OnWinZ(hwnd);
                Log.Info($"Test: flyout {(_flyout?.IsVisible == true ? _flyout.Describe() : "not shown")}");
                break;
            case 5: // Snap Assist for the window's group
                if (_groups.Of(hwnd) is { } assistGroup)
                {
                    StartAssist(assistGroup);
                }

                break;
            case 6: // the group's taskbar preview, written to the data folder (showing it needs a hover on the taskbar)
                if (_groups.Of(hwnd) is { } previewGroup)
                {
                    string path = Path.Combine(EnhancedSnap.Core.AppInfo.DataDirectory, "taskbar-preview.bmp");
                    Log.Info($"Taskbar preview of {previewGroup}: {(_groups.SavePreview(previewGroup, path) ? path : "failed")}; {_groups.TaskbarSummary(previewGroup)}");
                }

                break;
            case 11: // the group's peek (full-size live preview), written to the data folder like command 6
                if (_groups.Of(hwnd) is { } peekGroup)
                {
                    string path = Path.Combine(EnhancedSnap.Core.AppInfo.DataDirectory, "taskbar-peek.bmp");
                    Log.Info($"Peek of {peekGroup}: {(_groups.SavePreview(peekGroup, path, peek: true) ? path : "failed")}");
                }

                break;
            case 12: // the flyout's first snap suggestion for the window, chosen (validates suggestions without a click)
                if (_flyout?.IsVisible == true && _flyout.Window == hwnd && _flyout.FirstSuggestion is { } first)
                {
                    OnFlyoutSuggestionChosen(monitor, argument == 1 && _flyout.SecondSuggestion is { } second ? second : first);
                }

                break;
            case 7: // snap into a quarters zone (forms groups of small windows)
                SnapInto(hwnd, monitor, LayoutCatalog.FindBuiltIn(LayoutCatalog.Quarters)!, [argument], isFill: false, previousZones: null, assist: false);
                break;
            case 10: // a group's empty space (gap filling): argument 0 = show the drop preview there, 1 = drop the window into it
                var gapGroup = _groups.Groups
                    .Where(g => g.MonitorId == monitor.Id && !g.Members.ContainsKey(hwnd) && g.EmptyZones().Length > 0)
                    .OrderByDescending(g => g.LastUsed)
                    .FirstOrDefault();
                if (gapGroup is not null && _groups.EmptyZoneAt(_groups.EmptyRect(gapGroup, gapGroup.EmptyZones()[0]).Center, monitor.Id) is { } space)
                {
                    if (argument == 0)
                    {
                        _overlays.ShowTarget(monitor, space.Rect, hwnd);
                    }
                    else
                    {
                        _overlays.HideAll(animate: true);
                        SnapInto(hwnd, monitor, space.Group.Layout, [space.Zone], isFill: false, previousZones: null, assist: false, into: space.Group);
                    }
                }

                break;
            case 8: // hide popups and previews, end a held divider drag, hide hover bars, end a simulated drag and a simulated
                    // Windows Snap
                _testDrag = null;
                _testWindowsSnapOn = false;
                HidePopups();
                _overlays.HideAll(animate: false);
                _groups.EndHeldDrag();
                if (_groups.Of(hwnd) is { } shown)
                {
                    _groups.ShowBar(shown, -1);
                }

                break;
            case 13: // the snap bar's pop down for the window, as when it is dragged to the top: argument 0–2 = the set to open
                     // with (classic, horizontal, custom), 3 = the one picked last; 9 = drop the window on the zone the pointer is
                     // over (command 14), as a release would; 8 = end a simulated drag (command 14 + 1000); 6 = as if Windows
                     // Snap had been switched back on (the takeover stands down), 7 = back to normal
                if (argument is 6 or 7)
                {
                    _testWindowsSnapOn = argument == 6;
                    if (!TakeoverActive)
                    {
                        HidePopups();
                        _overlays.HideAll(animate: false);
                    }

                    Log.Info($"Test: Windows Snap {(argument == 6 ? "on" : "off")} (simulated), takeover {(TakeoverActive ? "active" : "standing down")}, mouse hook needed: {InputNeeds(_settings).Mouse}");
                }
                else if (argument == 9)
                {
                    if (_snapBar is { IsShown: true, IsExpanded: true, Hovered: { } dropped, Monitor: { } barMonitor })
                    {
                        HideSnapBar(animate: true);
                        SnapInto(hwnd, barMonitor, dropped.Layout, [dropped.Zone], isFill: false, previousZones: null, assist: false);
                        Log.Info($"Test: dropped on the snap bar into {dropped.Layout.Id} zone {dropped.Zone}: {WindowPlacer.GetFrame(hwnd)}");
                    }
                }
                else if (argument == 8)
                {
                    _testDrag = null;
                    HideSnapBar(animate: true);
                    _overlays.HideAll(animate: false); // an edge preview the simulated drag left
                    Log.Info("Test: simulated drag ended, snap bar hiding");
                }
                else
                {
                    if (argument is >= 0 and <= 2)
                    {
                        _snapBarSet = (SnapBarSet)argument;
                    }

                    ShowSnapBar(hwnd, monitor, expand: true);
                    _snapBarOpen = _snapBar?.SetCount > 1;
                    Log.Info($"Test: snap bar {_snapBar?.Describe()} at {_snapBar?.PanelBounds}");
                }

                break;
            case 14 when argument >= 1000: // a drag step without real input, through the same code as a real drag: the pointer at
                                            // the top centre, (argument − 1000) epx down; + 2000 instead: a new drag pressed right
                                            // there (a title bar clicked, before the pointer moves)
                var bounds = monitor.Display.Bounds;
                int down = argument >= 2000 ? argument - 2000 : argument - 1000;
                var step = new PointI(bounds.Center.X, bounds.Top + (int)(down * monitor.Display.Scale));
                if (argument >= 2000 || _testDrag is null)
                {
                    HideSnapBar(animate: false); // as OnMoveSizeStart: a new drag starts clean
                    _overlays.HideAll(animate: false);
                    _testDrag = new DragSession(hwnd, WindowPlacer.GetFrame(hwnd) ?? default, argument >= 2000 ? step : default);
                }

                DragStep(_testDrag, step, shift: false, ctrl: false);
                string state = _snapBar is { IsShown: true } stepped
                    ? $"{(stepped.IsExpanded ? "expanded" : "peeking")}, panel {stepped.PanelBounds} when down, window {stepped.Bounds}" : "hidden";
                bool held = _snapBar is { IsShown: true, IsExpanded: true } && _testDrag.Edge is null;
                Log.Info($"Test: drag step {down} epx below the top, snap bar {state}{(held ? ", has the pointer" : string.Empty)}");
                break;
            case 14: // the pointer over the pop down (or the flyout), without real input: argument < 100 = a tab; 100 + 10 × card + zone = a zone
                var menu = _snapBar is { IsShown: true, IsExpanded: true } ? _snapBar : _flyout is { IsVisible: true } ? _flyout : null;
                if (menu is not null
                    && (argument < 100 ? menu.TabCenter(argument) : menu.ZoneCenter((argument - 100) / 10, (argument - 100) % 10)) is { } probe)
                {
                    menu.UpdatePointer(probe);
                    Log.Info($"Test: pointer at {probe} on the {(menu == _snapBar ? "snap bar" : "flyout")}, over {(menu.Hovered is { } over ? $"{over.Layout.Id} zone {over.Zone}" : "no zone")}");
                }

                break;
            case 15: // the mouse wheel over the pop down: argument 1 = down (the next set), 0 = up (the previous one)
                OnSnapBarWheel(argument == 1 ? 1 : -1);
                Log.Info($"Test: wheel {(argument == 1 ? "down" : "up")}, snap bar {_snapBar?.Describe()}");
                break;
            case 9: // maximize-button hit test at the window's caption (validates hover detection without moving the pointer)
                if (WindowPlacer.GetFrame(hwnd) is { } caption)
                {
                    float s = (float)monitor.Display.Scale;
                    var max = new POINT(caption.Right - (int)(69 * s), caption.Top + (int)(16 * s));
                    var close = new POINT(caption.Right - (int)(23 * s), caption.Top + (int)(16 * s));
                    Log.Info($"Hit test: maximize button={InputHook.HitsMaximizeButton(hwnd, max)} close button={InputHook.HitsMaximizeButton(hwnd, close)}");
                }

                break;
        }
    }

    public void Dispose()
    {
        CancelDrag();
        HidePopups();
        if (_moveSizeHook != 0)
        {
            UnhookWinEvent(_moveSizeHook);
            _moveSizeHook = 0;
        }

        _flyout?.Dispose();
        _snapBar?.Dispose();
        _assist?.Dispose();
        _groups.Dispose();
        _overlays.Dispose();
        _surfaces.Dispose();
        _instance = null;
    }

    /// <summary>A Windows Snap drop target: a screen edge, or (with <see cref="Group"/>) a group's empty space.</summary>
    private sealed record EdgeSnap(MonitorZones Monitor, LayoutDefinition Layout, int Zone, RectI Rect, SnapGroup? Group = null);

    private sealed record ResizeSession(nint Hwnd, SnapGroup Group, RectI StartFrame);

    private enum MoveHandoff { None, CancelPosted, RestartPosted, Resumed, Manual, Abandoned }

    private sealed class DragSession(nint hwnd, RectI startFrame, PointI startCursor)
    {
        public nint Hwnd { get; } = hwnd;

        public RectI StartFrame { get; } = startFrame;

        public PointI StartCursor { get; } = startCursor;

        public PointI GrabCursor { get; set; } = startCursor;

        public FloatingSize? OriginalFloating { get; set; }

        public MoveHandoff RestoreHandoff { get; set; }

        public bool OldMoveEnded { get; set; }

        public bool RestartInitiated { get; set; }

        public bool RestartEventSeen { get; set; }

        public long HandoffAt { get; set; }

        public bool ZonesActive { get; set; }

        public MonitorZones? Monitor { get; set; }

        public int[] Selection { get; set; } = [];

        public int SpanAnchor { get; set; } = -1;

        public EdgeSnap? Edge { get; set; }

        /// <summary>When the pointer reached the snap bar's band below a display above (0 = not there).</summary>
        public long SnapBarSince { get; set; }

        /// <summary>When the pointer came within the pop down's peek reach below a display above (0 = not there).</summary>
        public long PeekSince { get; set; }

        /// <summary>The pointer has been outside the snap bar's band since the drag started, so reaching it opens the pop down.</summary>
        public bool SnapBarArmed { get; set; }

        /// <summary>The pointer has moved past the drag threshold since the title bar was pressed.</summary>
        public bool Moved { get; set; }
    }
}
