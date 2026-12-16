using System.Windows;
using System.Windows.Shell;

namespace CommandCenter
{
    public partial class MainWindow : Window
    {
        private bool _firstRenderDone;

        public MainWindow()
        {
            InitializeComponent();

            // Elevated (Run as Administrator) windows don't receive Explorer drag-drop through
            // WPF - this re-enables it for the Documents panels. No-op when not elevated.
            ElevatedFileDropBridge.Attach(this);
            StateChanged += (_, _) => UpdateMaximizeRestoreToolTip();
            UpdateMaximizeRestoreToolTip();

            // Silent self-update check once the window is up (needs a real window handle for the
            // hidden WebView2). Only speaks up if an update is found - see UpdateViewModel.
            // Make sure the freshly launched window ends up in front. Activate() alone isn't enough
            // after the Run-as-Administrator relaunch: the elevated copy only gets a weak foreground
            // right from Windows, so if anything disturbs activation during startup it can't take
            // focus back. Flipping Topmost on/off raises it in z-order without needing that right.
            ContentRendered += (_, _) =>
            {
                if (_firstRenderDone) return;
                _firstRenderDone = true;
                Activate();
                Topmost = true;
                Topmost = false;
                Focus();
            };

            // After sleep, the hidden WebView2 pages used for Google/Confluence are often stale or
            // dead. Rebuild them on the next call instead of reporting "signed out".
            Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
            Closed += (_, _) => Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;

            ContentRendered += async (_, _) =>
            {
                if (DataContext is CommandCenter.ViewModel.MainViewModel vm)
                {
                    await vm.Settings.Updates.CheckOnStartupAsync();
                }
            };
        }

        private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
            // SystemEvents fires on its own thread; WebView2 must be touched on the UI thread.
            Dispatcher.BeginInvoke(() => CommandCenter.Services.GoogleWebSession.Shared.NotifySystemResumed());
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

        private void MaximizeRestoreButton_Click(object sender, RoutedEventArgs e)
        {
            if (WindowState == WindowState.Maximized)
            {
                SystemCommands.RestoreWindow(this);
            }
            else
            {
                SystemCommands.MaximizeWindow(this);
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

        private void UpdateMaximizeRestoreToolTip()
        {
            bool maximized = WindowState == WindowState.Maximized;
            MaximizeRestoreButton.ToolTip = maximized ? "Restore" : "Maximize";
            MaximizeRestoreButton.Content = maximized ? "\uE923" : "\uE922"; // Segoe icon font: restore / maximize
        }
    }
}
