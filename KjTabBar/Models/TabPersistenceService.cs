using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using KjTabBar.Helpers;
using KjTabBar.ViewModels;

namespace KjTabBar.Models
{
    internal sealed class TabPersistenceService
    {
        private static readonly TimeSpan SaveDebounceInterval = TimeSpan.FromSeconds(2);
        private readonly string _tabsFilePath;
        private string _lastSavedTabs = "";
        private string _lastObservedTabs = "";
        private DateTime _lastObservedTabsChangedUtc = DateTime.MinValue;
        private bool _tabsLoadFailed;
        private Task _pendingSave = Task.CompletedTask;
        private readonly Action<string, IList<string>> _saveLines;

        public TabPersistenceService()
            : this(null)
        {
        }

        internal TabPersistenceService(string tabsFilePath, Action<string, IList<string>> saveLines = null)
        {
            _tabsFilePath = tabsFilePath;
            _saveLines = saveLines ?? ProtectedTextStorage.SaveLines;
        }

        internal void FlushPendingSave()
        {
            _pendingSave.GetAwaiter().GetResult();
        }

        internal Task SaveTabsInBackground(TabBarViewModel viewModel, bool force = false)
        {
            // Coalesce periodic saves while the previous immutable snapshot is being written.
            if (!_pendingSave.IsCompleted) return _pendingSave;
            return SaveTabsCore(viewModel, force, true);
        }

        public bool LoadTabsTo(TabBarViewModel viewModel, bool deferControlPanelNavigation = false, bool deferNavigation = false)
        {
            try
            {
                FlushPendingSave();
                string file = GetTabsFilePathInstance();
                string snapshot = GetSnapshotFilePathInstance();
                if (File.Exists(snapshot) || File.Exists(file))
                {
                    bool hasSnapshot = File.Exists(snapshot);
                    bool isProtectedFile = hasSnapshot || ProtectedTextStorage.IsProtectedFile(file);
                    string[] paths;
                    PersistedActiveTabSelection activeTabSelection;
                    List<List<ClosedTabInfo>> history = new List<List<ClosedTabInfo>>();
                    if (hasSnapshot)
                    {
                        string[] state = ProtectedTextStorage.LoadLines(snapshot);
                        int activeIndex;
                        if (state.Length < 3 || (state[0] != "kjtb-tabs-v1" && state[0] != "kjtb-tabs-v2") || !int.TryParse(state[1], out activeIndex))
                            throw new InvalidDataException("Invalid tab snapshot.");
                        if (state[0] == "kjtb-tabs-v1")
                        {
                            paths = new string[state.Length - 3];
                            Array.Copy(state, 3, paths, 0, paths.Length);
                        }
                        else
                        {
                            int cursor = 3;
                            int pathCount = ReadCount(state, ref cursor);
                            paths = new string[pathCount];
                            Array.Copy(state, cursor, paths, 0, pathCount);
                            cursor += pathCount;
                            int batchCount = ReadCount(state, ref cursor);
                            if (batchCount > ClosedTabHistory.MaxHistoryCount) throw new InvalidDataException("Too many history batches.");
                            for (int batch = 0; batch < batchCount; batch++)
                            {
                                int count = ReadCount(state, ref cursor);
                                List<ClosedTabInfo> items = new List<ClosedTabInfo>();
                                for (int item = 0; item < count; item++)
                                {
                                    int position;
                                    if (cursor + 1 >= state.Length || !int.TryParse(state[cursor++], out position) ||
                                        position < 0 || string.IsNullOrEmpty(state[cursor]))
                                        throw new InvalidDataException("Invalid history item.");
                                    items.Add(new ClosedTabInfo(state[cursor++], position));
                                }
                                history.Add(items);
                            }
                            if (cursor != state.Length) throw new InvalidDataException("Unexpected snapshot content.");
                        }
                        activeTabSelection = new PersistedActiveTabSelection(activeIndex >= 0 ? (int?)activeIndex : null, state[2]);
                    }
                    else
                    {
                        paths = ProtectedTextStorage.LoadLines(file);
                        activeTabSelection = LoadActiveTabSelectionSafe();
                    }
                    _tabsLoadFailed = false;
                    viewModel.RestoreTabs(paths, activeTabSelection.Path, activeTabSelection.Index, deferControlPanelNavigation, deferNavigation);
                    viewModel.RestoreHistory(history);
                    _lastSavedTabs = BuildPersistedStateString(paths, activeTabSelection.Path, activeTabSelection.Index) + HistoryState(history);
                    if (!isProtectedFile && paths.Length > 0)
                    {
                        ProtectedTextStorage.SaveLines(file, paths);
                    }

                    return paths.Length > 0;
                }
            }
            catch (Exception ex)
            {
                _tabsLoadFailed = true;
                AppLogger.LogError("TabPersistenceService", "Failed to load tabs.txt. Automatic tab saving is disabled to avoid overwriting existing data.", ex);
            }

            return false;
        }

