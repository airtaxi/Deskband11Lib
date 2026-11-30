using System.Diagnostics;
using System.Runtime.Versioning;
using Deskband11Lib.Core.Internal;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Deskband11Lib.Core;

[SupportedOSPlatform("windows10.0.22000.0")]
public class TaskbarContentHostBase : IDisposable
{
    private static double? s_lastScaleFactor;

    private static readonly TimeSpan ButtonMeasurementTimeout = TimeSpan.FromSeconds(15);
    private readonly ITaskbarHostPlatformAdapter _platformAdapter;
    private readonly TaskbarContentHostOptions _options;
    private readonly TaskbarWindowLocator _taskbarWindowLocator = new();
    private readonly TaskbarButtonReader _taskbarButtonReader = new();
    private readonly TaskbarWindowMonitorService _taskbarWindowMonitorService;
    private readonly ITaskbarHostTimer _layoutRefreshTimer;
    private readonly ITaskbarHostTimer _layoutAnimationTimer;
    private readonly TaskbarLayoutCalculator _taskbarLayoutCalculator;
    private readonly TaskbarSlotRegistry _slotRegistry = new();
    private int _effectiveMonitorIdentity;
    private HWND _windowHandle;
    private HWND _originalParentWindow;
    private WINDOW_STYLE _originalWindowStyle;
    private TaskbarLayoutSnapshot _lastAppliedLayoutSnapshot;
    private TaskbarLayoutSnapshot _layoutAnimationStartSnapshot;
    private TaskbarLayoutSnapshot _layoutAnimationTargetSnapshot;
    private long _layoutAnimationStartTimestamp;
    private TaskbarSlotInfo? _ownSlot;
    private TaskbarContentPlacement _lastResolvedPlacement;
    private bool _requiresReparenting;
    private bool _hasAppliedLayoutSnapshot;
    private bool _isApplyingLayoutSnapshot;
    private bool _isDisposed;

    public TaskbarContentHostBase(ITaskbarHostPlatformAdapter platformAdapter, TaskbarContentHostOptions? options = null)
    {
        _platformAdapter = platformAdapter;
        _options = options ?? new TaskbarContentHostOptions();
        _effectiveMonitorIdentity = _options.PreferredMonitorIdentity;
        _taskbarWindowMonitorService = new TaskbarWindowMonitorService(() => _effectiveMonitorIdentity, () => _options.PreferredMonitorIdentity, value => _effectiveMonitorIdentity = value, () => _options.HighRefreshRateMode);
        _taskbarLayoutCalculator = new TaskbarLayoutCalculator(_taskbarWindowLocator, _options, _taskbarButtonReader, () => _effectiveMonitorIdentity);
        _layoutRefreshTimer = _platformAdapter.CreateTimer(_options.LayoutRefreshInterval, OnLayoutRefreshTimerTick);
        _layoutAnimationTimer = _platformAdapter.CreateTimer(TimeSpan.FromMilliseconds(16), OnLayoutAnimationTimerTick);
        _taskbarWindowMonitorService.TaskbarWindowRecreated += OnTaskbarWindowMonitorServiceTaskbarWindowRecreated;
        _taskbarWindowMonitorService.TaskbarWindowDisappeared += OnTaskbarWindowMonitorServiceTaskbarWindowDisappeared;
        _taskbarWindowMonitorService.PreferredMonitorRestored += OnTaskbarWindowMonitorServicePreferredMonitorRestored;
        _taskbarWindowMonitorService.RefreshRateChanged += OnTaskbarWindowMonitorServiceRefreshRateChanged;
        _taskbarWindowMonitorService.DpiMismatchDetected += OnTaskbarWindowMonitorServiceDpiMismatchDetected;
    }

    public event EventHandler? TaskbarWindowRecreated;

    public event EventHandler? TaskbarWindowDisappeared;

    public event EventHandler? TaskbarDpiChanged;

    public event EventHandler? TaskbarWindowRecreationRequired;

    // Raised on the UI thread right before bounds for a new taskbar position are applied, including the first layout after attaching.
    public event EventHandler? TaskbarEdgeChanged;

    public bool IsAttached { get; private set; }

    public TaskbarEdge TaskbarEdge { get; private set; }

    // Delivers WM_DESTROY to the hosted window when Explorer terminates and the window receives only WM_NCDESTROY. See HostedWindowDestructionGuard.
    internal bool GuardsHostedWindowDestruction { get; init; }

