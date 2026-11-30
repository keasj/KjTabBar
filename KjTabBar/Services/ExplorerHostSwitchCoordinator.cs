using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using KjTabBar.Helpers;
using KjTabBar.Models;
using KjTabBar.ViewModels;

namespace KjTabBar.Services
{
    internal sealed class ExplorerHostSwitchCoordinator
    {
        internal Func<IntPtr> GetForegroundWindow { get; set; } = NativeMethods.GetForegroundWindow;
        internal Action<IntPtr> ActivateExplorer { get; set; } = NativeMethods.ForceSetForegroundWindow;
        internal Action<IntPtr> HideExplorer { get; set; } = hwnd => NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
        internal bool? CurrentHostIsControlPanel { get; private set; }
        private const int NewHostPollingAttempts = 80;
        internal TimeSpan NewHostWaitTimeout { get; set; } = TimeSpan.FromSeconds(8);
        private TabBarViewModel _preparedViewModel;
        private IntPtr _preparedOriginalHwnd;
        private bool _preparedOriginalIsControlPanel;
        private string _preparedOriginalPath;
        private long _preparedFailureVersion;
        private bool _isPreparing;
        internal bool HostRollbackFailed { get; private set; }
        internal long PreparationVersion { get; private set; }
        private Func<bool> _isOperationCurrent;

        private bool CanApplyOperation() => _isOperationCurrent == null || _isOperationCurrent();
        private IntPtr _pendingRevealExplorerHwnd;
        private IntPtr _pendingHideExplorerHwnd;
        private IntPtr _explorerShownBehindSource;
        private bool _pendingRevealHasOriginalRect;
        private NativeMethods.RECT _pendingRevealOriginalRect;
        private readonly IExplorerService _explorerService;
        private readonly ExplorerWindowTrackingState _windowTracking;
        private readonly Func<TabBarViewModel, IntPtr, bool> _rebindExplorerWindow;
        private readonly Action<IntPtr> _showExplorerWindow;
        private readonly Action<IntPtr, NativeMethods.RECT> _moveExplorerWindow;
        private readonly Action<IntPtr> _postCloseWindow;
        private readonly Func<IntPtr, bool> _isWindow;
        private readonly Func<List<IntPtr>> _findExplorerWindows;
        private readonly Func<IntPtr, string> _getCurrentPath;
        private readonly Func<IntPtr, NativeMethods.RECT?> _getWindowRect;
        private readonly Func<string, bool> _openInNewWindow;
        private readonly Func<int, Task> _delayAsync;

        public ExplorerHostSwitchCoordinator(
            IExplorerService explorerService,
            ExplorerWindowTrackingState windowTracking,
            Func<TabBarViewModel, IntPtr, bool> rebindExplorerWindow,
            Action<IntPtr> showExplorerWindow,
            Action<IntPtr, NativeMethods.RECT> moveExplorerWindow,
            Action<IntPtr> postCloseWindow)
            : this(
                  explorerService,
                  windowTracking,
                  rebindExplorerWindow,
                  showExplorerWindow,
                  moveExplorerWindow,
                  postCloseWindow,
                  NativeMethods.IsWindow,
                  delegate { return explorerService != null ? explorerService.FindExplorerWindows() : new List<IntPtr>(); },
                  delegate (IntPtr hwnd) { return explorerService != null ? explorerService.GetCurrentPath(hwnd) : null; },
                  GetWindowRectCore,
                  delegate (string path) { return explorerService != null && explorerService.OpenInNewWindow(path); },
                  null,
                  null)
        {
        }

        internal ExplorerHostSwitchCoordinator(
            IExplorerService explorerService,
            ExplorerWindowTrackingState windowTracking,
            Func<TabBarViewModel, IntPtr, bool> rebindExplorerWindow,
            Action<IntPtr> showExplorerWindow,
            Action<IntPtr, NativeMethods.RECT> moveExplorerWindow,
            Action<IntPtr> postCloseWindow,
            Func<IntPtr, bool> isWindow,
            Func<List<IntPtr>> findExplorerWindows,
            Func<IntPtr, string> getCurrentPath,
            Func<string, bool> openInNewWindow,
            Action<int> sleep,
            Func<int, Task> delayAsync = null)
            : this(
                  explorerService,
                  windowTracking,
                  rebindExplorerWindow,
                  showExplorerWindow,
                  moveExplorerWindow,
                  postCloseWindow,
                  isWindow,
                  findExplorerWindows,
                  getCurrentPath,
                  GetWindowRectCore,
                  openInNewWindow,
                  sleep,
                  delayAsync)
        {
        }