        public void SaveTabsIfChanged(TabBarViewModel viewModel, bool force = false)
        {
            FlushPendingSave();
            SaveTabsCore(viewModel, force, false).GetAwaiter().GetResult();
        }

        private Task SaveTabsCore(TabBarViewModel viewModel, bool force, bool background)
        {
            try
            {
                if (viewModel == null || viewModel.Tabs.Count == 0) return Task.CompletedTask;
                // Awaiting Shell acceptance is not a committed selection.
                if (viewModel.IsTabOperationPending && viewModel.PendingClosePaths == null) return Task.CompletedTask;
                if (_tabsLoadFailed)
                {
                    AppLogger.LogInfo("TabPersistenceService", "Skipped saving tabs.txt because the previous load failed.");
                    return Task.CompletedTask;
                }

                string currentTabsString = BuildCurrentTabsString(viewModel);
                DateTime nowUtc = DateTime.UtcNow;
                if (_lastObservedTabs != currentTabsString)
                {
                    _lastObservedTabs = currentTabsString;
                    _lastObservedTabsChangedUtc = nowUtc;
                }

                if (_lastSavedTabs == currentTabsString)
                {
                    return Task.CompletedTask;
                }

                if (!force &&
                    _lastObservedTabsChangedUtc != DateTime.MinValue &&
                    (nowUtc - _lastObservedTabsChangedUtc) < SaveDebounceInterval)
                {
                    return Task.CompletedTask;
                }

                List<string> paths = BuildPersistablePathList(viewModel);
                string activeTabPath = GetPersistableActiveTabPath(viewModel);
                int? activeTabIndex = GetPersistableActiveTabIndex(viewModel);
                List<List<ClosedTabInfo>> history = viewModel.GetPersistableHistory();
                Action write = delegate
                {
                    try
                    {
                        WriteTabFiles(paths, activeTabPath, activeTabIndex, history);
                        _lastSavedTabs = currentTabsString;
                    }
                    catch (Exception ex)
                    {
                        // The snapshot may already be committed even if a legacy mirror failed.
                        _lastSavedTabs = null;
                        AppLogger.LogError("TabPersistenceService", "Failed to save tabs.txt.", ex);
                    }
                };
                if (background) _pendingSave = Task.Run(write);
                else { write(); _pendingSave = Task.CompletedTask; }
                return _pendingSave;
            }
            catch (Exception ex)
            {
                AppLogger.LogError("TabPersistenceService", "Failed to save tabs.txt.", ex);
                return Task.CompletedTask;
            }
        }