    public bool IsTaskbarVertical => TaskbarEdgeDetector.IsVertical(TaskbarEdge);

    public TaskbarAlignment GetTaskbarAlignment() => TaskbarAlignmentDetector.ReadRegistryAlignment();

    public void Attach()
    {
        ThrowIfDisposed();
        if (IsAttached) return;

        AttachCore(false);
        RefreshLayout();
        _layoutRefreshTimer.Start();
    }

    public async Task AttachWhenLayoutReadyAsync()
    {
        ThrowIfDisposed();
        if (IsAttached) return;

        await WaitForTaskbarWindowAsync();
        AttachCore(true);
        RefreshLayout();
        _layoutRefreshTimer.Start();
    }

    private async Task WaitForTaskbarWindowAsync()
    {
        if (IsTaskbarWindowAvailable()) return;

        await Task.Run(async () =>
        {
            var startTimestamp = Stopwatch.GetTimestamp();
            while (!Volatile.Read(ref _isDisposed))
            {
                if (IsTaskbarWindowAvailable()) return;
                if (_options.TrackTaskbarButtons && Stopwatch.GetElapsedTime(startTimestamp) >= ButtonMeasurementTimeout && TryRefreshTaskbarWindow()) return;
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        });
    }

    private bool IsTaskbarWindowAvailable()
    {
        if (!TryRefreshTaskbarWindow()) return false;
        if (!_options.TrackTaskbarButtons) return true;

        _ = _taskbarLayoutCalculator.RefreshTaskbarButtonMeasurementAsync();
        return _taskbarButtonReader.TryGetCachedTaskbarButtonGeometry(out var geometry) && (geometry.StartButton.IsValid || geometry.TaskbarButtonsGroup.IsValid);
    }

    private bool TryRefreshTaskbarWindow()
    {
        if (_taskbarWindowLocator.TryRefresh(_effectiveMonitorIdentity)) return true;
        if (_effectiveMonitorIdentity == 0) return false;

        if (_taskbarWindowLocator.TryRefresh(0))
        {
            _effectiveMonitorIdentity = 0;
            return true;
        }

        return false;
    }

    public void Detach()
    {
        if (!IsAttached) return;

        _layoutRefreshTimer.Stop();
        StopLayoutAnimation();
        _taskbarWindowMonitorService.Stop();

        _slotRegistry.Unregister();
        _ownSlot = null;

        if (GuardsHostedWindowDestruction) HostedWindowDestructionGuard.Remove(_windowHandle);
        _ = PInvoke.SetWindowRgn(_windowHandle, HRGN.Null, true);
        NativeWindowMethods.SetWindowStyle(_windowHandle, _originalWindowStyle);
        PInvoke.SetParent(_windowHandle, _originalParentWindow);
        // The window may already be destroyed (Explorer restart, monitor disconnection), in which case there is nothing to restore.
        if (PInvoke.IsWindow(_windowHandle)) _platformAdapter.RestoreWindowAfterChildHosting();

        IsAttached = false;
        _hasAppliedLayoutSnapshot = false;
        _requiresReparenting = false;
    }

    public void RefreshLayout()
    {
        ThrowIfDisposed();
        if (!IsAttached) return;

        if (_requiresReparenting) TryReparentToTaskbar();

        ApplyHostedWindowStyle();
        EnsureAboveTaskbarContent();

        var scaleFactor = GetScaleFactor();
        var siblingSlots = _slotRegistry.CollectSlots(_taskbarWindowLocator.TaskbarWindow, _windowHandle);
        var snapshot = _taskbarLayoutCalculator.Calculate(_platformAdapter.RequestedWidth, _platformAdapter.RequestedHeight, scaleFactor, _ownSlot, siblingSlots);
        UpdateTaskbarEdge(snapshot.Edge);
        if (!IsAttached) return;
        if (!snapshot.IsValid)
        {
            CollapseWindowRegion();
            return;
        }

        UpdateResolvedPlacement(snapshot);
        ApplyOrAnimateLayoutSnapshot(snapshot);
    }

    public void NotifyContentSizeChanged()
    {
        if (_isApplyingLayoutSnapshot) return;
        RefreshLayout();
    }

    public void Dispose()
    {
        if (_isDisposed) return;

        Dispose(true);
        GC.SuppressFinalize(this);
        _isDisposed = true;
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing) return;

        Detach();

        _layoutRefreshTimer.Dispose();
        _layoutAnimationTimer.Dispose();
        _taskbarWindowMonitorService.TaskbarWindowRecreated -= OnTaskbarWindowMonitorServiceTaskbarWindowRecreated;
        _taskbarWindowMonitorService.TaskbarWindowDisappeared -= OnTaskbarWindowMonitorServiceTaskbarWindowDisappeared;
        _taskbarWindowMonitorService.PreferredMonitorRestored -= OnTaskbarWindowMonitorServicePreferredMonitorRestored;
        _taskbarWindowMonitorService.RefreshRateChanged -= OnTaskbarWindowMonitorServiceRefreshRateChanged;
        _taskbarWindowMonitorService.DpiMismatchDetected -= OnTaskbarWindowMonitorServiceDpiMismatchDetected;
        TaskbarWindowRecreated = null;
        TaskbarWindowDisappeared = null;
        TaskbarDpiChanged = null;
        TaskbarWindowRecreationRequired = null;
        TaskbarEdgeChanged = null;

        _slotRegistry.Dispose();
        _taskbarWindowMonitorService.Dispose();
        _taskbarButtonReader.Dispose();
    }

