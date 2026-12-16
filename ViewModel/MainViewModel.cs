using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using CommandCenter.Model;
using CommandCenter.Services;
using CommandCenter.View;

namespace CommandCenter.ViewModel
{
    public class MainViewModel : ViewModelBase
    {
        private readonly AppSettings _appSettings;
        private readonly SettingsService _settingsService;

        // How often the storage tracker re-checks its current drive on its own, so free space
        // changing from outside the app (someone clearing files on that drive in Explorer, another
        // tool writing to it) eventually shows up without anyone touching Command Center. A single
        // DriveInfo.AvailableFreeSpace read is one cheap OS call, not a directory scan, so this
        // interval is chosen for a steady, unobtrusive tracker rather than to spare the system -
        // it could safely run much more often if tighter feedback is ever wanted.
        private static readonly TimeSpan StorageRecheckInterval = TimeSpan.FromHours(1);

        private readonly DispatcherTimer _storageRecheckTimer;

        private TabInfo? _selectedTab;
        private DiskSpaceStatus? _storageStatus;

        // The ephemeral "Active Clients" tab - both null whenever nothing is currently tracked.
        // Created on the first ClientLaunched from any BuildSectionViewModel, torn back down once
        // ActiveClientsViewModel.TrackingBecameEmpty fires (every tracked client has exited or been
        // closed). Neither of these is ever added to _appSettings.Tabs, so this tab never shows up
        // in Settings and never gets persisted - see EnsureActiveClientsTab/
        // OnActiveClientsTrackingEmpty below, and Model/TabKind.cs's ActiveClients case.
        private ActiveClientsViewModel? _activeClientsViewModel;
        private TabInfo? _activeClientsTabInfo;

        // Guards SelectedTab's setter against reentrancy. Saving from the unsaved-changes prompt
        // (Settings.Save() -> OnSettingsTabsCommitted() -> TabsView.Refresh()) can make WPF push
        // another SelectedItem change back into this same setter before the outer call has
        // finished - that inner call used to see Settings.IsDirty still true (it hadn't been
        // cleared yet) and pop a second prompt on top of the first, which is the reported
        // "saves but won't leave the tab / infinite loop" bug. While this flag is set, the outer
        // call already owns resolving the final selection, so any reentrant call is a no-op.
        private bool _isResolvingTabSwitch;

        // Build path behind the tracker's current reading (startup pick, or whichever section's
        // build/patch/push completed most recently) - the periodic recheck re-checks this same
        // path so it never jumps the tracker to a different drive on its own.
        private string _lastCheckedBuildPath = string.Empty;

        public MainViewModel()
        {
            _settingsService = new SettingsService();
            _appSettings = _settingsService.Load();

            Settings = new SettingsViewModel(_appSettings, _settingsService, OnSettingsTabsCommitted);
            ServerStatus = new ServerStatusViewModel(_appSettings, _settingsService);
            OpTool = new OpToolViewModel();

            // Created before any tab so its dropdown can follow Tabs as it fills (it listens to
            // Tabs.CollectionChanged) - see LauncherViewModel.
            Launcher = new LauncherViewModel(Tabs, _appSettings, _settingsService);
            Launcher.PropertyChanged += Launcher_PropertyChanged;

            foreach (var tabSettings in _appSettings.Tabs.OrderBy(t => t.Order))
            {
                Tabs.Add(CreateTabInfo(tabSettings));
            }

            // What MainWindow's TabControl actually binds to: every tab, sorted by Order and
            // filtered down to the currently-visible ones. Refreshed explicitly after Settings
            // commits a change (OnSettingsTabsCommitted) - order/visibility only ever change as
            // part of a Save, never continuously, so a one-shot Refresh() there is enough; no
            // live-shaping needed.
            TabsView = CollectionViewSource.GetDefaultView(Tabs);
            TabsView.SortDescriptions.Add(new SortDescription(nameof(TabInfo.Order), ListSortDirection.Ascending));
            TabsView.Filter = o => o is TabInfo t && IsInTabStrip(t);

            _selectedTab = Tabs.FirstOrDefault(IsInTabStrip);

            // Startup check so the tracker has a real number before any build ever runs, rather
            // than sitting blank until the first extraction. Uses whichever BuildSection tab
            // (in the user's own tab order) already has a configured build path.
            BuildSectionViewModel? startupSection = Tabs
                .Select(t => t.Content as BuildSectionViewModel)
                .FirstOrDefault(vm => vm != null && vm.HasBuildPath);

            if (startupSection != null)
            {
                _lastCheckedBuildPath = startupSection.CurrentBuildPath;
                StorageStatus = DiskSpaceService.CheckDiskSpace(_lastCheckedBuildPath);
            }

            _storageRecheckTimer = new DispatcherTimer { Interval = StorageRecheckInterval };
            _storageRecheckTimer.Tick += (_, _) => RecheckStorage();
            _storageRecheckTimer.Start();
        }

