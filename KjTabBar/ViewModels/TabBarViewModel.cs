using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Tasks;
using KjTabBar.Helpers;
using KjTabBar.Models;
using KjTabBar.Services;

namespace KjTabBar.ViewModels
{
    public class TabBarViewModel : ViewModelBase, IDisposable
    {
        internal const int MaxTabCount = 255;
        internal bool CanAddTab => _tabs.Count + (_pendingCloseRollback != null ? _pendingCloseReservedTabCount : 0) < MaxTabCount;

        private IntPtr _explorerHwnd;
        private ObservableCollection<TabItemViewModel> _tabs;
        private readonly HashSet<TabItemViewModel> _ownedIconTabs = new HashSet<TabItemViewModel>();
        private TabItemViewModel _activeTab;
        private int _activeTabIndex;
        private readonly TabNavigationStateTracker _navigationTracker = new TabNavigationStateTracker();

        private System.Windows.Media.FontFamily _fontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        private double _fontSize = 11.5;
        private System.Windows.FontWeight _fontWeight = System.Windows.FontWeights.Normal;
        private System.Windows.FontStyle _fontStyle = System.Windows.FontStyles.Normal;
        private System.Windows.Visibility _windowVisibility = System.Windows.Visibility.Visible;
        private IUserSettings _userSettings;
        private IExplorerService _explorerService;
        private bool _isDisposed;
        private System.Windows.Threading.Dispatcher _metadataDispatcher;
        private int _metadataUpdateQueued;
        private readonly Dictionary<string, string> _pendingFolderTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _resolvedFolderTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _isReopeningClosedTabs;
        private bool _isClosingTabs;
        private bool _isPreparingTabOperation;
        private TaskCompletionSource<bool> _availabilityCheckCompletion;
        private System.Threading.CancellationTokenSource _availabilityCheckCancellation;
        private long _tabClickVersion;
        private long _importFileVersion;
        private int _selectionsInFlight;
        private bool _externalTabOperation;
        private Func<bool> _canApplyPreparedTabOperation;
        internal bool IsPreparedTabOperationCurrent() => _canApplyPreparedTabOperation != null && _canApplyPreparedTabOperation();
        internal bool LastNavigationFailed { get; private set; }
        internal long NavigationFailureVersion { get; private set; }
        private Action _pendingCloseRollback;
        private int _pendingCloseReservedTabCount;
        private HashSet<ClosedTabInfo> _pendingCloseRestoredHistory;
        private string[] _pendingClosePaths;
        private List<List<ClosedTabInfo>> _pendingCloseHistory;
        private string _pendingCloseActivePath;
        private int? _pendingCloseActiveIndex;
        internal string[] PendingClosePaths => _pendingCloseRollback != null ? _pendingClosePaths : null;
        internal string PendingCloseActivePath => _pendingCloseActivePath;
        internal int? PendingCloseActiveIndex => _pendingCloseActiveIndex;
        internal bool IsDisposed => _isDisposed;
        internal Action PendingHostRollback { get; set; }
        private long _selectionVersion;
        internal long SynchronizationVersion { get; private set; }
        internal bool IsTabOperationPending => _isPreparingTabOperation || _isClosingTabs || _isReopeningClosedTabs || _selectionsInFlight > 0 || _externalTabOperation;

        internal bool TryBeginExternalTabOperation()
        {
            if (_isDisposed || IsTabOperationPending) return false;
            _externalTabOperation = true;
            return true;
        }

        internal void EndExternalTabOperation() { _externalTabOperation = false; }
        internal bool IsExternalOperationCurrent(long version)
        {
            return !_isDisposed && _externalTabOperation && SynchronizationVersion == version;
        }

        internal bool IsSynchronizationCurrent(long version)
        {
            return !_isDisposed && !IsTabOperationPending && SynchronizationVersion == version;
        }

        private void InvalidateSelection()
        {
            _selectionVersion++;
            SynchronizationVersion++;
        }

        private readonly TabBarExplorerSynchronizer _synchronizer;

        internal bool IsRestoringControlPanelHost { get; set; }
        internal bool IsHostLocationUnconfirmed { get; private set; }

        internal void SuspendSynchronizationAfterHostRollbackFailure()
        {
            IsHostLocationUnconfirmed = true;
            IsRestoringControlPanelHost = true;
            AcceptanceTestHooks.Trace("rollback-protected", this);
        }

        internal bool ShouldKeepTabsForUnconfirmedHost(string currentPath)
        {
            if (!IsHostLocationUnconfirmed) return false;
            // Failed recovery attempts must not make the host's root a saved tab.
            // Resume only on an observed arrival, including a tracked late arrival.
            TabItemViewModel arrivedTab = null;
            if (!string.IsNullOrEmpty(currentPath))
            {
                if (_activeTab != null && PathEquals(currentPath, _activeTab.Path)) arrivedTab = _activeTab;
                else if (_navigationTracker.NavigatingToPath == null && IsCancelledNavigationMatch(currentPath))
                    arrivedTab = FindTabByPath(currentPath);
            }
            if (arrivedTab != null)
            {
                // Commit the arrival before releasing protection, even during host-switch grace.
                if (arrivedTab != _activeTab) SetActiveTabOnly(arrivedTab);
                IsHostLocationUnconfirmed = false;
                AcceptanceTestHooks.Trace("sync-arrival-confirmed", this, currentPath);
                return false;
            }
            if (_navigationTracker.NavigatingToPath != null &&
                (DateTime.UtcNow - _navigationTracker.NavigateStartTime).TotalSeconds > 5)
                TimeoutPendingNavigation();
            AcceptanceTestHooks.Trace("sync-protected", this, currentPath);
            return true;
        }

        private string _persistedRestoreSourcePath;


        internal async Task SelectPersistedTabAsync(TabItemViewModel tab, Action<bool> completePendingReveal)
        {
            bool preserveSelection = IsRestoringControlPanelHost && _activeTab == tab &&
                _importSelectionVersion == _selectionVersion;
            string path = tab.Path;
            IntPtr host = _explorerHwnd;
            Task selection = SelectTabCoreAsync(tab);
            long version = _selectionVersion;
            long synchronizationVersion = SynchronizationVersion;
            Func<bool> isCurrent = () => !_isDisposed && _selectionVersion == version &&
                _activeTab == tab && _tabs.Contains(tab) && PathEquals(tab.Path, path);
            Action preserve = () =>
            {
                _importSelectionVersion = _selectionVersion;
                _importHost = _explorerHwnd;
            };
            try { await selection; }
            finally
            {
                bool operationCurrent = isCurrent() && _explorerHwnd == host &&
                    SynchronizationVersion == synchronizationVersion;
                bool restoreProtection = preserveSelection && operationCurrent;
                if (restoreProtection) preserve();
                completePendingReveal(operationCurrent);
                if (restoreProtection && isCurrent())
                {
                    // Host preparation and selection are part of the same saved restore.
                    // Only its own completion/rollback may renew the source protection.
                    preserve();
                    Action rollback = PendingHostRollback;
                    long rollbackVersion = SynchronizationVersion;
                    if (rollback != null)
                    {
                        PendingHostRollback = () =>
                        {
                            if (!isCurrent() || _explorerHwnd != host || SynchronizationVersion != rollbackVersion) return;
                            preserve();
                            rollback();
                            if (isCurrent()) preserve();
                        };
                    }
                }
            }
        }

        internal void CancelPersistedHostRestoration(string currentPath)
        {
            if (_isDisposed || !IsRestoringControlPanelHost) return;
            string path = string.IsNullOrEmpty(currentPath) ? _persistedRestoreSourcePath : currentPath;
            if (string.IsNullOrEmpty(path)) return;
            if (ShouldKeepImportedSelection(path))
            {
                IsRestoringControlPanelHost = false;
                ClearPendingNavigationTracking();
                return;
            }
            TabItemViewModel source = FindTabByPath(path);
            if (source == null)
            {
                source = GetOrAddObservedTab(path);
            }
            ClearPendingNavigationTracking();
            SetActiveTabOnly(source);
            _navigationTracker.InvalidateCache();
        }

        public IntPtr ExplorerHwnd
        {
            get { return _explorerHwnd; }
        }

        internal void SetExplorerHwnd(IntPtr explorerHwnd)
        {
            if (explorerHwnd == IntPtr.Zero)
            {
                return;
            }

            IntPtr previousExplorerHwnd = _explorerHwnd;
            _explorerHwnd = explorerHwnd;
            if (previousExplorerHwnd != explorerHwnd)
            {
                SynchronizationVersion++;
                _navigationTracker.NotifyExplorerHostChanged();
            }
            AppLogger.LogDiagnostic(
                "TabBarViewModel",
                string.Format(
                    "SetExplorerHwnd previous={0} current={1} activeTab={2}",
                    previousExplorerHwnd,
                    _explorerHwnd,
                    ActiveTab != null ? ActiveTab.Path ?? string.Empty : string.Empty));
        }