    private void AttachCore(bool deferInitialLayout)
    {
        if (IsAttached) return;

        _platformAdapter.PrepareWindowForChildHosting();

        _windowHandle = new HWND(_platformAdapter.WindowHandle);
        if (_windowHandle.IsNull) throw new InvalidOperationException("The hosted window handle is not available.");
        // Taskbar button measurement is not required here. Until it is available, the layout keeps the window region collapsed and the refresh timer retries.
        if (!TryRefreshTaskbarWindow()) throw new InvalidOperationException("The Windows taskbar window could not be found.");

        _originalParentWindow = PInvoke.GetParent(_windowHandle);
        _originalWindowStyle = NativeWindowMethods.GetWindowStyle(_windowHandle);
        if (GuardsHostedWindowDestruction) HostedWindowDestructionGuard.Install(_windowHandle);
        PInvoke.SetParent(_windowHandle, _taskbarWindowLocator.TaskbarWindow);
        _requiresReparenting = PInvoke.GetParent(_windowHandle) != _taskbarWindowLocator.TaskbarWindow;
        ApplyHostedWindowStyle();

        _ownSlot = _slotRegistry.Register(_windowHandle, _options.PreferredWidth, _options.Placement, _effectiveMonitorIdentity, _options.ManualSlotPriority, _options.AllowFixedSlotResize, _taskbarWindowLocator.TaskbarWindow);

        IsAttached = true;
        _taskbarWindowMonitorService.Start();
        if (deferInitialLayout) CollapseWindowRegion();
    }

    private void UpdateResolvedPlacement(TaskbarLayoutSnapshot snapshot)
    {
        if (!_ownSlot.HasValue) return;

        var resolvedPlacement = snapshot.ResolvedPlacement;
        if (resolvedPlacement == _lastResolvedPlacement) return;

        _lastResolvedPlacement = resolvedPlacement;
        _ownSlot = _ownSlot.Value with { ActualPlacement = resolvedPlacement };
        _slotRegistry.UpdateActualPlacement(_windowHandle, resolvedPlacement);
    }

    // Moving the taskbar to another edge keeps the same taskbar window, so the change is detected from the layout rather than from window recreation.
    private void UpdateTaskbarEdge(TaskbarEdge edge)
    {
        if (edge == TaskbarEdge.Unknown || edge == TaskbarEdge) return;

        TaskbarEdge = edge;
        TaskbarEdgeChanged?.Invoke(this, EventArgs.Empty);
    }

    private void TryReparentToTaskbar()
    {
        if (_requiresReparenting && PInvoke.GetParent(_windowHandle) == _taskbarWindowLocator.TaskbarWindow)
        {
            _requiresReparenting = false;
            return;
        }

        if (!TryRefreshTaskbarWindow()) return;

        _ = PInvoke.SetParent(_windowHandle, _taskbarWindowLocator.TaskbarWindow);
        if (PInvoke.GetParent(_windowHandle) == _taskbarWindowLocator.TaskbarWindow)
        {
            _requiresReparenting = false;
            ApplyHostedWindowStyle();
            RefreshWindowFrame();
        }
    }