        // Build tabs (GMS/CMS/Live and every "+ Add Build Tab" tab) never appear in the main tab
        // strip - they're reached through the Launcher/Build Repo dropdowns instead (both list
        // every BuildSection tab regardless of this). Everything else shows if it's visible.
        private static bool IsInTabStrip(TabInfo t) => t.IsVisible && t.Settings.Kind != TabKind.BuildSection;

        public SettingsViewModel Settings { get; }
        public ServerStatusViewModel ServerStatus { get; }
        public OpToolViewModel OpTool { get; }
        public LauncherViewModel Launcher { get; }

        // Every top-level tab - GMS/CMS/Live/Server Status/OpTool/Settings and any extra - regardless of
        // visibility. TabsView (sorted + filtered to IsVisible) is what the TabControl renders.
        public ObservableCollection<TabInfo> Tabs { get; } = new();
        public ICollectionView TabsView { get; }

        public TabInfo? SelectedTab
        {
            get => _selectedTab;
            set
            {
                if (ReferenceEquals(_selectedTab, value))
                {
                    return;
                }

                if (_isResolvingTabSwitch)
                {
                    return;
                }

                TabInfo? target = value;

                // Leaving the Server Status tab - silently persist whichever groups the user left
                // expanded/collapsed, no prompt needed (unlike Settings below, nothing here can be
                // lost or conflict with anything else, so there's nothing to ask about).
                if (_selectedTab != null && ReferenceEquals(_selectedTab.Content, ServerStatus))
                {
                    ServerStatus.SaveExpandedState();
                }

                // Leaving the Settings tab with unsaved changes - warn before allowing the
                // switch. Only 2 ways out: Save Settings (then proceed to the tab that was
                // clicked), or Cancel (stay on Settings, changes untouched).
                if (_selectedTab != null && ReferenceEquals(_selectedTab.Content, Settings) && Settings.IsDirty)
                {
                    _isResolvingTabSwitch = true;
                    try
                    {
                        bool save = UnsavedChangesDialog.PromptSave(Application.Current?.MainWindow);

                        if (!save)
                        {
                            // Cancel: nothing changes - just force the TabControl's visual
                            // selection back to Settings, since the click already moved it.
                            OnPropertyChanged(nameof(SelectedTab));
                            return;
                        }

                        Settings.Save();

                        // The tab the user was switching to might itself have just been deleted as
                        // part of that save (e.g. marked for deletion, then clicked before saving) -
                        // fall back to any visible tab rather than pointing at one that no longer exists.
                        if (target != null && !Tabs.Contains(target))
                        {
                            target = Tabs.FirstOrDefault(IsInTabStrip);
                        }
                    }
                    finally
                    {
                        _isResolvingTabSwitch = false;
                    }
                }

                // Switching INTO Settings - re-sync its draft from live first (see
                // SettingsViewModel.RefreshFromLiveIfClean), so a change written straight onto a
                // live TabSettings outside the normal Settings save flow (e.g.
                // BuildSectionViewModel.PushToLiveAsync clearing a push source tab's Version Number)
                // shows up here too, not just on that tab's own already-live-bound view.
                if (target != null && ReferenceEquals(target.Content, Settings))
                {
                    Settings.RefreshFromLiveIfClean();
                }

                _selectedTab = target;
                OnPropertyChanged(nameof(SelectedTab));
            }
        }