        internal TabNavigationStateTracker NavigationTracker
        {
            get { return _navigationTracker; }
        }

        private ClosedTabHistory _closedTabHistory = new ClosedTabHistory();

        internal List<List<ClosedTabInfo>> GetPersistableHistory()
        {
            return _pendingCloseRollback != null ? _pendingCloseHistory : _closedTabHistory.GetBatches();
        }

        internal void RestoreHistory(List<List<ClosedTabInfo>> batches)
        {
            _closedTabHistory.RestoreBatches(batches);
            OnPropertyChanged("HasClosedTabs");
        }

        internal List<ClosedTabInfo> GetHistoryItems()
        {
            List<ClosedTabInfo> items = _closedTabHistory.GetRecordedItems();
            items.Reverse();
            return items;
        }

        public bool HasClosedTabs
        {
            get { return _closedTabHistory.HasItems; }
        }

        private void StartHistoryBatch()
        {
            _closedTabHistory.StartBatch();
        }

        private void EndHistoryBatch()
        {
            if (_closedTabHistory.EndBatch())
            {
                OnPropertyChanged("HasClosedTabs");
            }
        }

        public ObservableCollection<TabItemViewModel> Tabs
        {
            get { return _tabs; }
        }

        public TabItemViewModel ActiveTab
        {
            get { return _activeTab; }
            set
            {
                InvalidateSelection();
                _navigationTracker.InvalidateCache();
                if (_activeTab != null) _activeTab.IsActive = false;
                _activeTab = value;
                if (_activeTab != null) _activeTab.IsActive = true;
                OnPropertyChanged("ActiveTab");
            }
        }

        public int ActiveTabIndex
        {
            get { return _activeTabIndex; }
            set { _activeTabIndex = value; OnPropertyChanged("ActiveTabIndex"); }
        }

        public System.Windows.Media.FontFamily FontFamily
        {
            get { return _fontFamily; }
            set { _fontFamily = value; OnPropertyChanged("FontFamily"); }
        }

        public double FontSize
        {
            get { return _fontSize; }
            set { _fontSize = value; OnPropertyChanged("FontSize"); }
        }

        public System.Windows.FontWeight FontWeight
        {
            get { return _fontWeight; }
            set { _fontWeight = value; OnPropertyChanged("FontWeight"); }
        }

        public System.Windows.FontStyle FontStyle
        {
            get { return _fontStyle; }
            set { _fontStyle = value; OnPropertyChanged("FontStyle"); }
        }

        public System.Windows.Visibility WindowVisibility
        {
            get { return _windowVisibility; }
            set { _windowVisibility = value; OnPropertyChanged("WindowVisibility"); }
        }

        public TabBarViewModel(IntPtr explorerHwnd, IUserSettings userSettings, IExplorerService explorerService)
            : this(explorerHwnd, userSettings, explorerService, null)
        {
        }

        internal TabBarViewModel(IntPtr explorerHwnd, IUserSettings userSettings, IExplorerService explorerService, string initialPath)
        {
            _userSettings = userSettings;
            _explorerService = explorerService;
            if (_userSettings != null)
            {
                _userSettings.SettingsChanged += UserSettings_SettingsChanged;
                ApplyUserSettings();
            }

            _explorerHwnd = explorerHwnd;
            _tabs = new ObservableCollection<TabItemViewModel>();
            _tabs.CollectionChanged += Tabs_CollectionChanged;

            string currentPath = initialPath;
            if (string.IsNullOrEmpty(currentPath))
            {
                currentPath = _explorerService.GetCurrentPath(explorerHwnd);
            }
            if (string.IsNullOrEmpty(currentPath))
            {
                currentPath = _explorerService.GetResolvedHomeFolderPath();
            }
            string title = _explorerService.GetFolderName(currentPath);
            TabItemViewModel firstTab = new TabItemViewModel(currentPath, title, _explorerService);
            _tabs.Add(firstTab);
            ActiveTab = firstTab;
            _activeTabIndex = 0;
            UpdateTabTitles();

            _synchronizer = new TabBarExplorerSynchronizer(this, _explorerService);
            ExplorerManager manager = _explorerService as ExplorerManager;
            if (manager != null && manager.UsesShellWorker)
            {
                _metadataDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                manager.FolderTitlesChanged += FolderTitlesChanged;
            }
        }