        internal ExplorerHostSwitchCoordinator(
            IExplorerService explorerService,
            ExplorerWindowTrackingState windowTracking,
            Func<TabBarViewModel, IntPtr, bool> rebindExplorerWindow,
            Action<IntPtr> showExplorerWindow,
            Action<IntPtr, NativeMethods.RECT> moveExplorerWindow,
            Action<IntPtr> postCloseWindow,
            Func<IntPtr, bool> isWindow,
            Func<List<IntPtr>> findExplorerWindows,
            Func<IntPtr, string> getCurrentPath,
            Func<IntPtr, NativeMethods.RECT?> getWindowRect,
            Func<string, bool> openInNewWindow,
            Action<int> sleep,
            Func<int, Task> delayAsync = null)
        {
            _explorerService = explorerService;
            _windowTracking = windowTracking;
            _rebindExplorerWindow = rebindExplorerWindow;
            _showExplorerWindow = showExplorerWindow;
            _moveExplorerWindow = moveExplorerWindow;
            _postCloseWindow = postCloseWindow;
            _isWindow = isWindow;
            _findExplorerWindows = findExplorerWindows;
            _getCurrentPath = getCurrentPath;
            _getWindowRect = getWindowRect ?? GetWindowRectCore;
            _openInNewWindow = openInNewWindow;
            _delayAsync = delayAsync ?? CreateDelayAsync(sleep);
        }

        public bool PrepareForPath(TabBarViewModel viewModel, string targetPath)
        {
            if (System.Threading.SynchronizationContext.Current != null)
                throw new InvalidOperationException("Use PrepareForPathAsync on a synchronization-context thread.");
            return PrepareForPathAsync(viewModel, targetPath).GetAwaiter().GetResult();
        }

        public async Task<bool> PrepareForPathAsync(TabBarViewModel viewModel, string targetPath, Func<bool> isOperationCurrent = null)
        {
            if (_isPreparing) return false;
            _isPreparing = true;
            PreparationVersion++;
            HostRollbackFailed = false;
            _isOperationCurrent = isOperationCurrent;
            try
            {
                if (!CanApplyOperation()) return false;
                return await PrepareForPathCoreAsync(viewModel, targetPath);
            }
            catch (Exception ex)
            {
                if (_windowTracking != null) _windowTracking.CancelInternalHostSwitchLaunchRequest();
                try { CompletePendingReveal(); }
                catch (Exception cleanupException)
                {
                    AppLogger.LogError("ExplorerHostSwitchCoordinator", "Failed to reveal explorer after preparation failed.", cleanupException);
                }
                AppLogger.LogError("ExplorerHostSwitchCoordinator", "Failed to prepare the explorer host.", ex);
                return false;
            }
            finally
            {
                _isOperationCurrent = null;
                _isPreparing = false;
            }
        }