        internal void SaveLastTabClosed(TabBarViewModel viewModel)
        {
            FlushPendingSave();
            if (_tabsLoadFailed) throw new InvalidOperationException("Cannot replace the unreadable tab snapshot.");

            ClosedTabHistory history = new ClosedTabHistory();
            history.RestoreBatches(viewModel.GetPersistableHistory());
            history.Record(viewModel.Tabs[0].Path, 0);
            List<List<ClosedTabInfo>> batches = history.GetBatches();
            List<string> paths = new List<string>();
            // If a mirror or the close request fails, force the live tabs to be written again.
            _lastSavedTabs = null;
            WriteTabFiles(paths, null, null, batches);
            _lastSavedTabs = BuildPersistedStateString(paths, null, null) + HistoryState(batches);
        }

        private void WriteTabFiles(List<string> paths, string activeTabPath, int? activeTabIndex, List<List<ClosedTabInfo>> history)
        {
            string file = GetTabsFilePathInstance();
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            List<string> snapshot = new List<string> { "kjtb-tabs-v2", (activeTabIndex ?? -1).ToString(), activeTabPath ?? string.Empty, paths.Count.ToString() };
            snapshot.AddRange(paths);
            snapshot.AddRange(SerializeHistory(history));
            // The snapshot is authoritative. The two legacy files mirror it.
            _saveLines(GetSnapshotFilePathInstance(), snapshot);
            _saveLines(file, paths);
            SaveActiveTabSelection(activeTabIndex, activeTabPath);
        }

        private static int ReadCount(string[] state, ref int cursor)
        {
            int count;
            if (cursor >= state.Length || !int.TryParse(state[cursor++], out count) ||
                count < 0 || count > state.Length - cursor)
                throw new InvalidDataException("Invalid snapshot count.");
            return count;
        }

        private static List<string> SerializeHistory(List<List<ClosedTabInfo>> history)
        {
            List<string> result = new List<string> { history.Count.ToString() };
            foreach (List<ClosedTabInfo> batch in history)
            {
                result.Add(batch.Count.ToString());
                foreach (ClosedTabInfo item in batch)
                {
                    result.Add(item.Position.ToString());
                    result.Add(item.Path);
                }
            }
            return result;
        }

        private static string HistoryState(List<List<ClosedTabInfo>> history)
        {
            return "\n" + string.Join("\n", SerializeHistory(history));
        }

        private static string BuildCurrentTabsString(TabBarViewModel viewModel)
        {
            List<string> paths = BuildPersistablePathList(viewModel);
            return BuildPersistedStateString(paths, GetPersistableActiveTabPath(viewModel), GetPersistableActiveTabIndex(viewModel)) +
                HistoryState(viewModel.GetPersistableHistory());
        }

        private static string BuildPersistedStateString(IList<string> paths, string activeTabPath, int? activeTabIndex)
        {
            StringBuilder sb = new StringBuilder();
            if (paths != null)
            {
                for (int i = 0; i < paths.Count; i++)
                {
                    // Length-prefix each entry in the in-memory comparison key.
                    string path = paths[i] ?? string.Empty;
                    sb.Append(path.Length).Append(':').Append(path);
                }
            }

            sb.Append("activeIndex=");
            sb.Append(activeTabIndex.HasValue ? activeTabIndex.Value.ToString() : string.Empty);
            sb.Append("|");
            sb.Append("active=");
            sb.Append(activeTabPath ?? string.Empty);
            return sb.ToString();
        }

        private static List<string> BuildPersistablePathList(TabBarViewModel viewModel)
        {
            if (viewModel.PendingClosePaths != null) return new List<string>(viewModel.PendingClosePaths);
            List<string> paths = new List<string>();
            for (int i = 0; i < viewModel.Tabs.Count; i++)
            {
                if (IsPathPersistable(viewModel.Tabs[i].Path))
                {
                    paths.Add(viewModel.Tabs[i].Path);
                }
            }
            return paths;
        }

        private static string GetPersistableActiveTabPath(TabBarViewModel viewModel)
        {
            if (viewModel != null && viewModel.PendingClosePaths != null) return viewModel.PendingCloseActivePath;
            if (viewModel == null || viewModel.ActiveTab == null)
            {
                return null;
            }

            return IsPathPersistable(viewModel.ActiveTab.Path) ? viewModel.ActiveTab.Path : null;
        }