        private void Tabs_CollectionChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move) return;
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                foreach (TabItemViewModel tab in _ownedIconTabs) tab.StopIconUpdates();
                _ownedIconTabs.Clear();
            }
            if (e.OldItems != null)
                foreach (TabItemViewModel tab in e.OldItems)
                    if (!_tabs.Contains(tab)) { _ownedIconTabs.Remove(tab); tab.StopIconUpdates(); }
            if (e.NewItems != null)
                foreach (TabItemViewModel tab in e.NewItems)
                {
                    _ownedIconTabs.Add(tab);
                    if (_isDisposed) tab.StopIconUpdates();
                    else tab.ResumeIconUpdates();
                }
        }

        private void FolderTitlesChanged(object sender, EventArgs e)
        {
            ShellMetadataChangedEventArgs change = e as ShellMetadataChangedEventArgs;
            if (change == null || _isDisposed || _metadataDispatcher == null || _metadataDispatcher.HasShutdownStarted) return;
            lock (_pendingFolderTitles) _pendingFolderTitles[change.Key] = change.Value;
            if (System.Threading.Interlocked.Exchange(ref _metadataUpdateQueued, 1) != 0) return;
            _metadataDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(delegate
            {
                Dictionary<string, string> changes;
                lock (_pendingFolderTitles)
                {
                    changes = new Dictionary<string, string>(_pendingFolderTitles, StringComparer.OrdinalIgnoreCase);
                    _pendingFolderTitles.Clear();
                    System.Threading.Interlocked.Exchange(ref _metadataUpdateQueued, 0);
                }
                if (_isDisposed) return;
                ApplyFolderTitleChanges(changes);
            }));
        }

        internal void ApplyFolderTitleChanges(IDictionary<string, string> changes)
        {
            // Consume notification values directly: rereading every tab here causes
            // cache eviction/refresh cycles when the open tabs exceed cache capacity.
            ExplorerManager manager = _explorerService as ExplorerManager;
            HashSet<string> livePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TabItemViewModel tab in _tabs)
            {
                string path = tab.Path ?? string.Empty;
                livePaths.Add(path);
                string title;
                if (changes.TryGetValue(ShellOperation.FolderName + ":" + path, out title))
                {
                    tab.BaseTitle = title;
                    _resolvedFolderTitles.Add(path);
                }
                else if (manager != null && manager.UsesShellWorker && !_resolvedFolderTitles.Contains(path))
                {
                    // Requests beyond the worker queue limit were not submitted. Retry
                    // only unresolved names, never names already delivered and evicted.
                    if (manager.TryGetCachedFolderName(path, out title))
                    {
                        tab.BaseTitle = title;
                        _resolvedFolderTitles.Add(path);
                    }
                    else manager.GetFolderName(path);
                }
            }
            _resolvedFolderTitles.IntersectWith(livePaths);
            UpdateTabTitles();
        }

        private void ApplyUserSettings()
        {
            if (_userSettings == null) return;
            if (!string.IsNullOrEmpty(_userSettings.FontFamily))
            {
                try { FontFamily = new System.Windows.Media.FontFamily(_userSettings.FontFamily); } catch { }
            }
            if (_userSettings.FontSize > 0)
            {
                FontSize = _userSettings.FontSize;
            }
            FontWeight = _userSettings.IsBold ? System.Windows.FontWeights.Bold : System.Windows.FontWeights.Normal;
            FontStyle = _userSettings.IsItalic ? System.Windows.FontStyles.Italic : System.Windows.FontStyles.Normal;
        }

        private void UserSettings_SettingsChanged(object sender, EventArgs e)
        {
            if (_isDisposed) return;
            ApplyUserSettings();
        }

        public void Dispose()
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            if (_availabilityCheckCancellation != null) _availabilityCheckCancellation.Cancel();
            foreach (TabItemViewModel tab in _tabs) tab.StopIconUpdates();
            ExplorerManager manager = _explorerService as ExplorerManager;
            if (manager != null) manager.FolderTitlesChanged -= FolderTitlesChanged;
            if (_userSettings != null)
            {
                _userSettings.SettingsChanged -= UserSettings_SettingsChanged;
            }
        }

        internal TabItemViewModel FindTabByPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string normalizedPath = NormalizeTabPath(path).TrimEnd('\\');
            for (int i = 0; i < _tabs.Count; i++)
            {
                if (_tabs[i].Path != null)
                {
                    string tabPath = NormalizeTabPath(_tabs[i].Path);
                    if (tabPath != null &&
                        string.Equals(tabPath.TrimEnd('\\'), normalizedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return _tabs[i];
                    }
                }
            }
            return null;
        }

        internal TabItemViewModel FindDesktopLaunchTab(string path, TabItemViewModel excludedTab = null)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (_activeTab != null && _activeTab != excludedTab && _tabs.Contains(_activeTab) && DesktopLaunchPathEquals(_activeTab.Path, path))
                return _activeTab;
            foreach (TabItemViewModel tab in _tabs)
                if (tab != excludedTab && DesktopLaunchPathEquals(tab.Path, path)) return tab;
            return null;
        }

        internal void AdoptDesktopLaunchPath(string path, TabItemViewModel source, string originalPath, string originalTitle)
        {
            bool sameOriginal = DesktopLaunchPathEquals(path, originalPath);
            TabItemViewModel match = sameOriginal ? source : FindDesktopLaunchTab(path, source);
            if (match == null)
            {
                if (CanAddTab)
                {
                    match = new TabItemViewModel(path, _explorerService.GetFolderName(path), _explorerService);
                    _tabs.Add(match);
                }
                else
                {
                    RecordClosedTab(originalPath, GetTabIndex(source));
                    match = source;
                    match.Path = path;
                    match.BaseTitle = _explorerService.GetFolderName(path);
                }
            }
            if (!sameOriginal && match != source)
            {
                source.Path = originalPath;
                source.BaseTitle = originalTitle;
            }
            ClearPendingNavigationTracking();
            ClearCancelledNavigationTracking();
            NavigationTracker.UpdateCache(path, DateTime.UtcNow);
            SetActiveTabOnly(match);
            UpdateTabTitles();
        }

        internal bool DesktopLaunchPathEquals(string first, string second)
        {
            if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second)) return false;
            if (PathEquals(first, second)) return true;
            if (_explorerService.IsControlPanelRootPath(first) && _explorerService.IsControlPanelRootPath(second)) return true;
            string normalizedFirst = _explorerService.NormalizeShellNamespacePath(first);
            string normalizedSecond = _explorerService.NormalizeShellNamespacePath(second);
            return !string.IsNullOrEmpty(normalizedFirst) && !string.IsNullOrEmpty(normalizedSecond) &&
                string.Equals(normalizedFirst.TrimEnd('\\'), normalizedSecond.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }

        internal TabItemViewModel GetOrAddObservedTab(string path)
        {
            TabItemViewModel tab = FindTabByPath(path);
            if (tab != null) return tab;
            if (CanAddTab)
            {
                tab = new TabItemViewModel(path, _explorerService.GetFolderName(path), _explorerService);
                _tabs.Add(tab);
            }
            else
            {
                tab = _activeTab ?? _tabs[0];
                RecordClosedTab(tab.Path, GetTabIndex(tab));
                tab.Path = path;
                tab.BaseTitle = _explorerService.GetFolderName(path);
                tab.Title = tab.BaseTitle;
            }
            return tab;
        }

        public void AddTab()
        {
            if (!CanAddTab) return;
            string currentPath = null;
            if (_activeTab != null && !string.IsNullOrEmpty(_activeTab.Path))
            {
                currentPath = NormalizeTabPath(_activeTab.Path);
            }
            if (string.IsNullOrEmpty(currentPath))
            {
                currentPath = _explorerService.GetCurrentPath(_explorerHwnd);
            }
            if (string.IsNullOrEmpty(currentPath))
            {
                currentPath = _explorerService.GetResolvedHomeFolderPath();
            }

            string title = _explorerService.GetFolderName(currentPath);
            TabItemViewModel newTab = new TabItemViewModel(currentPath, title, _explorerService);
            _tabs.Add(newTab);
            SelectTab(newTab);
            UpdateTabTitles();
        }

        public void AddTabWithPath(string path)
        {
            AddTabWithPath(path, false);
        }

        public void AddTabWithPath(string path, bool allowSpecialPath)
        {
            if (string.IsNullOrEmpty(path)) return;

            int insertIndex = _activeTabIndex + 1;
            if (insertIndex > _tabs.Count) insertIndex = _tabs.Count;

            InsertTabWithPath(path, insertIndex, allowSpecialPath);
        }

        public void AddTabWithPathAndSelect(string path, System.Collections.Generic.List<string> selectedItems)
        {
            AddTabWithPathAndSelect(path, selectedItems, false);
        }

        public void AddTabWithPathAndSelect(string path, System.Collections.Generic.List<string> selectedItems, bool allowSpecialPath)
        {
            if (!CanAddTab || string.IsNullOrEmpty(path)) return;
            _navigationTracker.PendingSelectedItems = selectedItems;
            AddTabWithPath(path, allowSpecialPath);
        }

        public void InsertTabWithPathAndSelect(string path, int index, System.Collections.Generic.List<string> selectedItems, bool allowSpecialPath)
        {
            if (!CanAddTab || string.IsNullOrEmpty(path)) return;
            _navigationTracker.PendingSelectedItems = selectedItems;
            InsertTabWithPath(path, index, allowSpecialPath);
        }

        public void InsertTabWithPath(string path, int index)
        {
            InsertTabWithPath(path, index, false);
        }

        public void InsertTabWithPath(string path, int index, bool allowSpecialPath)
        {
            TryInsertTabWithPath(path, index, allowSpecialPath);
        }

        public bool TryInsertTabWithPath(string path, int index, bool allowSpecialPath)
        {
            if (_isDisposed || !CanAddTab || string.IsNullOrEmpty(path)) return false;
            path = NormalizeTabPath(path);
            if (!allowSpecialPath && _explorerService.IsControlPanelPath(path)) return false;
            ObserveSelection(InsertTabCoreAsync(path, index, allowSpecialPath));
            return true;
        }

        internal async Task<bool> InsertTabCoreAsync(string path, int index, bool allowSpecialPath, bool removeOnFailure = false)
        {
            if (_isDisposed || !CanAddTab || string.IsNullOrEmpty(path)) return false;
            path = NormalizeTabPath(path);
            if (!allowSpecialPath && _explorerService.IsControlPanelPath(path)) return false;
            TabItemViewModel previous = _activeTab;
            TabItemViewModel newTab = new TabItemViewModel(path, _explorerService.GetFolderName(path), _explorerService);
            _tabs.Insert(Math.Max(0, Math.Min(index, _tabs.Count)), newTab);
            ActiveTabIndex = GetTabIndex(_activeTab);
            bool selected = false;
            try
            {
                await SelectTabCoreAsync(newTab);
                selected = !LastNavigationFailed && _activeTab == newTab && !_isDisposed;
                return selected;
            }
            finally
            {
                if (removeOnFailure && !selected)
                {
                    _tabs.Remove(newTab);
                    if (_activeTab == newTab && _tabs.Contains(previous)) SetActiveTabOnly(previous);
                    ActiveTabIndex = GetTabIndex(_activeTab);
                }
                UpdateTabTitles();
            }
        }

        public void DuplicateTab(TabItemViewModel tab)
        {
            ObserveSelection(DuplicateTabCoreAsync(tab));
        }

        private async Task DuplicateTabCoreAsync(TabItemViewModel tab)
        {
            if (!CanAddTab || tab == null) return;
            string path = tab.Path;
            if (string.IsNullOrEmpty(path))
            {
                path = _explorerService.GetResolvedHomeFolderPath();
            }

            int index = GetTabIndex(tab);
            if (index < 0) return;

            int newIndex = index + 1;
            string title = _explorerService.GetFolderName(path);
            TabItemViewModel newTab = new TabItemViewModel(path, title, _explorerService);
            _tabs.Insert(newIndex, newTab);
            ActiveTabIndex = GetTabIndex(_activeTab);
            await SelectTabCoreAsync(newTab);
            UpdateTabTitles();
        }

        public void MoveTab(int oldIndex, int newIndex)
        {
            if (oldIndex < 0 || oldIndex >= _tabs.Count) return;
            if (newIndex < 0 || newIndex > _tabs.Count) return;

            if (newIndex == _tabs.Count) newIndex--;
            if (oldIndex == newIndex) return;

            _tabs.Move(oldIndex, newIndex);

            for (int i = 0; i < _tabs.Count; i++)
            {
                if (_tabs[i] == _activeTab)
                {
                    ActiveTabIndex = i;
                    break;
                }
            }
        }

        private int GetTabIndex(TabItemViewModel tab)
        {
            if (tab == null)
            {
                return -1;
            }

            for (int i = 0; i < _tabs.Count; i++)
            {
                if (_tabs[i] == tab)
                {
                    return i;
                }
            }

            return -1;
        }

        internal void SetActiveTabOnly(TabItemViewModel tab)
        {
            if (tab == null)
            {
                return;
            }

            ActiveTab = tab;
            ActiveTabIndex = GetTabIndex(tab);
        }

        internal void ClearPendingNavigationTracking()
        {
            _pendingCloseRollback = null;
            PendingHostRollback = null;
            _navigationTracker.ClearPending();
        }

        internal void ClearCancelledNavigationTracking()
        {
            _navigationTracker.ClearCancelled();
        }

        internal bool IsCancelledNavigationMatch(string currentPath)
        {
            return _navigationTracker.IsCancelledNavigationMatch(currentPath, PathEquals);
        }

        internal void TimeoutPendingNavigation()
        {
            if (_navigationTracker.NavigatingToPath == null) return;
            AcceptanceTestHooks.Trace("navigation-timeout", this);
            Action restoreTabs = _pendingCloseRollback;
            Action restoreHost = PendingHostRollback;
            _pendingCloseRollback = null;
            PendingHostRollback = null;
            if (restoreTabs != null) restoreTabs();
            CancelPendingNavigation();
            if (restoreHost != null) restoreHost();
        }

        private void RegisterCloseRollback(List<TabItemViewModel> before, List<ClosedTabInfo> previousRecords,
            TabItemViewModel previousActive, List<List<ClosedTabInfo>> previousHistory)
        {
            if (_navigationTracker.NavigatingToPath == null || previousActive == null || _tabs.Contains(previousActive)) return;
            List<TabItemViewModel> removed = before.FindAll(tab => !_tabs.Contains(tab));
            List<TabItemViewModel> added = new List<TabItemViewModel>();
            foreach (TabItemViewModel tab in _tabs) if (!before.Contains(tab)) added.Add(tab);
            List<ClosedTabInfo> records = _closedTabHistory.GetRecordedItems();
            records.RemoveAll(previousRecords.Contains);
            if (_pendingCloseRollback == null)
            {
                _pendingCloseReservedTabCount = 0;
                _pendingCloseRestoredHistory = new HashSet<ClosedTabInfo>();
                _pendingCloseHistory = previousHistory;
                _pendingClosePaths = before.ConvertAll(tab => tab.Path).ToArray();
                _pendingCloseActivePath = previousActive.Path;
                _pendingCloseActiveIndex = before.IndexOf(previousActive);
            }
            // Reserve the net space needed by every pending close, including a temporary Home tab.
            _pendingCloseReservedTabCount += removed.Count - added.Count;
            HashSet<ClosedTabInfo> restoredHistory = _pendingCloseRestoredHistory;
            Action previousRollback = _pendingCloseRollback;
            _pendingCloseRollback = delegate
            {
                foreach (TabItemViewModel tab in added) _tabs.Remove(tab);
                foreach (TabItemViewModel tab in removed)
                    if (!_tabs.Contains(tab)) _tabs.Insert(Math.Min(before.IndexOf(tab), _tabs.Count), tab);
                _closedTabHistory.RollbackClose(previousHistory, records, restoredHistory);
                if (previousRollback != null) previousRollback();
                OnPropertyChanged("HasClosedTabs");
                UpdateTabTitles();
            };
        }
        internal void CancelPendingNavigation()
        {
            TabItemViewModel rollbackTab;
            int rollbackIndex;
            _navigationTracker.CancelNavigation(_activeTab, out rollbackTab, out rollbackIndex);

            int existingIndex = GetTabIndex(rollbackTab);
            if (existingIndex >= 0)
            {
                SetActiveTabOnly(rollbackTab);
                return;
            }

            if (rollbackIndex >= 0 && rollbackIndex < _tabs.Count)
            {
                SetActiveTabOnly(_tabs[rollbackIndex]);
            }
        }

        private string _importSourcePath;
        private long _importSelectionVersion = -1;
        private IntPtr _importHost;

        internal bool ShouldKeepImportedSelection(string currentPath)
        {
            // Only the import's selection may suppress synchronization. Later selections
            // and host changes must retain their normal timeout/rollback behavior.
            if (_importSelectionVersion != _selectionVersion || _importHost != _explorerHwnd ||
                _activeTab == null) return false;
            if (!string.IsNullOrEmpty(currentPath) && PathEquals(currentPath, _activeTab.Path))
            {
                _importSelectionVersion = -1;
                return false;
            }
            // A failed initial read is not evidence that the imported entry can be replaced.
            // Establish the first observed source, then resume normal tracking on a change.
            if (string.IsNullOrEmpty(_importSourcePath)) _importSourcePath = currentPath;
            if (string.IsNullOrEmpty(currentPath) || PathEquals(currentPath, _importSourcePath))
            {
                if (_navigationTracker.NavigatingToPath != null &&
                    (DateTime.UtcNow - _navigationTracker.NavigateStartTime).TotalSeconds > 5)
                    ClearPendingNavigationTracking();
                return true;
            }
            _importSelectionVersion = -1;
            return false;
        }

        internal async Task<bool> ImportTabFileAsync(Task<TabListFile> read, Func<string, Task<bool>> preparePath,
            Action completePendingReveal, Action limitExceeded = null)
        {
            long version = ++_importFileVersion;
            TabListFile list;
            try { list = await read; }
            catch (Exception) when (_isDisposed || version != _importFileVersion) { return false; }
            if (_isDisposed || version != _importFileVersion) return false;
            return await ImportTabsAsync(list, preparePath, completePendingReveal, limitExceeded);
        }

        internal async Task<bool> ImportTabsAsync(TabListFile list, Func<string, Task<bool>> preparePath, Action completePendingReveal, Action limitExceeded = null)
        {
            if (list == null) throw new ArgumentNullException(nameof(list));
            if (!TryBeginExternalTabOperation()) return false;
            try
            {
                if (list.TotalPathCount > MaxTabCount) limitExceeded?.Invoke();
                string sourcePath = await _explorerService.ReadPathAsync(_explorerHwnd);
                if (_isDisposed) return false;
                InvalidateSelection();
                ClearPendingNavigationTracking();
                ClearCancelledNavigationTracking();
                _importSourcePath = sourcePath;
                _tabs.Clear();
                _activeTab = null;
                _activeTabIndex = -1;
                int count = Math.Min(list.Paths.Length, MaxTabCount);
                for (int i = 0; i < count; i++)
                {
                    string path = list.Paths[i];
                    _tabs.Add(new TabItemViewModel(path, _explorerService.GetFolderName(path), _explorerService));
                }
                SetActiveTabOnly(_tabs[list.ActiveIndex < count ? list.ActiveIndex : 0]);
                UpdateTabTitles();
            }
            finally { EndExternalTabOperation(); }

            TabItemViewModel selected = _activeTab;
            await RunPreparedTabOperationAsync(selected.Path,
                async () =>
                {
                    IntPtr selectionHost = _explorerHwnd;
                    string selectionPath = selected.Path;
                    Task selection = SelectTabCoreAsync(selected, true);
                    long version = SynchronizationVersion;
                    try { await selection; }
                    catch
                    {
                        // The list is already replaced. Preserve it even when reading the
                        // Explorer path fails, but never guard a newer selection or host.
                        if (!_isDisposed && SynchronizationVersion == version &&
                            _explorerHwnd == selectionHost && _activeTab == selected &&
                            _tabs.Contains(selected) && PathEquals(selected.Path, selectionPath))
                        {
                            _importSelectionVersion = _selectionVersion;
                            _importHost = selectionHost;
                        }
                        throw;
                    }
                },
                () => _tabs.Contains(selected), preparePath, completePendingReveal, true);
            if (!_isDisposed && _tabs.Contains(selected) && LastNavigationFailed) SetActiveTabOnly(selected);
            if (!_isDisposed && _activeTab == selected)
            {
                _importSelectionVersion = _selectionVersion;
                _importHost = _explorerHwnd;
            }
            return true;
        }

        public void RestoreTabs(string[] paths)
        {
            RestoreTabs(paths, null, null);
        }

        public void RestoreTabs(string[] paths, string activePath)
        {
            RestoreTabs(paths, activePath, null);
        }

        public void RestoreTabs(string[] paths, string activePath, int? activeIndex)
        {
            RestoreTabs(paths, activePath, activeIndex, false);
        }

        internal void RestoreTabs(string[] paths, string activePath, int? activeIndex, bool deferControlPanelNavigation, bool deferNavigation = false)
        {
            if (paths == null || paths.Length == 0) return;

            string initialPath = null;
            if (_tabs.Count > 0)
            {
                initialPath = NormalizeTabPath(_tabs[0].Path);
            }

            _persistedRestoreSourcePath = initialPath;
            TabItemViewModel activeTab = null;
            bool isFirstValidTab = true;
            for (int i = 0; i < paths.Length; i++)
            {
                if (!isFirstValidTab && !CanAddTab) break;
                string p = NormalizeTabPath(paths[i]);
                if (string.IsNullOrEmpty(p)) continue;
                if (!IsPersistedTabPathRestorable(p)) continue;

                if (isFirstValidTab)
                {
                    _tabs.Clear();
                    _activeTab = null;
                    _activeTabIndex = -1;
                    isFirstValidTab = false;
                }

                string title = _explorerService.GetFolderName(p);
                TabItemViewModel newTab = new TabItemViewModel(p, title, _explorerService);
                _tabs.Add(newTab);
                if (i == activeIndex && (string.IsNullOrEmpty(activePath) || PathEquals(p, activePath)))
                    activeTab = newTab;
            }

            if (!isFirstValidTab)
            {
                if (activeTab == null && !string.IsNullOrEmpty(activePath))
                {
                    activeTab = FindTabByPath(activePath);
                }

                if (activeTab != null)
                {
                    SelectRestoredTab(activeTab, deferControlPanelNavigation, deferNavigation);
                }
                else if (!string.IsNullOrEmpty(initialPath))
                {
                    TabItemViewModel targetTab = FindTabByPath(initialPath);
                    if (targetTab != null)
                    {
                        SelectRestoredTab(targetTab, deferControlPanelNavigation, deferNavigation);
                    }
                    else if (_tabs.Count > 0)
                    {
                        SelectRestoredTab(_tabs[0], deferControlPanelNavigation, deferNavigation);
                    }
                }
                else if (_tabs.Count > 0)
                {
                    SelectRestoredTab(_tabs[0], deferControlPanelNavigation, deferNavigation);
                }
            }
            UpdateTabTitles();
        }

        private void SelectRestoredTab(TabItemViewModel tab, bool deferControlPanelNavigation, bool deferNavigation)
        {
            bool restoreAtLimit = deferNavigation && !CanAddTab &&
                FindDesktopLaunchTab(_persistedRestoreSourcePath) == null;
            if (deferNavigation && !restoreAtLimit)
            {
                // A different saved location is not the current Explorer location and
                // must not become the rollback source if the explicit launch fails.
                if (DesktopLaunchPathEquals(tab.Path, _persistedRestoreSourcePath))
                    SetActiveTabOnly(tab);
                return;
            }
            if (restoreAtLimit)
            {
                // There is no room for the launch path. Keep the saved selection even
                // if navigation fails, using the same source protection as import.
                SetActiveTabOnly(tab);
                _importSourcePath = _persistedRestoreSourcePath;
                _importSelectionVersion = _selectionVersion;
                _importHost = _explorerHwnd;
            }
            if (deferControlPanelNavigation && _explorerService.IsControlPanelPath(tab.Path))
            {
                // The interaction service prepares the Control Panel host before navigation.
                IsRestoringControlPanelHost = true;
                ClearPendingNavigationTracking();
                if (!restoreAtLimit) SetActiveTabOnly(tab);
                return;
            }

            SelectTab(tab);
            if (restoreAtLimit) _importSelectionVersion = _selectionVersion;
        }

        private bool IsPersistedTabPathRestorable(string path)
        {
            return TabRestorationHelper.IsPersistedTabPathRestorable(path, _explorerService, NormalizeTabPath);
        }

        private string NormalizeTabPath(string path)
        {
            return _explorerService.NormalizeKnownPath(path);
        }

        internal async Task CloseTabsAsync(int startIndex, int count,
            Func<string, Task<bool>> preparePath, Action completePendingReveal, Func<bool> canClose = null)
        {
            if (canClose != null && !canClose()) return;
            if (_isDisposed || IsTabOperationPending || startIndex < 0 || count <= 0 || startIndex > _tabs.Count - count) return;
            _isClosingTabs = true;
            bool preparingHost = false;
            try
            {
                int activeIndex = GetTabIndex(_activeTab);
                bool changesSelection = _activeTab == null ||
                    (activeIndex >= startIndex && activeIndex < startIndex + count);
                if (changesSelection)
                {
                    // Prepare before removing the active tab: host detection needs its old path.
                    string targetPath = GetCloseSelectionPath(startIndex, count);
                    List<TabItemViewModel> originalTabs = new List<TabItemViewModel>(_tabs);
                    TabItemViewModel originalActiveTab = _activeTab;
                    long selectionVersion = _selectionVersion;
                    _canApplyPreparedTabOperation = () => !_isDisposed && _selectionVersion == selectionVersion &&
                        (canClose == null || canClose()) &&
                        _activeTab == originalActiveTab && _tabs.Count == originalTabs.Count &&
                        System.Linq.Enumerable.SequenceEqual(_tabs, originalTabs) &&
                        PathEquals(targetPath, GetCloseSelectionPath(startIndex, count));
                    IntPtr probeHost = ExplorerHwnd;
                    if (!await TryCheckPathAvailabilityAsync(targetPath)) return;
                    if (!IsPreparedTabOperationCurrent() || ExplorerHwnd != probeHost) return;
                    if (preparePath != null)
                    {
                        preparingHost = true;
                        if (!await preparePath(targetPath)) return;
                    }

                    // An asynchronous host launch must not close tabs changed in the meantime.
                    if (!IsPreparedTabOperationCurrent()) return;
                }

                if (_isDisposed || (changesSelection &&
                    !_explorerService.IsTabPathCurrentlyAvailable(GetCloseSelectionPath(startIndex, count)))) return;
                if (canClose != null && !canClose()) return;
                if (count == 1) await CloseTabCoreAsync(_tabs[startIndex], canClose);
                else await CloseTabRangeAsync(startIndex, count);
            }
            finally
            {
                try
                {
                    if (preparingHost && completePendingReveal != null) completePendingReveal();
                }
                finally
                {
                    _canApplyPreparedTabOperation = null;
                    _isClosingTabs = false;
                }
            }
        }

        private string GetCloseSelectionPath(int startIndex, int count)
        {
            string path = count == _tabs.Count ? null :
                (startIndex + count < _tabs.Count ? _tabs[startIndex + count].Path : _tabs[startIndex - 1].Path);
            return string.IsNullOrEmpty(path) ? _explorerService.GetResolvedHomeFolderPath() : path;
        }

        private Task<bool> CheckPathAvailabilityAsync(string path, System.Threading.CancellationToken cancellationToken = default(System.Threading.CancellationToken))
        {
            string probePath = string.IsNullOrEmpty(path) ? _explorerService.GetResolvedHomeFolderPath() : path;
            return ComThreadService.Instance.InvokeAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                ExplorerManager manager = _explorerService as ExplorerManager;
                if (manager != null && manager.UsesShellWorker)
                    return manager.GetPathAvailability(new string[] { probePath }, cancellationToken)[probePath];
                return _explorerService.IsTabPathCurrentlyAvailable(probePath);
            }, cancellationToken);
        }

        private async Task<bool> TryCheckPathAvailabilityAsync(string path)
        {
            try { return await CheckPathAvailabilityAsync(path); }
            catch (Exception ex)
            {
                AppLogger.LogError("TabBarViewModel", "Path availability check failed.", ex);
                return false;
            }
        }

        internal async Task SelectTabAsync(TabItemViewModel tab, Func<string, Task<bool>> preparePath, Action completePendingReveal)
        {
            if (_isDisposed || tab == null || !_tabs.Contains(tab) ||
                (IsTabOperationPending && _availabilityCheckCompletion == null)) return;
            long clickVersion = ++_tabClickVersion;
            if (_availabilityCheckCancellation != null) _availabilityCheckCancellation.Cancel();
            List<TabItemViewModel> previewTabs = new List<TabItemViewModel>(_tabs);
            foreach (TabItemViewModel item in previewTabs) item.SetSelectionPreview(item == tab);
            try
            {
                await SelectClickedTabAsync(tab, preparePath, completePendingReveal, clickVersion);
            }
            finally
            {
                // An older click must not clear the latest click's preview.
                if (clickVersion == _tabClickVersion)
                    foreach (TabItemViewModel item in previewTabs) item.SetSelectionPreview(null);
            }
        }

        private async Task SelectClickedTabAsync(TabItemViewModel tab, Func<string, Task<bool>> preparePath,
            Action completePendingReveal, long clickVersion)
        {
            string path = tab.Path;
            long pathVersion = tab.PathChangeVersion;
            long selectionVersion = _selectionVersion;
            IntPtr host = ExplorerHwnd;
            Func<bool> isCurrent = () => !_isDisposed && _selectionVersion == selectionVersion &&
                clickVersion == _tabClickVersion && ExplorerHwnd == host &&
                _tabs.Contains(tab) && tab.PathChangeVersion == pathVersion;
            // Cancel the previous probe wait, then let its owner release the operation state.
            // Only the latest click may start another probe or apply its result.
            if (_availabilityCheckCompletion != null) await _availabilityCheckCompletion.Task;
            if (!isCurrent() || IsTabOperationPending) return;
            TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _availabilityCheckCompletion = completion;
            System.Threading.CancellationTokenSource cancellation = new System.Threading.CancellationTokenSource();
            _availabilityCheckCancellation = cancellation;
            bool available;
            _isPreparingTabOperation = true;
            try
            {
                available = await CheckPathAvailabilityAsync(path, cancellation.Token);
                if (!isCurrent()) return;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                AppLogger.LogError("TabBarViewModel", "Selected tab availability check failed.", ex);
                return;
            }
            finally
            {
                _isPreparingTabOperation = false;
                _availabilityCheckCompletion = null;
                _availabilityCheckCancellation = null;
                cancellation.Dispose();
                completion.TrySetResult(true);
            }

            if (!available)
            {
                // Host preparation and navigation can also yield after the probe completes.
                await CloseTabsAsync(GetTabIndex(tab), 1, preparePath, completePendingReveal,
                    () => !_isDisposed && clickVersion == _tabClickVersion &&
                        _tabs.Contains(tab) && tab.PathChangeVersion == pathVersion);
                return;
            }
            bool fromControlPanel = _activeTab != null && _explorerService.IsControlPanelPath(_activeTab.Path);
            await RunPreparedTabOperationAsync(path, async () =>
            {
                await SelectTabCoreAsync(tab);
                if (completePendingReveal != null && fromControlPanel && ExplorerHwnd != host &&
                    !LastNavigationFailed && !_explorerService.IsControlPanelPath(path))
                {
                    await WaitForFolderBeforeRevealAsync(tab, path);
                }
            }, () => _tabs.Contains(tab) && tab.PathChangeVersion == pathVersion, preparePath, completePendingReveal, true);
        }

        private async Task WaitForFolderBeforeRevealAsync(TabItemViewModel tab, string path)
        {
            IntPtr host = ExplorerHwnd;
            long version = _selectionVersion;
            // Navigate can return while the parked Explorer is still displaying its old folder.
            // Keep slow or unavailable folders on the existing navigation timeout/rollback path.
            System.Diagnostics.Stopwatch timer = System.Diagnostics.Stopwatch.StartNew();
            Task deadline = Task.Delay(750);
            while (!_isDisposed && ExplorerHwnd == host && _selectionVersion == version && _activeTab == tab &&
                _navigationTracker.NavigatingToPath != null && !deadline.IsCompleted)
            {
                try
                {
                    Task<string> read = _explorerService.ReadPathAsync(host);
                    if (await Task.WhenAny(read, deadline) != read)
                    {
                        _ = read.ContinueWith(failed => AppLogger.LogError("TabBarViewModel",
                            "Folder check failed after reveal.", failed.Exception), System.Threading.CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                        break;
                    }
                    if (PathEquals(await read, path))
                    {
                        AppLogger.LogInfo("FolderReveal", "matched hwnd=" + host + " elapsedMs=" + timer.ElapsedMilliseconds);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.LogError("TabBarViewModel", "Could not check the folder before revealing Explorer.", ex);
                    return;
                }
                await Task.WhenAny(Task.Delay(40), deadline);
            }
            AppLogger.LogInfo("FolderReveal", string.Format(
                "wait ended hwnd={0} elapsedMs={1} pending={2} selectionCurrent={3}",
                host, timer.ElapsedMilliseconds, _navigationTracker.NavigatingToPath != null,
                !_isDisposed && ExplorerHwnd == host && _selectionVersion == version && _activeTab == tab));
        }

        internal Task InsertTabWithPathAsync(string path, int index, Func<string, Task<bool>> preparePath, Action completePendingReveal)
        {
            return RunPreparedTabOperationAsync(path, async () => { await InsertTabCoreAsync(path, index, true); },
                () => CanAddTab, preparePath, completePendingReveal);
        }

        internal Task DuplicateTabAsync(TabItemViewModel tab, Func<string, Task<bool>> preparePath, Action completePendingReveal)
        {
            string path = tab != null ? tab.Path : null;
            return RunPreparedTabOperationAsync(path, () => DuplicateTabCoreAsync(tab),
                () => CanAddTab && tab != null && _tabs.Contains(tab) && PathEquals(tab.Path, path), preparePath, completePendingReveal);
        }

        private async Task RunPreparedTabOperationAsync(string path, Func<Task> action, Func<bool> isCurrent,
            Func<string, Task<bool>> preparePath, Action completePendingReveal, bool availabilityChecked = false)
        {
            if (_isDisposed || IsTabOperationPending || !isCurrent()) return;
            path = string.IsNullOrEmpty(path) ? _explorerService.GetResolvedHomeFolderPath() : path;
            long selectionVersion = _selectionVersion;
            _canApplyPreparedTabOperation = () => !_isDisposed && _selectionVersion == selectionVersion && isCurrent();
            _isPreparingTabOperation = true;
            bool preparingHost = false;
            IntPtr probeHost = ExplorerHwnd;
            try
            {
                if (!availabilityChecked)
                {
                    if (!await TryCheckPathAvailabilityAsync(path)) return;
                    if (!IsPreparedTabOperationCurrent() || ExplorerHwnd != probeHost) return;
                }
                if (preparePath != null)
                {
                    preparingHost = true;
                    if (!await preparePath(path)) return;
                }
                if (_isDisposed || _selectionVersion != selectionVersion || !isCurrent()) return;
                await action();
            }
            finally
            {
                try
                {
                    if (preparingHost && completePendingReveal != null) completePendingReveal();
                }
                finally
                {
                    _canApplyPreparedTabOperation = null;
                    _isPreparingTabOperation = false;
                }
            }
        }

        internal async Task<bool> CanCloseTabAsync(TabItemViewModel tab)
        {
            int index = GetTabIndex(tab);
            if (_isDisposed || IsTabOperationPending || index < 0) return false;
            if (tab != _activeTab && _activeTab != null) return true;
            string destination = GetCloseSelectionPath(index, 1);
            List<TabItemViewModel> originalTabs = new List<TabItemViewModel>(_tabs);
            long version = _selectionVersion;
            IntPtr host = ExplorerHwnd;
            _isPreparingTabOperation = true;
            try
            {
                return await TryCheckPathAvailabilityAsync(destination) &&
                    !_isDisposed && version == _selectionVersion && host == ExplorerHwnd &&
                    System.Linq.Enumerable.SequenceEqual(_tabs, originalTabs) &&
                    PathEquals(destination, GetCloseSelectionPath(index, 1));
            }
            finally { _isPreparingTabOperation = false; }
        }

        internal bool CanCloseTab(TabItemViewModel tab)
        {
            int index = GetTabIndex(tab);
            return !_isDisposed && index >= 0 &&
                ((tab != _activeTab && _activeTab != null) ||
                 _explorerService.IsTabPathCurrentlyAvailable(GetCloseSelectionPath(index, 1)));
        }

        private async Task<bool> PrepareCloseSelectionAsync(int startIndex, int count)
        {
            int activeIndex = GetTabIndex(_activeTab);
            if (_activeTab != null && (activeIndex < startIndex || activeIndex >= startIndex + count)) return true;
            TabItemViewModel target;
            bool temporary = count == _tabs.Count;
            if (temporary)
            {
                string path = _explorerService.GetResolvedHomeFolderPath();
                target = new TabItemViewModel(path, _explorerService.GetFolderName(path), _explorerService);
                _tabs.Add(target);
            }
            else target = _tabs[startIndex + count < _tabs.Count ? startIndex + count : startIndex - 1];
            bool selected = false;
            try
            {
                await SelectTabCoreAsync(target);
                selected = !LastNavigationFailed && _activeTab == target && _tabs.Contains(target) && !_isDisposed;
                return selected;
            }
            finally
            {
                if (temporary && !selected) _tabs.Remove(target);
            }
        }

        public void CloseTab(TabItemViewModel tab)
        {
            ObserveSelection(CloseTabCoreAsync(tab));
        }

        private async Task CloseTabCoreAsync(TabItemViewModel tab, Func<bool> canClose = null)
        {
            if (!CanCloseTab(tab)) return;
            int index = -1;
            for (int i = 0; i < _tabs.Count; i++)
            {
                if (_tabs[i] == tab) { index = i; break; }
            }
            if (index < 0) return;


            List<TabItemViewModel> beforeClose = new List<TabItemViewModel>(_tabs);
            List<ClosedTabInfo> beforeRecords = _closedTabHistory.GetRecordedItems();
            List<List<ClosedTabInfo>> beforeHistory = _closedTabHistory.GetBatches();
            TabItemViewModel beforeActive = _activeTab;
            if (!await PrepareCloseSelectionAsync(index, 1) || !_tabs.Contains(tab) ||
                (canClose != null && !canClose())) return;
            index = GetTabIndex(tab);
            RecordClosedTab(tab.Path, index);

            bool wasActiveTab = (tab == _activeTab);
            if (wasActiveTab)
            {
                ActiveTab = null;
                ActiveTabIndex = -1;
            }

            _tabs.RemoveAt(index);

            if (_tabs.Count == 0)
            {
                string defaultPath = _explorerService.GetResolvedHomeFolderPath();
                string title = _explorerService.GetFolderName(defaultPath);
                TabItemViewModel newTab = new TabItemViewModel(defaultPath, title, _explorerService);
                _tabs.Add(newTab);
                _activeTab = null;
                _activeTabIndex = -1;
                await SelectTabCoreAsync(newTab);
                UpdateTabTitles();
                return;
            }

            if (wasActiveTab || _activeTab == null)
            {
                if (index >= _tabs.Count) index = _tabs.Count - 1;
                await SelectTabCoreAsync(_tabs[index]);
            }
            else
            {
                if (index < _activeTabIndex)
                {
                    ActiveTabIndex = _activeTabIndex - 1;
                }
            }
            RegisterCloseRollback(beforeClose, beforeRecords, beforeActive, beforeHistory);
            UpdateTabTitles();
        }

        internal void CompleteLastTabClose()
        {
            ClearPendingNavigationTracking();
            RecordClosedTab(_tabs[0].Path, 0);
            ActiveTab = null;
            ActiveTabIndex = -1;
            _tabs.Clear();
        }

        private void RecordClosedTab(string path, int position)
        {
            if (_closedTabHistory.Record(path, position))
            {
                OnPropertyChanged("HasClosedTabs");
            }
        }

        public void ReopenClosedTab()
        {
            if (System.Threading.SynchronizationContext.Current != null)
                throw new InvalidOperationException("Use ReopenClosedTabAsync on a synchronization-context thread.");
            ReopenClosedTabAsync().GetAwaiter().GetResult();
        }

        public Task ReopenClosedTabAsync()
        {
            return ReopenClosedTabAsync(null, null);
        }

        internal async Task ReopenClosedTabAsync(Func<string, Task<bool>> preparePath, Action<Action> withPendingReveal, ClosedTabInfo selectedItem = null)
        {
            if (_isDisposed || IsTabOperationPending) return;
            _isReopeningClosedTabs = true;
            try
            {
                if (selectedItem != null && !_closedTabHistory.Contains(selectedItem)) return;
                List<ClosedTabInfo> batch = selectedItem == null ? _closedTabHistory.PeekLastBatch() : new List<ClosedTabInfo> { selectedItem };
                if (batch == null) return;

                for (int i = batch.Count - 1; i >= 0; i--)
                {
                    if (!CanAddTab) return;
                    ClosedTabInfo info = batch[i];
                    long selectionVersion = _selectionVersion;
                    IntPtr probeHost = ExplorerHwnd;
                    _canApplyPreparedTabOperation = () => !_isDisposed && _selectionVersion == selectionVersion;
                    bool preparing = false;
                    bool revealHandled = false;
                    try
                    {
                        // A closed tab's negative cache can outlive the missing folder.
                        // Refresh before restoration, without scanning inactive tabs.
                        try
                        {
                            if (!await CheckPathAvailabilityAsync(info.Path)) return;
                        }
                        catch (Exception ex)
                        {
                            AppLogger.LogError("TabBarViewModel", "Reopened tab availability check failed.", ex);
                            return;
                        }
                        if (!IsPreparedTabOperationCurrent() || ExplorerHwnd != probeHost) return;
                        if (preparePath != null)
                        {
                            preparing = true;
                            if (!await preparePath(info.Path)) return;
                        }
                        if (!IsPreparedTabOperationCurrent()) return;
                        bool restored = await InsertTabCoreAsync(info.Path, selectedItem == null ? info.Position : _tabs.Count, true, true);
                        Action insert = delegate { };
                        if (withPendingReveal != null)
                        {
                            revealHandled = true;
                            withPendingReveal(insert);
                        }
                        else insert();
                        if (!restored) return;
                        _closedTabHistory.RemoveRestoredItem(info);
                        if (_pendingCloseRollback != null) _pendingCloseRestoredHistory.Add(info);
                        OnPropertyChanged("HasClosedTabs");
                    }
                    finally
                    {
                        try
                        {
                            if (preparing && !revealHandled && withPendingReveal != null)
                                withPendingReveal(delegate { });
                        }
                        finally { _canApplyPreparedTabOperation = null; }
                    }
                }
            }
            finally
            {
                _isReopeningClosedTabs = false;
            }
        }

        public void CloseTabsToRight(TabItemViewModel tab)
        {
            if (tab == null) return;
            int index = GetTabIndex(tab);
            if (index < 0) return;

            ObserveSelection(CloseTabRangeAsync(index + 1, _tabs.Count - index - 1));
        }

        public void CloseTabsToLeft(TabItemViewModel tab)
        {
            if (tab == null) return;
            int index = GetTabIndex(tab);
            if (index <= 0) return;

            ObserveSelection(CloseTabRangeAsync(0, index));
        }

        private async Task CloseTabRangeAsync(int startIndex, int count)
        {
            if (count <= 0) return;
            bool removesActiveTab = _activeTabIndex >= startIndex && _activeTabIndex < startIndex + count;
            if ((removesActiveTab || _activeTab == null) &&
                !_explorerService.IsTabPathCurrentlyAvailable(GetCloseSelectionPath(startIndex, count))) return;
            List<TabItemViewModel> beforeClose = new List<TabItemViewModel>(_tabs);
            List<ClosedTabInfo> beforeRecords = _closedTabHistory.GetRecordedItems();
            List<List<ClosedTabInfo>> beforeHistory = _closedTabHistory.GetBatches();
            TabItemViewModel beforeActive = _activeTab;
            if (!await PrepareCloseSelectionAsync(startIndex, count)) return;
            bool unchanged = System.Linq.Enumerable.SequenceEqual(beforeClose, _tabs);
            bool addedHome = count == beforeClose.Count && _tabs.Count == beforeClose.Count + 1 &&
                System.Linq.Enumerable.SequenceEqual(beforeClose, System.Linq.Enumerable.Take(_tabs, beforeClose.Count));
            if (!unchanged && !addedHome) return;
            StartHistoryBatch();
            try
            {
                for (int i = 0; i < count; i++)
                {
                    RecordClosedTab(_tabs[startIndex].Path, startIndex);
                    _tabs.RemoveAt(startIndex);
                }
                ActiveTabIndex = GetTabIndex(_activeTab);
                UpdateTabTitles();
            }
            finally
            {
                EndHistoryBatch();
                RegisterCloseRollback(beforeClose, beforeRecords, beforeActive, beforeHistory);
            }
        }

        public void SelectTab(TabItemViewModel tab)
        {
            ObserveSelection(SelectTabCoreAsync(tab));
        }

        private void ObserveSelection(Task operation)
        {
            _ = ObserveSelectionAsync(operation);
        }

        private async Task ObserveSelectionAsync(Task operation)
        {
            try { await operation; }
            catch (Exception ex) { AppLogger.LogError("TabBarViewModel", "Tab operation failed.", ex); }
        }

        internal async Task SelectTabCoreAsync(TabItemViewModel tab, bool skipAvailabilityCheck = false)
        {
            _selectionsInFlight++;
            try { await SelectTabImplementationAsync(tab, skipAvailabilityCheck); }
            catch
            {
                LastNavigationFailed = true;
                NavigationFailureVersion++;
                throw;
            }
            finally { _selectionsInFlight--; }
        }

        private async Task SelectTabImplementationAsync(TabItemViewModel tab, bool skipAvailabilityCheck)
        {
            LastNavigationFailed = true;
            if (_isDisposed || tab == null || GetTabIndex(tab) < 0) return;
            InvalidateSelection();

            IsRestoringControlPanelHost = false;

            bool shouldUpdateTitles = false;
            Action restorePendingNavigation = _navigationTracker.CapturePendingNavigation();
            TabItemViewModel previousActiveTab = _activeTab;
            int previousActiveTabIndex = _activeTabIndex;

            string path = tab.Path;
            if (string.IsNullOrEmpty(path))
            {
                path = _explorerService.GetResolvedHomeFolderPath();
                tab.Path = path;
                tab.BaseTitle = _explorerService.GetFolderName(path);
                tab.Title = tab.BaseTitle;
                shouldUpdateTitles = true;
            }

            if (!skipAvailabilityCheck && !_explorerService.IsTabPathCurrentlyAvailable(path))
            {
                return;
            }

            LastNavigationFailed = false;
            if (_navigationTracker.NavigatingToPath != null && _navigationTracker.NavigatingToPath.Equals(path, StringComparison.OrdinalIgnoreCase))
            {
                // The navigation can be shared by duplicate tabs, but their selection cannot.
                if (tab != _activeTab) SetActiveTabOnly(tab);
                if (shouldUpdateTitles)
                {
                    UpdateTabTitles();
                }
                return;
            }

            long readVersion = _selectionVersion;
            IntPtr selectionHost = _explorerHwnd;
            string currentPath;
            if (!_navigationTracker.TryGetRecentCachedExplorerPath(DateTime.UtcNow, out currentPath))
                currentPath = await _explorerService.ReadPathAsync(selectionHost);
            if (_isDisposed || _selectionVersion != readVersion || _explorerHwnd != selectionHost ||
                !_tabs.Contains(tab) || !PathEquals(tab.Path, path)) return;
            if (_navigationTracker.NavigatingToPath != null && PathEquals(_navigationTracker.NavigatingToPath, currentPath))
            {
                ClearPendingNavigationTracking();
                restorePendingNavigation = null;
            }
            // Keep late-arrival evidence until selection or synchronization consumes it.
            TabItemViewModel confirmedSource = FindTabByPath(currentPath);
            if (confirmedSource == null && _navigationTracker.NavigationSourceTab != null &&
                PathEquals(_navigationTracker.NavigationSourceTab.Path, currentPath))
                confirmedSource = _navigationTracker.NavigationSourceTab;
            AppLogger.LogDiagnostic(
                "TabBarViewModel",
                string.Format(
                    "SelectTab explorer={0} currentPath={1} targetPath={2} activeBefore={3}",
                    _explorerHwnd,
                    currentPath ?? string.Empty,
                    path ?? string.Empty,
                    previousActiveTab != null ? previousActiveTab.Path ?? string.Empty : string.Empty));
            TabItemViewModel failureSource = restorePendingNavigation == null
                ? confirmedSource ?? previousActiveTab : previousActiveTab;
            AcceptanceTestHooks.Trace("click-read", this, currentPath);
            if (PathEquals(currentPath, path))
            {
                IsHostLocationUnconfirmed = false;
                _navigationTracker.ForgetCancelled(currentPath, PathEquals);
                _navigationTracker.RememberPendingAsCancelled();
                if (tab != _activeTab)
                {
                    SetActiveTabOnly(tab);
                }
                if (_navigationTracker.PendingSelectedItems != null)
                {
                    long itemsVersion = _selectionVersion;
                    await _explorerService.RestoreItemsAsync(selectionHost, _navigationTracker.PendingSelectedItems);
                    if (_isDisposed || _selectionVersion != itemsVersion || _explorerHwnd != selectionHost || _activeTab != tab) return;
                }
                ClearPendingNavigationTracking();
                AcceptanceTestHooks.Trace("click-arrival-confirmed", this, currentPath);
                if (shouldUpdateTitles)
                {
                    UpdateTabTitles();
                }
                return;
            }

            if (tab != _activeTab)
            {
                SetActiveTabOnly(tab);
            }

            long navigationVersion = _selectionVersion;
            bool navigationStarted;
            long hostGeneration = _navigationTracker.HostGeneration;
            try
            {
                navigationStarted = await AcceptanceTestHooks.NavigateAsync(
                    () => _explorerService.NavigatePathAsync(selectionHost, path),
                    () => !_isDisposed && _explorerHwnd == selectionHost && _navigationTracker.HostGeneration == hostGeneration &&
                        _tabs.Contains(tab) && PathEquals(tab.Path, path));
                if (_isDisposed || _selectionVersion != navigationVersion || _explorerHwnd != selectionHost || !_tabs.Contains(tab))
                {
                    if (navigationStarted && !_isDisposed && _explorerHwnd == selectionHost)
                        _navigationTracker.RememberCancelled(path);
                    return;
                }
            }
            catch (Exception ex)
            {
                if (_isDisposed || _selectionVersion != navigationVersion || _explorerHwnd != selectionHost || !_tabs.Contains(tab))
                {
                    if (!_isDisposed && _explorerHwnd == selectionHost) _navigationTracker.RememberCancelled(path);
                    return;
                }
                // A timed-out write may still complete. Track it before rolling back so
                // a late arrival selects its own tab instead of overwriting the source.
                _navigationTracker.StartNavigation(NormalizeTabPath(path),
                    failureSource != tab ? failureSource : null,
                    failureSource != tab ? GetTabIndex(failureSource) : -1);
                CancelPendingNavigation();
                if (restorePendingNavigation != null) restorePendingNavigation();
                LastNavigationFailed = true;
                NavigationFailureVersion++;
                AppLogger.LogError("TabBarViewModel", "Explorer navigation failed; selection was restored.", ex);
                return;
            }

            if (navigationStarted)
            {
                if (_navigationTracker.NavigatingToPath == null)
                {
                    _pendingCloseRollback = null;
                    PendingHostRollback = null;
                }
                _navigationTracker.RememberPendingAsCancelled();
                AppLogger.LogDiagnostic(
                    "TabBarViewModel",
                    string.Format(
                        "SelectTab navigateStarted explorer={0} targetPath={1}",
                        _explorerHwnd,
                        path ?? string.Empty));
                TabItemViewModel source = confirmedSource ?? previousActiveTab;
                _navigationTracker.StartNavigation(
                    NormalizeTabPath(path),
                    source != tab ? source : null,
                    source != null && source != tab ? GetTabIndex(source) : -1
                );
            }
            else
            {
                AppLogger.LogDiagnostic(
                    "TabBarViewModel",
                    string.Format(
                        "SelectTab navigateRejected explorer={0} targetPath={1}",
                        _explorerHwnd,
                        path ?? string.Empty));
                _navigationTracker.ClearPending();
                if (restorePendingNavigation != null) restorePendingNavigation();
                LastNavigationFailed = true;
                NavigationFailureVersion++;

                if (failureSource != null && failureSource != tab)
                {
                    int previousIndex = GetTabIndex(failureSource);
                    if (previousIndex >= 0)
                    {
                        SetActiveTabOnly(failureSource);
                    }
                    else if (previousActiveTabIndex >= 0 && previousActiveTabIndex < _tabs.Count)
                    {
                        SetActiveTabOnly(_tabs[previousActiveTabIndex]);
                    }
                }
            }

            if (shouldUpdateTitles)
            {
                UpdateTabTitles();
            }
        }

        public async Task SyncWithExplorerAsync()
        {
            if (_synchronizer != null)
            {
                await _synchronizer.SyncWithExplorerAsync();
            }
        }

        internal void RememberLocationBeforeExplorerNavigation(string destination)
        {
            if (_activeTab != null && !string.IsNullOrEmpty(_activeTab.Path) &&
                !DesktopLaunchPathEquals(_activeTab.Path, destination))
                RecordClosedTab(_activeTab.Path, GetTabIndex(_activeTab));
        }

        internal bool PathEquals(string path1, string path2)
        {
            string normalizedPath1 = NormalizeTabPath(path1);
            string normalizedPath2 = NormalizeTabPath(path2);
            if (normalizedPath1 == null && normalizedPath2 == null) return true;
            if (normalizedPath1 == null || normalizedPath2 == null) return false;
            if (_explorerService.IsControlPanelRootPath(normalizedPath1) &&
                _explorerService.IsControlPanelRootPath(normalizedPath2)) return true;
            return string.Equals(normalizedPath1.TrimEnd('\\'), normalizedPath2.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }

        internal void UpdateTabTitles()
        {
            TabTitleDisambiguator.UpdateTitles(_tabs, _explorerService);
        }

        private string ShortenTitle(string title, int maxLen)
        {
            return TabTitleDisambiguator.ShortenTitle(title, maxLen);
        }
    }
}