        private async Task<bool> PrepareForPathCoreAsync(TabBarViewModel viewModel, string targetPath)
        {
            _pendingRevealExplorerHwnd = IntPtr.Zero;
            _pendingRevealHasOriginalRect = false;
            _pendingRevealOriginalRect = default(NativeMethods.RECT);

            if (viewModel == null || string.IsNullOrEmpty(targetPath))
            {
                return true;
            }

            if (_explorerService == null ||
                _windowTracking == null ||
                _rebindExplorerWindow == null)
            {
                return true;
            }

            bool targetIsControlPanelPath = _explorerService.IsControlPanelPath(targetPath);
            IntPtr currentExplorerHwnd = viewModel.ExplorerHwnd;
            _preparedViewModel = viewModel;
            _preparedOriginalHwnd = currentExplorerHwnd;
            _preparedOriginalPath = viewModel.ActiveTab != null ? viewModel.ActiveTab.Path : null;
            _preparedOriginalIsControlPanel = CurrentHostIsControlPanel ??
                (viewModel.ActiveTab != null && _explorerService.IsControlPanelPath(viewModel.ActiveTab.Path));
            _preparedFailureVersion = viewModel.NavigationFailureVersion;
            bool currentRegistered = await IsRegisteredAsync(currentExplorerHwnd);
            if (!CanApplyOperation()) return false;
            if (!currentRegistered)
            {
                AppLogger.LogError("ExplorerHostSwitchCoordinator",
                    "Explorer host lost its Shell registration; preparing a replacement. hwnd=" + currentExplorerHwnd, null);
                return await TrySwitchToFreshExplorerHostAsync(viewModel, targetPath, currentExplorerHwnd);
            }
            System.Diagnostics.Stopwatch hostTypeTimer = AppLogger.StartDiagnosticTiming();
            bool currentIsControlPanelHost = await IsControlPanelHostAsync(currentExplorerHwnd, viewModel, targetIsControlPanelPath);
            _preparedOriginalIsControlPanel = currentIsControlPanelHost;
            if (!CanApplyOperation()) return false;
            AppLogger.LogDiagnosticTiming("Host.CurrentType", currentExplorerHwnd, hostTypeTimer);
            IntPtr parkedExplorerHwnd;
            AppLogger.LogDiagnostic(
                "ExplorerHostSwitchCoordinator",
                string.Format(
                    "PrepareForPath current={0} targetPath={1} targetIsControlPanel={2} currentIsControlPanel={3}",
                    currentExplorerHwnd,
                    targetPath ?? string.Empty,
                    targetIsControlPanelPath,
                    currentIsControlPanelHost));
            if (!_windowTracking.TryGetParkedExplorerOrigin(currentExplorerHwnd, out parkedExplorerHwnd))
            {
                AppLogger.LogDiagnostic(
                    "ExplorerHostSwitchCoordinator",
                    string.Format("PrepareForPath noParkedOrigin current={0}", currentExplorerHwnd));
                if (currentIsControlPanelHost != targetIsControlPanelPath)
                {
                    return await TrySwitchToFreshExplorerHostAsync(viewModel, targetPath, currentExplorerHwnd);
                }

                return true;
            }

            if (parkedExplorerHwnd == IntPtr.Zero || (_isWindow != null && !_isWindow(parkedExplorerHwnd)))
            {
                AppLogger.LogDiagnostic(
                    "ExplorerHostSwitchCoordinator",
                    string.Format("PrepareForPath invalidParkedOrigin current={0} parked={1}", currentExplorerHwnd, parkedExplorerHwnd));
                _windowTracking.ClearParkedExplorerOrigin(currentExplorerHwnd);
                if (currentIsControlPanelHost != targetIsControlPanelPath)
                {
                    return await TrySwitchToFreshExplorerHostAsync(viewModel, targetPath, currentExplorerHwnd);
                }

                return true;
            }

            bool parkedIsControlPanelHost = !currentIsControlPanelHost;
            bool shouldSwitchToParkedHost = targetIsControlPanelPath != currentIsControlPanelHost;

            if (!shouldSwitchToParkedHost)
            {
                AppLogger.LogDiagnostic(
                    "ExplorerHostSwitchCoordinator",
                    string.Format(
                        "PrepareForPath keepCurrentHost current={0} parked={1} parkedIsControlPanel={2}",
                        currentExplorerHwnd,
                        parkedExplorerHwnd,
                        parkedIsControlPanelHost));
                return true;
            }

            bool parkedRegistered = await IsRegisteredAsync(parkedExplorerHwnd);
            if (!CanApplyOperation()) return false;
            if (!parkedRegistered)
            {
                return await TrySwitchToFreshExplorerHostAsync(viewModel, targetPath, currentExplorerHwnd);
            }

            try
            {
                NativeMethods.RECT deferredRect;
                NativeMethods.RECT? currentExplorerRect = _windowTracking.DeferredOriginRestoreRects.TryGetValue(currentExplorerHwnd, out deferredRect)
                    ? deferredRect : (_getWindowRect != null ? _getWindowRect(currentExplorerHwnd) : null);
                NativeMethods.WINDOWPLACEMENT? currentPlacement = _windowTracking.GetHostSwitchRestorePlacement(currentExplorerHwnd);
                AlignHostBeforeRebind(parkedExplorerHwnd, currentExplorerRect);
                if (!RebindWithHostType(viewModel, parkedExplorerHwnd, parkedIsControlPanelHost))
                {
                    return false;
                }

                _windowTracking.StageRestorePlacement(parkedExplorerHwnd, currentPlacement);
                _windowTracking.TransferRestorePlacement(currentExplorerHwnd, parkedExplorerHwnd);
                _windowTracking.ClearParkedExplorerOrigin(currentExplorerHwnd);
                _windowTracking.RememberParkedExplorerOrigin(parkedExplorerHwnd, currentExplorerHwnd);
                _pendingHideExplorerHwnd = currentExplorerHwnd;
                _pendingRevealExplorerHwnd = parkedExplorerHwnd;
                PrepareBehindControlPanel(currentExplorerHwnd, parkedExplorerHwnd);
                if (currentExplorerRect.HasValue &&
                    NativeMethods.IsUsableWindowRestoreRect(currentExplorerRect.Value))
                {
                    _pendingRevealHasOriginalRect = true;
                    _pendingRevealOriginalRect = currentExplorerRect.Value;
                }
                else
                {
                    _pendingRevealHasOriginalRect = false;
                    _pendingRevealOriginalRect = default(NativeMethods.RECT);
                }
                AppLogger.LogDiagnostic(
                    "ExplorerHostSwitchCoordinator",
                    string.Format("PrepareForPath switchedToParkedHost current={0} parked={1}", currentExplorerHwnd, parkedExplorerHwnd));

                return true;
            }
            catch (Exception ex)
            {
                AppLogger.LogError("ExplorerHostSwitchCoordinator", "Failed to restore the original explorer host.", ex);
                return false;
            }
        }

        private async Task<bool> IsControlPanelHostAsync(IntPtr explorerHwnd, TabBarViewModel viewModel, bool targetIsControlPanelPath)
        {
            if (explorerHwnd == IntPtr.Zero || _explorerService == null)
            {
                return false;
            }

            TabItemViewModel activeTab = viewModel != null ? viewModel.ActiveTab : null;
            if (activeTab != null && !string.IsNullOrEmpty(activeTab.Path))
            {
                bool activeTabIsControlPanel = _explorerService.IsControlPanelPath(activeTab.Path);
                if (!targetIsControlPanelPath && activeTabIsControlPanel == targetIsControlPanelPath)
                {
                    return activeTabIsControlPanel;
                }
            }

            string currentPath = await GetCurrentPathAsync(explorerHwnd);
            if (!string.IsNullOrEmpty(currentPath))
            {
                _preparedOriginalPath = currentPath;
                return _explorerService.IsControlPanelPath(currentPath);
            }

            return activeTab != null && _explorerService.IsControlPanelPath(activeTab.Path);
        }