        private static int? GetPersistableActiveTabIndex(TabBarViewModel viewModel)
        {
            if (viewModel != null && viewModel.PendingClosePaths != null) return viewModel.PendingCloseActiveIndex;
            if (viewModel == null || viewModel.ActiveTab == null)
            {
                return null;
            }

            if (!IsPathPersistable(viewModel.ActiveTab.Path))
            {
                return null;
            }

            for (int i = 0; i < viewModel.Tabs.Count; i++)
            {
                if (ReferenceEquals(viewModel.Tabs[i], viewModel.ActiveTab))
                {
                    return i;
                }
            }

            return null;
        }

        private static string GetTabsFilePath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KjTabBar", "tabs.txt");
        }

        private string GetTabsFilePathInstance()
        {
            if (!string.IsNullOrEmpty(_tabsFilePath))
            {
                return _tabsFilePath;
            }

            return GetTabsFilePath();
        }

        internal string GetSnapshotFilePathInstance()
        {
            string file = GetTabsFilePathInstance();
            return Path.Combine(Path.GetDirectoryName(file), Path.GetFileNameWithoutExtension(file) + ".snapshot" + Path.GetExtension(file));
        }

        private string GetActiveTabFilePathInstance()
        {
            string tabsFilePath = GetTabsFilePathInstance();
            string directory = Path.GetDirectoryName(tabsFilePath);
            string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(tabsFilePath);
            string extension = Path.GetExtension(tabsFilePath);
            return Path.Combine(directory, fileNameWithoutExtension + ".active" + extension);
        }

        private PersistedActiveTabSelection LoadActiveTabSelectionSafe()
        {
            try
            {
                return LoadActiveTabSelection();
            }
            catch (Exception ex)
            {
                AppLogger.LogError("TabPersistenceService", "Failed to load active tab selection. Tabs will be restored without persisted active selection.", ex);
                return new PersistedActiveTabSelection(null, null);
            }
        }

        private PersistedActiveTabSelection LoadActiveTabSelection()
        {
            string activeTabFilePath = GetActiveTabFilePathInstance();
            if (!File.Exists(activeTabFilePath))
            {
                return new PersistedActiveTabSelection(null, null);
            }

            string[] lines = ProtectedTextStorage.LoadLines(activeTabFilePath);
            if (lines.Length == 0)
            {
                return new PersistedActiveTabSelection(null, null);
            }

            if (lines[0].StartsWith("index=", StringComparison.Ordinal))
            {
                int index;
                int? parsedIndex = int.TryParse(lines[0].Substring("index=".Length), out index) ? (int?)index : null;
                string path = lines.Length > 1 ? lines[1] : null;
                return new PersistedActiveTabSelection(parsedIndex, path);
            }

            return new PersistedActiveTabSelection(null, lines[0]);
        }

        private void SaveActiveTabSelection(int? activeTabIndex, string activeTabPath)
        {
            string activeTabFilePath = GetActiveTabFilePathInstance();
            if (!IsPathPersistable(activeTabPath))
            {
                if (File.Exists(activeTabFilePath))
                {
                    File.Delete(activeTabFilePath);
                }
                return;
            }

            List<string> lines = new List<string>();
            lines.Add("index=" + (activeTabIndex.HasValue ? activeTabIndex.Value.ToString() : string.Empty));
            lines.Add(activeTabPath);
            _saveLines(activeTabFilePath, lines);
        }

        private static bool IsPathPersistable(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }
            return true;
        }

        private sealed class PersistedActiveTabSelection
        {
            public PersistedActiveTabSelection(int? index, string path)
            {
                Index = index;
                Path = path;
            }

            public int? Index { get; private set; }

            public string Path { get; private set; }
        }
    }
}