        public DiskSpaceStatus? StorageStatus
        {
            get => _storageStatus;
            set
            {
                if (SetProperty(ref _storageStatus, value))
                {
                    OnPropertyChanged(nameof(StorageTrackerText));
                    OnPropertyChanged(nameof(IsStorageLow));
                    OnPropertyChanged(nameof(HasStorageStatus));
                    OnPropertyChanged(nameof(StorageDriveText));
                    OnPropertyChanged(nameof(StorageFreeText));
                    OnPropertyChanged(nameof(StorageTotalText));
                    OnPropertyChanged(nameof(StorageUsedFraction));
                    OnPropertyChanged(nameof(StorageNoteText));
                    OnPropertyChanged(nameof(StorageMeterBrush));
                }
            }
        }

        // Full sentence (status bar tooltip).
        public string StorageTrackerText => StorageStatus switch
        {
            null => "Storage: no build path configured yet.",
            { IsLow: true } s => $"Low disk space on drive {s.DriveLabel} — only {s.FreeGigabytes:F1} GB left. Be mindful if you need to pull another build; you'll need to free up space first.",
            { } s => $"Drive {s.DriveLabel}: {s.FreeGigabytes:F1} GB free"
        };

        public bool IsStorageLow => StorageStatus?.IsLow ?? false;
        public bool HasStorageStatus => StorageStatus != null;

        // Pieces of the bottom "Disk space" status bar: "C:" [meter] "261.4 GB free" "of 931 GB" ... note.
        public string StorageDriveText => StorageStatus?.DriveLabel.TrimEnd('\\') ?? string.Empty;
        public string StorageFreeText => StorageStatus is { } s ? $"{s.FreeGigabytes:F1} GB free" : "No build path configured yet";
        public string StorageTotalText => StorageStatus is { TotalGigabytes: > 0 } s ? $"of {s.TotalGigabytes:F0} GB" : string.Empty;

        // How much of the meter is filled = share of the drive that's USED (0..1), Explorer-style:
        // a fuller bar means less room left. (Was free/total, which read backwards - a nearly-full
        // drive showed a nearly-empty bar.) Colour still tracks free space via StorageMeterBrush.
        public double StorageUsedFraction =>
            StorageStatus is { TotalGigabytes: > 0 } s ? Math.Clamp(1.0 - (s.FreeGigabytes / s.TotalGigabytes), 0.0, 1.0) : 0.0;

        public string StorageNoteText
        {
            get
            {
                if (StorageStatus is not { } s) return string.Empty;
                if (s.IsLow) return "Low disk space - free some up before pulling another build";
                return GradientPosition(s.FreeGigabytes) > 0.0 ? "Getting low - keep an eye on it" : "Plenty of room for a full build";
            }
        }

        // Storage colour gradient: green while space is comfortable, sliding smoothly through
        // yellow/orange to red as free space drops toward LowSpaceThresholdBytes (60GB) - drives the
        // status bar's meter fill and dot, so the space situation reads at a glance well before it
        // becomes a hard warning. Mid lightness so it reads on both the light and dark themes.
        private static readonly double ComfortableFreeGb =
            DiskSpaceService.ComfortableSpaceThresholdBytes / 1024.0 / 1024.0 / 1024.0;
        private static readonly double CriticalFreeGb =
            DiskSpaceService.LowSpaceThresholdBytes / 1024.0 / 1024.0 / 1024.0;

        public Brush StorageMeterBrush =>
            StorageStatus == null ? ThemeService.Brush("Brush.Faint") : GradientBrush(StorageStatus.FreeGigabytes, saturation: 0.62, lightness: 0.45);