        private async Task<bool> TrySwitchToFreshExplorerHostAsync(TabBarViewModel viewModel, string targetPath, IntPtr currentExplorerHwnd)
        {
            if (_openInNewWindow == null || _findExplorerWindows == null)
            {
                return false;
            }

            HashSet<IntPtr> previousExplorerWindows = new HashSet<IntPtr>(_findExplorerWindows());
            HashSet<IntPtr> previousInternalWindows = new HashSet<IntPtr>(_windowTracking.InternalHostSwitchLaunchWindows);
            NativeMethods.WINDOWPLACEMENT? currentPlacement = _windowTracking.GetHostSwitchRestorePlacement(currentExplorerHwnd);
            NativeMethods.RECT deferredRect;
            NativeMethods.RECT? currentExplorerRect = _windowTracking.DeferredOriginRestoreRects.TryGetValue(currentExplorerHwnd, out deferredRect)
                ? deferredRect : (_getWindowRect != null ? _getWindowRect(currentExplorerHwnd) : null);
            AppLogger.LogDiagnostic(
                "ExplorerHostSwitchCoordinator",
                string.Format(
                    "TrySwitchToFreshExplorerHost current={0} targetPath={1} previousCount={2}",
                    currentExplorerHwnd,
                    targetPath ?? string.Empty,
                    previousExplorerWindows.Count));

            // Open the parent first so the restored item has a native Explorer Back entry.
            string launchPath = _explorerService.IsControlPanelPath(targetPath) &&
                !_explorerService.IsControlPanelRootPath(targetPath)
                ? _explorerService.AllControlPanelPath
                : targetPath;
            System.Diagnostics.Stopwatch launchTimer = AppLogger.StartDiagnosticTiming();
            _windowTracking.RegisterInternalHostSwitchLaunchRequest();
            if (!_openInNewWindow(launchPath))
            {
                _windowTracking.CancelInternalHostSwitchLaunchRequest();
                AppLogger.LogDiagnostic("ExplorerHostSwitchCoordinator", "TrySwitchToFreshExplorerHost openInNewWindowFailed");
                return false;
            }

            AppLogger.LogDiagnosticTiming("Host.LaunchReturned", currentExplorerHwnd, launchTimer);
            IntPtr newExplorerHwnd;
            try
            {
                newExplorerHwnd = await WaitForNewExplorerWindowAsync(previousExplorerWindows, currentExplorerHwnd, launchPath);
            }
            catch
            {
                RestoreUnclaimedLaunchWindows(previousExplorerWindows, previousInternalWindows);
                throw;
            }
            AppLogger.LogDiagnosticTiming("Host.WindowMatched", currentExplorerHwnd, launchTimer);
            if (newExplorerHwnd == IntPtr.Zero)
            {
                RestoreUnclaimedLaunchWindows(previousExplorerWindows, previousInternalWindows);
                _windowTracking.CancelInternalHostSwitchLaunchRequest();
                AppLogger.LogDiagnostic("ExplorerHostSwitchCoordinator", "TrySwitchToFreshExplorerHost noNewExplorerWindowFound");
                return false;
            }

            try
            {
                bool hadHiddenPending = _windowTracking.HiddenPendingAbsorb.ContainsKey(newExplorerHwnd);
                NativeMethods.RECT hiddenOriginalRect = default(NativeMethods.RECT);
                bool hadHiddenOriginalRect = _windowTracking.HiddenOriginalRects.TryGetValue(newExplorerHwnd, out hiddenOriginalRect);

                _windowTracking.ClearInternalHostSwitchLaunchWindow(newExplorerHwnd);
                if (hadHiddenPending)
                {
                    NativeMethods.ShowWindow(newExplorerHwnd, NativeMethods.SW_HIDE);
                }

                _windowTracking.HiddenPendingAbsorb.Remove(newExplorerHwnd);
                _windowTracking.HiddenOriginalRects.Remove(newExplorerHwnd);

                NativeMethods.RECT? preparedRect = currentExplorerRect.HasValue &&
                    NativeMethods.IsUsableWindowRestoreRect(currentExplorerRect.Value)
                    ? currentExplorerRect
                    : (hadHiddenOriginalRect ? (NativeMethods.RECT?)hiddenOriginalRect : null);
                if (!CanApplyOperation())
                {
                    RestorePreparedExplorerWindow(newExplorerHwnd, hadHiddenPending, hadHiddenOriginalRect, hiddenOriginalRect);
                    return false;
                }
                AlignHostBeforeRebind(newExplorerHwnd, preparedRect);

                AppLogger.LogDiagnostic("ExplorerHostSwitchCoordinator", string.Format(
                    "Rebind requested current={0} new={1}", currentExplorerHwnd, newExplorerHwnd));
                if (!RebindWithHostType(viewModel, newExplorerHwnd, _explorerService.IsControlPanelPath(targetPath)))
                {
                    AppLogger.LogDiagnostic("ExplorerHostSwitchCoordinator", "Rebind rejected");
                    RestorePreparedExplorerWindow(newExplorerHwnd, hadHiddenPending, hadHiddenOriginalRect, hiddenOriginalRect);
                    return false;
                }

                _windowTracking.StageRestorePlacement(newExplorerHwnd, currentPlacement);
                _windowTracking.TransferRestorePlacement(currentExplorerHwnd, newExplorerHwnd);
                _windowTracking.RememberParkedExplorerOrigin(newExplorerHwnd, currentExplorerHwnd);
                _pendingHideExplorerHwnd = currentExplorerHwnd;
                _pendingRevealExplorerHwnd = newExplorerHwnd;
                PrepareBehindControlPanel(currentExplorerHwnd, newExplorerHwnd);
                if (currentExplorerRect.HasValue &&
                    NativeMethods.IsUsableWindowRestoreRect(currentExplorerRect.Value))
                {
                    _pendingRevealHasOriginalRect = true;
                    _pendingRevealOriginalRect = currentExplorerRect.Value;
                }
                else
                {
                    _pendingRevealHasOriginalRect = hadHiddenOriginalRect &&
                        NativeMethods.IsUsableWindowRestoreRect(hiddenOriginalRect);
                    _pendingRevealOriginalRect = hiddenOriginalRect;
                }
                AppLogger.LogDiagnostic(
                    "ExplorerHostSwitchCoordinator",
                    string.Format(
                        "TrySwitchToFreshExplorerHost switchedToFreshHost current={0} new={1} hadHiddenPending={2}",
                        currentExplorerHwnd,
                        newExplorerHwnd,
                        hadHiddenPending));

                return true;
            }
            catch (Exception ex)
            {
                AppLogger.LogError("ExplorerHostSwitchCoordinator", "Failed to switch to a fresh explorer host.", ex);
                return false;
            }
        }