    private void ApplyHostedWindowStyle()
    {
        var currentWindowStyle = NativeWindowMethods.GetWindowStyle(_windowHandle);
        var hostedWindowStyle = currentWindowStyle & ~(WINDOW_STYLE.WS_POPUP | WINDOW_STYLE.WS_CAPTION | WINDOW_STYLE.WS_THICKFRAME | WINDOW_STYLE.WS_SYSMENU | WINDOW_STYLE.WS_MINIMIZEBOX | WINDOW_STYLE.WS_MAXIMIZEBOX);
        hostedWindowStyle |= WINDOW_STYLE.WS_CHILD;
        if (currentWindowStyle == hostedWindowStyle) return;

        NativeWindowMethods.SetWindowStyle(_windowHandle, hostedWindowStyle);
        RefreshWindowFrame();
    }

    // Explorer can create its taskbar content windows after the hosted window is attached (eg: right after sign-in).
    // Those windows cover the whole taskbar, so the hosted window is moved back above them. Windows of other processes are left in place so that multiple instances do not keep reordering each other.
    private void EnsureAboveTaskbarContent()
    {
        var taskbarWindow = _taskbarWindowLocator.TaskbarWindow;
        if (taskbarWindow.IsNull || PInvoke.GetParent(_windowHandle) != taskbarWindow) return;

        _ = PInvoke.GetWindowThreadProcessId(taskbarWindow, out var taskbarProcessIdentifier);
        for (var siblingWindow = PInvoke.GetWindow(taskbarWindow, GET_WINDOW_CMD.GW_CHILD); !siblingWindow.IsNull && siblingWindow != _windowHandle; siblingWindow = PInvoke.GetWindow(siblingWindow, GET_WINDOW_CMD.GW_HWNDNEXT))
        {
            if (!PInvoke.IsWindowVisible(siblingWindow)) continue;

            _ = PInvoke.GetWindowThreadProcessId(siblingWindow, out var siblingProcessIdentifier);
            if (siblingProcessIdentifier != taskbarProcessIdentifier) continue;

            // HWND.Null is HWND_TOP.
            PInvoke.SetWindowPos(_windowHandle, HWND.Null, 0, 0, 0, 0, SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE);
            return;
        }
    }

    private void RefreshWindowFrame() => PInvoke.SetWindowPos(_windowHandle, HWND.Null, 0, 0, 0, 0, SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER);

    private void ApplyOrAnimateLayoutSnapshot(TaskbarLayoutSnapshot snapshot)
    {
        if (_hasAppliedLayoutSnapshot && !_layoutAnimationTimer.IsRunning && AreLayoutSnapshotsClose(snapshot, _lastAppliedLayoutSnapshot)) return;

        if (!CanAnimateLayoutSnapshot(snapshot))
        {
            StopLayoutAnimation();
            ApplyLayoutSnapshot(snapshot);
            return;
        }

        if (_layoutAnimationTimer.IsRunning && AreLayoutSnapshotsClose(snapshot, _layoutAnimationTargetSnapshot)) return;
        if (AreLayoutSnapshotsClose(snapshot, _lastAppliedLayoutSnapshot))
        {
            StopLayoutAnimation();
            ApplyLayoutSnapshot(snapshot);
            return;
        }

        _layoutAnimationStartSnapshot = _lastAppliedLayoutSnapshot;
        _layoutAnimationTargetSnapshot = snapshot;
        _layoutAnimationStartTimestamp = Stopwatch.GetTimestamp();
        _layoutAnimationTimer.Start();
    }

    private bool CanAnimateLayoutSnapshot(TaskbarLayoutSnapshot snapshot)
    {
        if (!_options.AnimateLayoutChanges) return false;
        if (!_hasAppliedLayoutSnapshot) return false;
        if (!_lastAppliedLayoutSnapshot.IsValid || !snapshot.IsValid) return false;
        // Interpolating between a horizontal and a vertical layout produces meaningless intermediate shapes.
        if (TaskbarEdgeDetector.IsVertical(_lastAppliedLayoutSnapshot.Edge) != TaskbarEdgeDetector.IsVertical(snapshot.Edge)) return false;
        if (!double.IsFinite(_options.LayoutAnimationDuration) || _options.LayoutAnimationDuration <= 0) return false;
        return AreClose(_lastAppliedLayoutSnapshot.ScaleFactor, snapshot.ScaleFactor);
    }

