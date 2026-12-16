using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace CommandCenter
{
    /// <summary>
    /// Light/dark theme switcher. App.xaml merges exactly one colour dictionary
    /// (Themes/Colors.Light.xaml or Themes/Colors.Dark.xaml) plus Themes/Controls.xaml; every view
    /// paints through {DynamicResource Brush.*}, so swapping the colour dictionary here repaints
    /// every open window immediately - no restart. The choice itself lives in
    /// AppSettings.DarkMode and is saved the moment the slider flips (see MainViewModel.IsDarkMode),
    /// and App.OnStartup applies it before the main window is created so there's no light flash.
    /// </summary>
    public static class ThemeService
    {
        private const string LightSource = "pack://application:,,,/Themes/Colors.Light.xaml";
        private const string DarkSource = "pack://application:,,,/Themes/Colors.Dark.xaml";

        public static bool IsDark { get; private set; }

        /// <summary>
        /// Call once at startup. Hooks every window's Loaded so dialogs that keep the native
        /// Windows title bar (Add Server, Rename, Choose Icon, ...) get a dark title bar in dark mode
        /// instead of a bright white strip on top of a dark dialog.
        /// </summary>
        public static void Initialize()
        {
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((sender, _) => { if (sender is Window w) ApplyTitleBar(w); }));
        }

        public static event EventHandler? ThemeChanged;

        public static void Apply(bool dark)
        {
            var app = Application.Current;
            if (app == null) return;

            var merged = app.Resources.MergedDictionaries;
            var existing = merged.FirstOrDefault(d =>
                d.Source != null &&
                (d.Source.OriginalString.EndsWith("Colors.Light.xaml", StringComparison.OrdinalIgnoreCase) ||
                 d.Source.OriginalString.EndsWith("Colors.Dark.xaml", StringComparison.OrdinalIgnoreCase)));

            var replacement = new ResourceDictionary { Source = new Uri(dark ? DarkSource : LightSource, UriKind.Absolute) };
            if (existing != null)
            {
                int index = merged.IndexOf(existing);
                merged[index] = replacement;
            }
            else
            {
                merged.Insert(0, replacement);
            }

            bool changed = IsDark != dark;
            IsDark = dark;
            foreach (Window w in app.Windows) ApplyTitleBar(w);
            if (changed) ThemeChanged?.Invoke(null, EventArgs.Empty);
        }

        // DWMWA_USE_IMMERSIVE_DARK_MODE is 20 on Windows 10 20H1+/11 and 19 on older Windows 10
        // builds; anything older just ignores it and keeps the light caption.
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        private static void ApplyTitleBar(Window window)
        {
            try
            {
                // Borderless windows (MainWindow uses WindowStyle=None + custom chrome) have no
                // native caption to darken. Poking DWM on them after Loaded makes DWM rebuild the
                // frame on an already-shown window, which knocks it behind other apps at launch
                // when dark mode is on. Skip them.
                if (window.WindowStyle == WindowStyle.None) return;
                var handle = new WindowInteropHelper(window).Handle;
                if (handle == IntPtr.Zero) return;
                int value = IsDark ? 1 : 0;
                if (DwmSetWindowAttribute(handle, 20, ref value, sizeof(int)) != 0)
                {
                    DwmSetWindowAttribute(handle, 19, ref value, sizeof(int));
                }
            }
            catch
            {
                // Not supported on this Windows build - cosmetic only.
            }
        }

        /// <summary>Current-theme brush by key ("Brush.Success", "Brush.Path", ...) for code that builds UI.</summary>
        public static Brush Brush(string key) =>
            Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
    }
}