        private void RestoreUnclaimedLaunchWindows(HashSet<IntPtr> previousWindows, HashSet<IntPtr> previousInternalWindows)
        {
            foreach (IntPtr hwnd in new List<IntPtr>(_windowTracking.InternalHostSwitchLaunchWindows))
            {
                if (previousWindows.Contains(hwnd) || previousInternalWindows.Contains(hwnd)) continue;
                _windowTracking.RestoreHiddenWindow(hwnd);
                _windowTracking.IgnoreWindow(hwnd);
                if ((_isWindow == null || _isWindow(hwnd)) && _showExplorerWindow != null) _showExplorerWindow(hwnd);
            }
        }

        private async Task<IntPtr> WaitForNewExplorerWindowAsync(HashSet<IntPtr> previousExplorerWindows, IntPtr currentExplorerHwnd, string targetPath)
        {
            if (_findExplorerWindows == null)
            {
                return IntPtr.Zero;
            }

            System.Diagnostics.Stopwatch waitTimer = System.Diagnostics.Stopwatch.StartNew();
            for (int retry = 0; retry < NewHostPollingAttempts; retry++)
            {
                if (!CanApplyOperation() || waitTimer.Elapsed >= NewHostWaitTimeout) return IntPtr.Zero;
                if (_isWindow != null && !_isWindow(currentExplorerHwnd)) return IntPtr.Zero;
                System.Diagnostics.Stopwatch pollTimer = AppLogger.StartDiagnosticTiming();
                IntPtr matchedExplorerHwnd = await Services.ComThreadService.Instance.InvokeAsync(() =>
                {
                    AppLogger.LogDiagnosticTiming("Poll.QueueWait." + retry, currentExplorerHwnd, pollTimer);
                    return FindMatchingNewExplorerWindow(previousExplorerWindows, currentExplorerHwnd, targetPath, retry);
                });
                AppLogger.LogDiagnosticTiming("Poll.Completed." + retry, currentExplorerHwnd, pollTimer);
                if (matchedExplorerHwnd != IntPtr.Zero)
                {
                    return matchedExplorerHwnd;
                }

                if (!CanApplyOperation() || waitTimer.Elapsed >= NewHostWaitTimeout) return IntPtr.Zero;
                if (_delayAsync != null)
                {
                    int remaining = (int)Math.Ceiling((NewHostWaitTimeout - waitTimer.Elapsed).TotalMilliseconds);
                    if (remaining > 0) await _delayAsync(Math.Min(100, remaining));
                }
            }

            return IntPtr.Zero;
        }