    private void ApplyLayoutSnapshot(TaskbarLayoutSnapshot snapshot)
    {
        var width = Math.Max(1, RoundDevicePixel(snapshot.Width));
        var height = Math.Max(1, RoundDevicePixel(snapshot.Height));

        _isApplyingLayoutSnapshot = true;
        try { _platformAdapter.ApplyContentBounds(snapshot.AvailableWidth / snapshot.ScaleFactor, snapshot.Width / snapshot.ScaleFactor, snapshot.Height / snapshot.ScaleFactor); }
        finally { _isApplyingLayoutSnapshot = false; }

        _ = PInvoke.SetWindowRgn(_windowHandle, HRGN.Null, true);
        PInvoke.SetWindowPos(_windowHandle, HWND.Null, RoundDevicePixel(snapshot.X), RoundDevicePixel(snapshot.Y), width, height, SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER);
        ApplyHostedWindowStyle();

        var region = PInvoke.CreateRectRgn(0, 0, width, height);
        _ = PInvoke.SetWindowRgn(_windowHandle, region, true);
        _lastAppliedLayoutSnapshot = snapshot;
        _hasAppliedLayoutSnapshot = true;
    }

    private void ApplyLayoutAnimationFrame()
    {
        var elapsedMilliseconds = Stopwatch.GetElapsedTime(_layoutAnimationStartTimestamp).TotalMilliseconds;
        var linearProgress = Math.Clamp(elapsedMilliseconds / _options.LayoutAnimationDuration, 0, 1);

        if (linearProgress >= 1)
        {
            StopLayoutAnimation();
            ApplyLayoutSnapshot(_layoutAnimationTargetSnapshot);
            return;
        }

        var easedProgress = GetEasedLayoutAnimationProgress(linearProgress);
        ApplyLayoutSnapshot(InterpolateLayoutSnapshot(_layoutAnimationStartSnapshot, _layoutAnimationTargetSnapshot, easedProgress));
    }

    private double GetEasedLayoutAnimationProgress(double linearProgress)
    {
        var easing = _options.LayoutAnimationEasing;
        if (easing is null) return linearProgress;

        var easedProgress = easing(linearProgress);
        if (!double.IsFinite(easedProgress)) return linearProgress;
        return Math.Clamp(easedProgress, 0, 1);
    }

    private void StopLayoutAnimation()
    {
        if (_layoutAnimationTimer.IsRunning) _layoutAnimationTimer.Stop();
    }

    private void CollapseWindowRegion()
    {
        StopLayoutAnimation();
        _hasAppliedLayoutSnapshot = false;
        var region = PInvoke.CreateRectRgn(0, 0, 0, 0);
        _ = PInvoke.SetWindowRgn(_windowHandle, region, true);
        PInvoke.SetWindowPos(_windowHandle, HWND.Null, 0, 0, 0, 0, SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER);
        ApplyHostedWindowStyle();
    }

    private double GetScaleFactor()
    {
        var dpi = _windowHandle.IsNull ? 0 : PInvoke.GetDpiForWindow(_windowHandle);
        if (dpi == 0 && !_taskbarWindowLocator.TaskbarWindow.IsNull) dpi = PInvoke.GetDpiForWindow(_taskbarWindowLocator.TaskbarWindow);
        if (dpi == 0) return s_lastScaleFactor ?? 1.0;

        var scaleFactor = dpi / 96.0;
        s_lastScaleFactor = scaleFactor;
        return scaleFactor;
    }

    private void OnLayoutRefreshTimerTick() => RefreshLayout();

    private void OnLayoutAnimationTimerTick()
    {
        if (_isDisposed || !IsAttached)
        {
            StopLayoutAnimation();
            return;
        }

        ApplyLayoutAnimationFrame();
    }

    private void OnTaskbarWindowMonitorServiceTaskbarWindowRecreated(object? sender, EventArgs e)
    {
        if (_isDisposed || !IsAttached) return;

        _platformAdapter.RunOnDispatcher(() =>
        {
            if (_isDisposed || !IsAttached) return;

            _requiresReparenting = true;
            _layoutRefreshTimer.Start();
            RefreshLayout();
            TaskbarWindowRecreated?.Invoke(this, EventArgs.Empty);
            TaskbarWindowRecreationRequired?.Invoke(this, EventArgs.Empty);
        });
    }

    private void OnTaskbarWindowMonitorServiceTaskbarWindowDisappeared(object? sender, EventArgs e)
    {
        if (_isDisposed || !IsAttached) return;

        _platformAdapter.RunOnDispatcher(() =>
        {
            if (_isDisposed || !IsAttached) return;

            StopLayoutAnimation();
            _layoutRefreshTimer.Stop();
            _hasAppliedLayoutSnapshot = false;

            TaskbarWindowDisappeared?.Invoke(this, EventArgs.Empty);
            TaskbarWindowRecreationRequired?.Invoke(this, EventArgs.Empty);
        });
    }