        // Dark mode slider (title bar + Settings > Application). Applies instantly and saves right
        // away - not on "Save settings" - so the choice is still there after the app is closed.
        public bool IsDarkMode
        {
            get => _appSettings.DarkMode;
            set
            {
                if (_appSettings.DarkMode == value) return;
                _appSettings.DarkMode = value;
                ThemeService.Apply(value);
                try { _settingsService.Save(_appSettings); } catch (Exception) { /* best effort - theme still applied for this session */ }
                OnPropertyChanged();
                OnPropertyChanged(nameof(StorageMeterBrush));
            }
        }

        // 0 = comfortable (>= ComfortableFreeGb, full green) .. 1 = critical (<= CriticalFreeGb, full red).
        private static double GradientPosition(double freeGb)
        {
            if (ComfortableFreeGb <= CriticalFreeGb)
            {
                return freeGb <= CriticalFreeGb ? 1 : 0;
            }

            double t = (ComfortableFreeGb - freeGb) / (ComfortableFreeGb - CriticalFreeGb);
            return Math.Clamp(t, 0.0, 1.0);
        }

        private static Brush GradientBrush(double freeGb, double saturation, double lightness)
        {
            double hue = 120.0 - 120.0 * GradientPosition(freeGb); // 120 = green, 0 = red
            var brush = new SolidColorBrush(HslToColor(hue, saturation, lightness));
            brush.Freeze();
            return brush;
        }

        // h: 0-360, s/l: 0-1. Standard HSL->RGB conversion so the gradient sweeps through a
        // natural green -> yellow -> orange -> red rather than a muddy straight-line RGB blend.
        private static Color HslToColor(double h, double s, double l)
        {
            double c = (1 - Math.Abs(2 * l - 1)) * s;
            double x = c * (1 - Math.Abs(h / 60.0 % 2 - 1));
            double m = l - c / 2;

            (double r1, double g1, double b1) = h switch
            {
                < 60 => (c, x, 0.0),
                < 120 => (x, c, 0.0),
                < 180 => (0.0, c, x),
                < 240 => (0.0, x, c),
                < 300 => (x, 0.0, c),
                _ => (c, 0.0, x)
            };

            return Color.FromRgb(
                (byte)Math.Round((r1 + m) * 255),
                (byte)Math.Round((g1 + m) * 255),
                (byte)Math.Round((b1 + m) * 255));
        }

        private void OnDiskSpaceStatusChanged(object? sender, DiskSpaceStatus? status)
        {
            if (sender is BuildSectionViewModel section)
            {
                _lastCheckedBuildPath = section.CurrentBuildPath;
            }

            StorageStatus = status;
        }

        // Timer tick: re-reads free space on whatever drive the tracker is currently showing, so
        // external changes (space freed up or eaten elsewhere) surface without a build having to
        // run. No-ops until something has actually been checked at least once.
        private void RecheckStorage()
        {
            if (string.IsNullOrWhiteSpace(_lastCheckedBuildPath))
            {
                return;
            }

            StorageStatus = DiskSpaceService.CheckDiskSpace(_lastCheckedBuildPath);
        }

        // Called by SettingsViewModel right after a Save has committed - _appSettings.Tabs now
        // reflects the final set/order/visibility/content. Reconciles the live Tabs collection to
        // match: tears down and removes any tab that's gone, creates a fresh TabInfo (and, for a
        // BuildSection tab, a fresh BuildSectionViewModel) for anything brand new. Everything that
        // survived already picked up its Title/BuildPath/VersionNumber/IsVisible/Order changes on
        // its own, since Settings mutated the very same TabSettings instance that tab's TabInfo/
        // BuildSectionViewModel already wraps - only the sort/filter needs a nudge (Refresh) since
        // those don't re-run automatically just because a property on an existing item changed.
        private void OnSettingsTabsCommitted()
        {
            var liveIds = new HashSet<Guid>(_appSettings.Tabs.Select(t => t.Id));

            foreach (var tabInfo in Tabs.Where(t => !liveIds.Contains(t.Settings.Id)).ToList())
            {
                TeardownTab(tabInfo);
                Tabs.Remove(tabInfo);

                if (ReferenceEquals(SelectedTab, tabInfo))
                {
                    SelectedTab = Tabs.FirstOrDefault(IsInTabStrip);
                }
            }

            var existingIds = new HashSet<Guid>(Tabs.Select(t => t.Settings.Id));
            foreach (var settings in _appSettings.Tabs.Where(s => !existingIds.Contains(s.Id)))
            {
                Tabs.Add(CreateTabInfo(settings));
            }

            TabsView.Refresh();

            // Tab adds/removes already reached the Launcher via Tabs.CollectionChanged above, but a
            // reorder doesn't touch the collection - re-sort its dropdown to the new order.
            Launcher.RefreshSections();
        }