        private bool RebindWithHostType(TabBarViewModel viewModel, IntPtr hwnd, bool isControlPanel)
        {
            bool? previous = CurrentHostIsControlPanel;
            bool succeeded = false;
            // Rebind updates the owner before the active tab changes.
            CurrentHostIsControlPanel = isControlPanel;
            try
            {
                succeeded = _rebindExplorerWindow(viewModel, hwnd);
                return succeeded;
            }
            finally
            {
                if (!succeeded)
                {
                    CurrentHostIsControlPanel = previous;
                }
            }
        }
        private void PrepareBehindControlPanel(IntPtr source, IntPtr destination)
        {
            _explorerShownBehindSource = IntPtr.Zero;
            if (!_preparedOriginalIsControlPanel || CurrentHostIsControlPanel != false ||
                !NativeMethods.IsWindowVisible(source)) return;

            NativeMethods.RECT sourceRect, destinationRect;
            if (!NativeMethods.GetWindowRect(source, out sourceRect) ||
                !NativeMethods.GetWindowRect(destination, out destinationRect) ||
                !NativeMethods.IsUsableWindowRestoreRect(sourceRect) ||
                sourceRect.Left != destinationRect.Left || sourceRect.Top != destinationRect.Top ||
                sourceRect.Right != destinationRect.Right || sourceRect.Bottom != destinationRect.Bottom) return;

            // Let Explorer prepare its visible folder view while the Control Panel still covers it.
            if (NativeMethods.SetWindowPos(destination, source, 0, 0, 0, 0, NativeMethods.SWP_SHOWWINDOW |
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE))
                _explorerShownBehindSource = destination;
        }

        private void CoverSourceBeforeHide(IntPtr source, IntPtr destination)
        {
            if (_explorerShownBehindSource != destination) return;
            _explorerShownBehindSource = IntPtr.Zero;
            if (!NativeMethods.IsWindowVisible(source) || !NativeMethods.IsWindowVisible(destination)) return;

            IntPtr foreground = GetForegroundWindow();
            if (foreground != source && foreground != destination)
            {
                // Clicking the tab makes our tab bar the foreground window.
                uint foregroundProcessId;
                NativeMethods.GetWindowThreadProcessId(foreground, out foregroundProcessId);
                using (System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess())
                {
                    if (foregroundProcessId != self.Id) return;
                }
            }

            IntPtr previous = NativeMethods.GetWindow(source, NativeMethods.GW_HWNDPREV);
            if (previous != destination && !NativeMethods.SetWindowPos(destination, previous, 0, 0, 0, 0,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE)) return;

            // Give DWM a composition pass with the destination above the source before hiding the source.
            NativeMethods.DwmFlush();
        }

        private void AlignHostBeforeRebind(IntPtr explorerHwnd, NativeMethods.RECT? rect)
        {
            // Rebinding immediately updates the tab bar from the host's current coordinates.
            if (_moveExplorerWindow != null && rect.HasValue &&
                NativeMethods.IsUsableWindowRestoreRect(rect.Value))
            {
                _moveExplorerWindow(explorerHwnd, rect.Value);
                _windowTracking.DeferredOriginRestoreRects.Remove(explorerHwnd);
            }
        }

        private void RestoreHostAfterFailedNavigation()
        {
            TabBarViewModel viewModel = _preparedViewModel;
            _preparedViewModel = null;
            if (viewModel == null || viewModel.ExplorerHwnd == _preparedOriginalHwnd ||
                viewModel.ExplorerHwnd != _pendingRevealExplorerHwnd) return;
            IntPtr original = _preparedOriginalHwnd;
            IntPtr expectedHost = viewModel.ExplorerHwnd;
            bool originalIsControlPanel = _preparedOriginalIsControlPanel;
            string originalPath = _preparedOriginalPath;
            bool hasRect = _pendingRevealHasOriginalRect;
            NativeMethods.RECT rect = _pendingRevealOriginalRect;
            if (viewModel.NavigationFailureVersion == _preparedFailureVersion)
            {
                if (viewModel.NavigationTracker.NavigatingToPath != null)
                {
                    viewModel.PendingHostRollback = delegate
                    {
                        RestoreHost(viewModel, expectedHost, original, originalIsControlPanel, originalPath, hasRect, rect);
                        CompletePendingReveal();
                    };
                }
                return;
            }
            RestoreHost(viewModel, expectedHost, original, originalIsControlPanel, originalPath, hasRect, rect);
        }