    private void OnTaskbarWindowMonitorServicePreferredMonitorRestored(object? sender, EventArgs e)
    {
        if (_isDisposed || !IsAttached) return;

        _platformAdapter.RunOnDispatcher(() =>
        {
            if (_isDisposed || !IsAttached) return;
            if (!_taskbarWindowLocator.TryRefresh(_effectiveMonitorIdentity)) return;

            PInvoke.SetParent(_windowHandle, _taskbarWindowLocator.TaskbarWindow);
            _requiresReparenting = PInvoke.GetParent(_windowHandle) != _taskbarWindowLocator.TaskbarWindow;
            ApplyHostedWindowStyle();

            if (_ownSlot.HasValue)
            {
                _ownSlot = _ownSlot.Value with { MonitorIdentity = _effectiveMonitorIdentity };
                _slotRegistry.UpdateMonitorIdentity(_windowHandle, _effectiveMonitorIdentity);
            }

            RefreshLayout();
        });
    }

    private void OnTaskbarWindowMonitorServiceRefreshRateChanged(int refreshRateHz)
    {
        if (_isDisposed || !IsAttached) return;

        _platformAdapter.RunOnDispatcher(() =>
        {
            if (_isDisposed || !IsAttached) return;
            UpdateAnimationTimerInterval(refreshRateHz);
        });
    }

    private void OnTaskbarWindowMonitorServiceDpiMismatchDetected(object? sender, EventArgs e)
    {
        if (_isDisposed || !IsAttached) return;

        _platformAdapter.RunOnDispatcher(() =>
        {
            if (_isDisposed || !IsAttached) return;

            // The hosted window is still alive, so hide it before detaching to prevent it from flashing as a top-level window.
            _ = PInvoke.ShowWindow(_windowHandle, SHOW_WINDOW_CMD.SW_HIDE);
            Detach();
            TaskbarDpiChanged?.Invoke(this, EventArgs.Empty);
            TaskbarWindowRecreationRequired?.Invoke(this, EventArgs.Empty);
        });
    }

    private void UpdateAnimationTimerInterval(int refreshRateHz) => _layoutAnimationTimer.Interval = (_options.HighRefreshRateMode && _options.AnimateLayoutChanges && refreshRateHz >= 2) ? TimeSpan.FromMilliseconds(1000.0 / refreshRateHz) : TimeSpan.FromMilliseconds(16);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_isDisposed, this);

    private static TaskbarLayoutSnapshot InterpolateLayoutSnapshot(TaskbarLayoutSnapshot startSnapshot, TaskbarLayoutSnapshot targetSnapshot, double progress) => new(Interpolate(startSnapshot.X, targetSnapshot.X, progress), Interpolate(startSnapshot.Y, targetSnapshot.Y, progress), Interpolate(startSnapshot.Width, targetSnapshot.Width, progress), Interpolate(startSnapshot.Height, targetSnapshot.Height, progress), Interpolate(startSnapshot.AvailableWidth, targetSnapshot.AvailableWidth, progress), targetSnapshot.ScaleFactor, true, targetSnapshot.ResolvedPlacement, targetSnapshot.Edge);

    private static double Interpolate(double start, double target, double progress) => start + ((target - start) * progress);

    private static int RoundDevicePixel(double value) => (int)Math.Round(value);

    private static bool AreLayoutSnapshotsClose(TaskbarLayoutSnapshot firstSnapshot, TaskbarLayoutSnapshot secondSnapshot) =>
        AreClose(firstSnapshot.X, secondSnapshot.X) && AreClose(firstSnapshot.Y, secondSnapshot.Y) && AreClose(firstSnapshot.Width, secondSnapshot.Width) && AreClose(firstSnapshot.Height, secondSnapshot.Height) && AreClose(firstSnapshot.AvailableWidth, secondSnapshot.AvailableWidth) && AreClose(firstSnapshot.ScaleFactor, secondSnapshot.ScaleFactor) && firstSnapshot.IsValid == secondSnapshot.IsValid && firstSnapshot.Edge == secondSnapshot.Edge;

    private static bool AreClose(double first, double second) => Math.Abs(first - second) < 0.001;
}
