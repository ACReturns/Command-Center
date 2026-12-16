using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace CommandCenter.Model
{
    // LEGACY (pre-tabs) per-section shape. Nothing in the app writes or reads these directly
    // anymore - they're kept only so a settings.json saved by an older version still
    // deserializes without throwing, and SettingsService.Load migrates them into AppSettings.Tabs
    // (below) the first time such a file is loaded. Do not build new features on this class.
    public class SectionSettings : INotifyPropertyChanged
    {
        private string _buildPath = string.Empty;
        private string _versionNumber = string.Empty;

        public string BuildPath
        {
            get => _buildPath;
            set
            {
                if (_buildPath != value)
                {
                    _buildPath = value;
                    OnPropertyChanged();
                }
            }
        }

        public string VersionNumber
        {
            get => _versionNumber;
            set
            {
                if (_versionNumber != value)
                {
                    _versionNumber = value;
                    OnPropertyChanged();
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    // LEGACY - see SectionSettings above. Superseded by TabSettings (IsPermanent = false).
    public class ExtraSectionSettings : SectionSettings
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public SectionCategory Category { get; set; }
        public string Label { get; set; } = string.Empty;
    }

    // Which of the Server Status tab's groups are expanded - persisted so the user's
    // collapse/expand choice survives an app restart. Live and Staging default collapsed
    // (there are a lot of worlds in both); Test defaults expanded since it's small.
    public class ServerStatusSettings
    {
        public bool LiveExpanded { get; set; } = false;
        public bool StagingExpanded { get; set; } = false;
        public bool TestExpanded { get; set; } = true;

        // User-added groups from Server Status' "Add New Server" (each backed by its own json
        // copied into the Servers folder). Order here is display order - always after the 3
        // built-in groups. See CustomServerGroupSettings.
        public List<CustomServerGroupSettings> CustomGroups { get; set; } = new();
    }

    // One user-added Server Status group. FileName is just the file name (not a full path) -
    // always resolved against AppPaths.ServersFolder, same as the 3 built-in groups, so it stays
    // valid even if the app is reinstalled to a different folder.
    public class CustomServerGroupSettings
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Title { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public bool IsExpanded { get; set; } = true;
    }

    public class AppSettings
    {
        // Every top-level tab (GMS/CMS/Live/Server Status/Settings and any extra), in display
        // order - the current, live model. See TabSettings and SettingsService's migration.
        public List<TabSettings> Tabs { get; set; } = new();

        // Server Status tab's per-group expanded/collapsed state - see ServerStatusSettings.
        public ServerStatusSettings ServerStatus { get; set; } = new();

        // User opt-in for the app to relaunch itself elevated (UAC "runas") on the next launch -
        // see App.xaml.cs's OnStartup override. Defaults to false (asInvoker, the project's
        // existing default - there's no app.manifest requesting elevation) so a settings.json
        // saved before this feature existed just deserializes this to false, matching prior
        // behavior exactly.
        public bool RunAsAdministrator { get; set; } = false;

        // Dark mode slider (title bar + Settings > Application). Light is the default; flipping the
        // slider applies the theme instantly AND saves settings.json right away (not on Save
        // Settings), so the choice survives closing the app - see MainViewModel.IsDarkMode and
        // ThemeService. A settings.json saved before this existed deserializes to false (light).
        public bool DarkMode { get; set; } = false;

        // Google Sheets URL the Maintenance Version Verification tab pulls Ver/Tag/Checksum rows
        // from - see MaintenanceDefaults.SheetUrl and MaintenanceVerificationViewModel.SheetUrl,
        // which falls back to the same default if this is ever blank. An existing settings.json
        // without this key just deserializes it to the default.
        public string MaintenanceSheetUrl { get; set; } = MaintenanceDefaults.SheetUrl;

        // Whether the Maintenance Version Verification tab's release-version groups (v268, v269, ...)
        // are laid out newest-family-first (true) or oldest-family-first / sheet order (false, the
        // original behavior). Toggled from a checkbox on the tab itself and saved immediately - see
        // MaintenanceVerificationViewModel.NewestFirst. An existing settings.json without this key
        // just deserializes it to false, matching prior behavior exactly.
        public bool MaintenanceNewestFirst { get; set; } = false;

        // Live build folder the Maintenance Version Verification tab verifies against - picked by the
        // user with the tab's "Browse..." button (replaces the old installed-build-tab dropdown) and
        // saved immediately so it's still set the next time the app opens. Null/blank = not set yet.
        public string? MaintenanceLiveBuildPath { get; set; }

        // Root Google Drive folder the Build Repo tab lists versions from (each version folder holds
        // a "Build" subfolder whose children are the downloadable builds - see BuildRepoDefaults /
        // BuildRepoViewModel). Falls back to BuildRepoDefaults.RootFolderUrl if blank. An existing
        // settings.json without this key just deserializes it to the default.
        public string BuildRepoFolderUrl { get; set; } = BuildRepoDefaults.RootFolderUrl;

        // Build Repo tab's "Extract after download" checkbox - remembered between sessions.
        // (Shown as "New Build" in the UI.)
        public bool BuildRepoExtractAfterDownload { get; set; } = false;

        // Build Repo tab's "Patch" checkbox (extract after download and apply everything as a Patch -
        // never wipes the existing build). Mutually exclusive with BuildRepoExtractAfterDownload;
        // remembered between sessions.
        public bool BuildRepoPatchAfterDownload { get; set; } = false;

        // Build Repo tab's last-picked "Download for tab" target (TabSettings.Id), restored on launch.
        public Guid? BuildRepoLastTargetTabId { get; set; }

        // Build Repo's "Last downloaded" marker: Drive IDs of whatever the most recent successful
        // Builds-view download pulled (one node, or every folder in a batch), plus the Drive IDs of
        // their Version/Build ancestors so collapsed parents can show a "contains it" dot. Replaced
        // on each download; empty on an older settings.json.
        public List<string> BuildRepoLastDownloadedIds { get; set; } = new();
        public List<string> BuildRepoLastDownloadedAncestorIds { get; set; } = new();
        public DateTime? BuildRepoLastDownloadedAt { get; set; }

        // Launcher tab's last-picked build tab (TabSettings.Id), restored on launch - see
        // LauncherViewModel. Null on a settings.json saved before the Launcher existed.
        public Guid? LauncherLastTabId { get; set; }

        // Self-update (Settings > Updates - see UpdateViewModel / AppUpdateService). Startup check is
        // silent unless an update is found and never opens the sign-in window. Page id / base URL
        // default to UpdateDefaults (the QA "Maple Central" Confluence page) when blank - only
        // editable in settings.json, not the UI, since the page shouldn't normally move.
        public bool CheckForUpdatesOnStartup { get; set; } = true;
        public DateTime? LastUpdateCheck { get; set; }
        public string UpdateConfluenceBaseUrl { get; set; } = UpdateDefaults.ConfluenceBaseUrl;
        public string UpdatePageId { get; set; } = UpdateDefaults.PageId;

        // LEGACY - see SectionSettings above. Present only for backward-compatible
        // deserialization of a settings.json saved before tabs existed; SettingsService.Load
        // resets these to empty immediately after migrating them into Tabs once.
        public SectionSettings Gms { get; set; } = new();
        public SectionSettings Cms { get; set; } = new();
        public SectionSettings Live { get; set; } = new();
        public List<ExtraSectionSettings> ExtraSections { get; set; } = new();
    }
}