        // The Launcher tab wears whichever build tab is selected in its dropdown (custom icon
        // included) instead of a fixed icon of its own; falls back to its default when nothing's
        // selected.
        private void Launcher_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LauncherViewModel.SelectedIconSource))
            {
                SyncLauncherTabIcon();
            }
        }

        private void SyncLauncherTabIcon()
        {
            foreach (var tab in Tabs.Where(t => ReferenceEquals(t.Content, Launcher)))
            {
                tab.SetIconOverride(Launcher.SelectedIconSource);
            }
        }

        private TabInfo CreateTabInfo(TabSettings settings)
        {
            object content = settings.Kind switch
            {
                TabKind.BuildSection => CreateBuildSectionViewModel(settings),
                TabKind.ServerStatus => ServerStatus,
                TabKind.OpTool => OpTool,
                TabKind.MaintenanceVerification => new MaintenanceVerificationViewModel(_appSettings, _settingsService, () => _appSettings.Tabs),
                TabKind.BuildRepo => new BuildRepoViewModel(_appSettings, _settingsService, () => _appSettings.Tabs, FindBuildSection),
                TabKind.Launcher => Launcher,
                TabKind.Settings => Settings,
                _ => throw new InvalidOperationException($"Unknown tab kind: {settings.Kind}")
            };

            if (content is BuildSectionViewModel vm)
            {
                vm.DiskSpaceStatusChanged += OnDiskSpaceStatusChanged;
                vm.ClientLaunched += OnClientLaunched;
            }

            var tabInfo = new TabInfo(settings, content);

            if (ReferenceEquals(content, Launcher))
            {
                tabInfo.SetIconOverride(Launcher.SelectedIconSource);
            }

            return tabInfo;
        }

        // Lets the Build Repo tab check whether a target tab is mid-update before extracting into it,
        // and nudge its storage tracker afterward.
        private BuildSectionViewModel? FindBuildSection(Guid tabId) =>
            Tabs.FirstOrDefault(t => t.Settings.Id == tabId)?.Content as BuildSectionViewModel;

        // A client was just launched from some BuildSectionViewModel's Launch panel - make sure the
        // Active Clients tab exists (first launch since it was last empty), then track this one.
        // Never switches the user onto that tab - they're almost certainly still sitting on the tab
        // they just launched from, watching its own StatusText confirm the launch.
        private void OnClientLaunched(object? sender, LaunchedClientInfo info)
        {
            EnsureActiveClientsTab();
            _activeClientsViewModel!.Add(info);
        }

        private void EnsureActiveClientsTab()
        {
            if (_activeClientsTabInfo != null)
            {
                return;
            }

            _activeClientsViewModel = new ActiveClientsViewModel();
            _activeClientsViewModel.TrackingBecameEmpty += OnActiveClientsTrackingEmpty;

            // Never added to _appSettings.Tabs - this TabSettings exists purely to give TabInfo
            // something to wrap (Title/icon for the tab strip). Order pins it past every real tab
            // so it always trails the user's own tab order rather than jumping in the middle of it.
            var settings = new TabSettings
            {
                Kind = TabKind.ActiveClients,
                Title = "Active Clients",
                IsVisible = true,
                Order = int.MaxValue,
                IsPermanent = false
            };

            _activeClientsTabInfo = new TabInfo(settings, _activeClientsViewModel);
            Tabs.Add(_activeClientsTabInfo);
            TabsView.Refresh();
        }

        // Every tracked client is gone (exited on its own or closed from the tab) - remove the tab
        // itself. If the user was actually looking at it, fall back to whatever's now first in the
        // (still-visible) tab order rather than leaving SelectedTab pointing at a tab that's about
        // to be removed from Tabs.
        private void OnActiveClientsTrackingEmpty(object? sender, EventArgs e)
        {
            if (_activeClientsTabInfo == null)
            {
                return;
            }

            TabInfo tabInfo = _activeClientsTabInfo;
            bool wasSelected = ReferenceEquals(SelectedTab, tabInfo);

            Tabs.Remove(tabInfo);
            TabsView.Refresh();

            if (wasSelected)
            {
                SelectedTab = Tabs.FirstOrDefault(IsInTabStrip);
            }

            _activeClientsViewModel!.TrackingBecameEmpty -= OnActiveClientsTrackingEmpty;
            _activeClientsViewModel = null;
            _activeClientsTabInfo = null;
        }

        // A General-category tab (everything "+ Add Tab" creates now) gets no built-in servers -
        // still tied to a real Gms/Cms/Live category, which a plain extra tab no longer has. It's
        // not stuck with an empty launch dropdown forever though - Settings' "+ Add Custom Server"
        // lets any BuildSection tab, General included, add its own (see TabSettings.Servers/
        // BuildSectionViewModel.ServerOptions). Tabs is passed through so the Live section (and any
        // extra tab with SupportsPushedToLive - see below) can offer every other build-section tab
        // as a "push straight from there" option; it's the same live ObservableCollection this
        // constructor is still populating, which is fine since BuildSectionViewModel only reads it
        // lazily (on demand / via CollectionChanged), never at construction time.
        //
        // SupportsPushedToLive comes straight from the persisted tab (TabSettings.
        // SupportsPushedToLive) rather than being derived from Category == Live - the permanent
        // Live tab always has it forced true (SettingsService), and any other tab only ever has it
        // true if it was toggled on while brand-new (DraftTabViewModel.CanTogglePushedToLive).
        private BuildSectionViewModel CreateBuildSectionViewModel(TabSettings settings) =>
            new BuildSectionViewModel(settings, _appSettings, _settingsService,
                supportsPushedToLive: settings.SupportsPushedToLive,
                allTabs: Tabs);

        // A deleted tab's documents shouldn't outlive it - "we don't want to keep anything from
        // the extra builds." Any build tab can reach this now, GMS/CMS/Live included (see
        // DraftTabViewModel.IsDeletable); the non-build permanent tabs still never can. A custom icon (see TabSettings.CustomIconPath) is the same story - if
        // this tab ever had one, its file under AppPaths.TabIconsFolder has nothing left to serve
        // once the tab itself is gone, so it's deleted best-effort right alongside the Documents
        // folder rather than left to accumulate in AppData forever. Its saved debug command list
        // (see Services/DebugCommandListService) lives under AppData the same way, keyed by the
        // same tab Id, so it gets the same best-effort cleanup here.
        private void TeardownTab(TabInfo tabInfo)
        {
            if (tabInfo.Content is BuildSectionViewModel vm)
            {
                vm.DiskSpaceStatusChanged -= OnDiskSpaceStatusChanged;
                vm.ClientLaunched -= OnClientLaunched;
                vm.StopWatching();
                vm.DeleteDocumentsFolder();
            }

            DebugCommandListService.DeleteFolder(tabInfo.Settings.Id);

            string? iconPath = tabInfo.Settings.CustomIconPath;
            if (!string.IsNullOrWhiteSpace(iconPath))
            {
                try
                {
                    if (File.Exists(iconPath))
                    {
                        File.Delete(iconPath);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort cleanup only - a locked/already-gone file here shouldn't block
                    // the tab itself from being deleted, same reasoning as
                    // BuildUpdateService.FlattenKnownWrapperFolders swallowing its own delete.
                }
            }
        }
    }
}