        private void RestoreHost(TabBarViewModel viewModel, IntPtr expectedHost, IntPtr original,
            bool originalIsControlPanel, string originalPath, bool hasRect, NativeMethods.RECT rect)
        {
            if (viewModel.ExplorerHwnd != expectedHost) return;
            // Do not let the new host's root overwrite the restored source tab.
            viewModel.IsRestoringControlPanelHost = true;
            try
            {
                if (AcceptanceTestHooks.RejectRollback())
                    throw new InvalidOperationException("Acceptance test host rollback rejection.");
                if (original == IntPtr.Zero || (_isWindow != null && !_isWindow(original)))
                    throw new InvalidOperationException("The original explorer host is no longer available.");
                IntPtr failedHost = viewModel.ExplorerHwnd;
                bool preserveSelection = viewModel.IsHostLocationUnconfirmed || viewModel.ShouldKeepImportedSelection(originalPath);
                AlignHostBeforeRebind(original,
                    hasRect ? (NativeMethods.RECT?)rect : null);
                if (!RebindWithHostType(viewModel, original, originalIsControlPanel))
                    throw new InvalidOperationException("The original explorer host could not be restored.");
                _windowTracking.TransferRestorePlacement(failedHost, original);
                _windowTracking.ClearParkedExplorerOrigin(failedHost);
                _windowTracking.RememberParkedExplorerOrigin(original, failedHost);
                _pendingHideExplorerHwnd = failedHost;
                _pendingRevealExplorerHwnd = original;
                _pendingRevealHasOriginalRect = hasRect;
                _pendingRevealOriginalRect = rect;
                if (!preserveSelection && !string.IsNullOrEmpty(originalPath) &&
                    (viewModel.ActiveTab == null || !viewModel.PathEquals(viewModel.ActiveTab.Path, originalPath)))
                {
                    TabItemViewModel source = viewModel.FindTabByPath(originalPath);
                    if (source == null)
                    {
                        source = viewModel.GetOrAddObservedTab(originalPath);
                    }
                    viewModel.SetActiveTabOnly(source);
                }
                viewModel.ClearCancelledNavigationTracking();
                viewModel.IsRestoringControlPanelHost = false;
            }
            catch (Exception ex)
            {
                HostRollbackFailed = true;
                viewModel.SuspendSynchronizationAfterHostRollbackFailure();
                AppLogger.LogError("ExplorerHostSwitchCoordinator", "Failed to roll back the explorer host; tab synchronization is suspended.", ex);
            }
        }
        public void CompletePendingReveal()
        {
            CompletePendingReveal(true);
        }

        internal void CompletePendingReveal(bool allowRollback)
        {
            // Stale completion still releases its hidden window, but owns no rollback.
            if (allowRollback) RestoreHostAfterFailedNavigation();
            else _preparedViewModel = null;
            if (_pendingRevealExplorerHwnd == IntPtr.Zero)
            {
                return;
            }

            IntPtr pendingHideExplorerHwnd = _pendingHideExplorerHwnd;
            _pendingHideExplorerHwnd = IntPtr.Zero;
            IntPtr pendingRevealExplorerHwnd = _pendingRevealExplorerHwnd;
            _pendingRevealExplorerHwnd = IntPtr.Zero;
            bool pendingRevealHasOriginalRect = _pendingRevealHasOriginalRect;
            NativeMethods.RECT pendingRevealOriginalRect = _pendingRevealOriginalRect;
            _pendingRevealHasOriginalRect = false;
            _pendingRevealOriginalRect = default(NativeMethods.RECT);
            AppLogger.LogDiagnostic(
                "ExplorerHostSwitchCoordinator",
                string.Format("CompletePendingReveal hwnd={0}", pendingRevealExplorerHwnd));

            if (pendingRevealHasOriginalRect &&
                NativeMethods.IsUsableWindowRestoreRect(pendingRevealOriginalRect) &&
                _moveExplorerWindow != null)
            {
                _moveExplorerWindow(pendingRevealExplorerHwnd, pendingRevealOriginalRect);
            }

            if (_showExplorerWindow != null)
            {
                AppLogger.LogDiagnosticPlacement("Reveal.Before", pendingRevealExplorerHwnd);
                _windowTracking.RestoreNormalPositionBeforeShow(pendingRevealExplorerHwnd);
                _showExplorerWindow(pendingRevealExplorerHwnd);
                // Transfer the foreground only while it still belongs to this host switch.
                IntPtr foreground = GetForegroundWindow();
                if (foreground != IntPtr.Zero &&
                    (foreground == pendingHideExplorerHwnd || foreground == pendingRevealExplorerHwnd))
                    ActivateExplorer(pendingRevealExplorerHwnd);
                // Keep the source visible until the destination is shown and foreground transfer is complete.
                if (pendingHideExplorerHwnd != IntPtr.Zero)
                {
                    CoverSourceBeforeHide(pendingHideExplorerHwnd, pendingRevealExplorerHwnd);
                    HideExplorer(pendingHideExplorerHwnd);
                }
                AppLogger.LogDiagnosticPlacement("Reveal.After", pendingRevealExplorerHwnd);
            }
        }

        private static void RestorePreparedExplorerWindow(
            IntPtr explorerHwnd,
            bool hadHiddenPending,
            bool hadHiddenOriginalRect,
            NativeMethods.RECT hiddenOriginalRect)
        {
            if (explorerHwnd == IntPtr.Zero || !hadHiddenPending || !NativeMethods.IsWindow(explorerHwnd))
            {
                return;
            }

            if (hadHiddenOriginalRect && hiddenOriginalRect.Width > 0 && hiddenOriginalRect.Height > 0)
            {
                NativeMethods.SetWindowPos(
                    explorerHwnd,
                    IntPtr.Zero,
                    hiddenOriginalRect.Left,
                    hiddenOriginalRect.Top,
                    0,
                    0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER);
            }

            NativeMethods.ShowWindow(explorerHwnd, NativeMethods.SW_SHOWNA);
        }

        private IntPtr FindMatchingNewExplorerWindow(HashSet<IntPtr> previousExplorerWindows, IntPtr currentExplorerHwnd, string targetPath, int retry)
        {
            List<IntPtr> explorerWindows = _findExplorerWindows();
            if (retry == 0 || retry == NewHostPollingAttempts - 1)
            {
                AppLogger.LogDiagnostic("ExplorerHostSwitchCoordinator", string.Format(
                    "FindNewWindow retry={0} current={1} target={2} previous=[{3}] observed=[{4}]",
                    retry, currentExplorerHwnd, targetPath,
                    string.Join(",", previousExplorerWindows), string.Join(",", explorerWindows)));
            }
            for (int i = 0; i < explorerWindows.Count; i++)
            {
                IntPtr hwnd = explorerWindows[i];
                if (hwnd == IntPtr.Zero || hwnd == currentExplorerHwnd || previousExplorerWindows.Contains(hwnd))
                {
                    continue;
                }

                if (_isWindow != null && !_isWindow(hwnd))
                {
                    continue;
                }

                if (_explorerService != null && !_explorerService.IsExplorerWindowRegistered(hwnd)) continue;
                string currentPath = _getCurrentPath != null ? _getCurrentPath(hwnd) : null;
                if (retry == 0 || retry == NewHostPollingAttempts - 1)
                {
                    AppLogger.LogDiagnostic("ExplorerHostSwitchCoordinator", string.Format(
                        "NewWindowCandidate retry={0} hwnd={1} currentPath={2} targetPath={3}",
                        retry, hwnd, currentPath ?? "<null>", targetPath));
                }
                if (_explorerService == null || string.IsNullOrEmpty(currentPath))
                {
                    continue;
                }

                if (!AreEquivalentNewWindowPaths(currentPath, targetPath))
                {
                    continue;
                }

                AppLogger.LogDiagnostic(
                    "ExplorerHostSwitchCoordinator",
                    string.Format(
                        "WaitForNewExplorerWindow matched hwnd={0} retry={1} currentPath={2}",
                        hwnd,
                        retry,
                        currentPath ?? string.Empty));
                return hwnd;
            }

            return IntPtr.Zero;
        }

        private bool AreEquivalentNewWindowPaths(string currentPath, string targetPath)
        {
            if (_explorerService == null || string.IsNullOrEmpty(currentPath) || string.IsNullOrEmpty(targetPath))
            {
                return false;
            }

            // Explorer can report the Control Panel root with a different namespace GUID.
            if (_explorerService.IsControlPanelRootPath(currentPath) &&
                _explorerService.IsControlPanelRootPath(targetPath))
            {
                return true;
            }

            string normalizedCurrentPath = _explorerService.NormalizeKnownPath(currentPath);
            string normalizedTargetPath = _explorerService.NormalizeKnownPath(targetPath);
            if (!string.IsNullOrEmpty(normalizedCurrentPath) &&
                !string.IsNullOrEmpty(normalizedTargetPath) &&
                string.Equals(normalizedCurrentPath, normalizedTargetPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string resolvedHomePath = _explorerService.GetResolvedHomeFolderPath();
            if (string.IsNullOrEmpty(resolvedHomePath))
            {
                return false;
            }

            string trimmedCurrentPath = currentPath.TrimEnd('\\');
            string trimmedResolvedHomePath = resolvedHomePath.TrimEnd('\\');
            if (!string.Equals(trimmedCurrentPath, trimmedResolvedHomePath, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string normalizedHomePath = _explorerService.NormalizeKnownPath(_explorerService.HomeFolderPath);
            return string.Equals(targetPath.TrimEnd('\\'), trimmedResolvedHomePath, StringComparison.OrdinalIgnoreCase) ||
                   (!string.IsNullOrEmpty(normalizedTargetPath) &&
                    !string.IsNullOrEmpty(normalizedHomePath) &&
                    string.Equals(normalizedTargetPath, normalizedHomePath, StringComparison.OrdinalIgnoreCase));
        }

        private static Func<int, Task> CreateDelayAsync(Action<int> sleep)
        {
            if (sleep != null)
            {
                return milliseconds =>
                {
                    sleep(milliseconds);
                    return Task.CompletedTask;
                };
            }

            return milliseconds => Task.Delay(milliseconds);
        }

        private static NativeMethods.RECT? GetWindowRectCore(IntPtr hwnd)
        {
            NativeMethods.RECT rect;
            if (hwnd != IntPtr.Zero && NativeMethods.GetWindowRect(hwnd, out rect))
            {
                return rect;
            }

            return null;
        }

        private Task<bool> IsRegisteredAsync(IntPtr explorerHwnd)
        {
            return ComThreadService.Instance.InvokeAsync(() => _explorerService.IsExplorerWindowRegistered(explorerHwnd));
        }

        private Task<string> GetCurrentPathAsync(IntPtr explorerHwnd)
        {
            if (_getCurrentPath == null)
            {
                return Task.FromResult<string>(null);
            }

            return Services.ComThreadService.Instance.InvokeAsync(() => _getCurrentPath(explorerHwnd));
        }
    }
}



