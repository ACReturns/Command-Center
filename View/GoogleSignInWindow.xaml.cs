using System;
using System.Threading.Tasks;
using System.Windows;
using CommandCenter.Services;
using Microsoft.Web.WebView2.Core;

namespace CommandCenter.View
{
    /// <summary>
    /// Visible WebView2 for the one-time Google sign-in. Shares GoogleWebSession's environment, so the
    /// cookies saved here are what the hidden downloader uses afterward. Auto-closes once the sheet loads.
    /// </summary>
    public partial class GoogleSignInWindow : Window
    {
        private readonly string _startUrl;
        private readonly Func<string?, bool> _isSignedInPage;
        private bool _signedIn;

        public GoogleSignInWindow(string startUrl, Func<string?, bool>? isSignedInPage = null,
            string? title = null, string? instructions = null)
        {
            InitializeComponent();
            if (title != null) Title = title;
            if (instructions != null) StatusText.Text = instructions;
            _startUrl = startUrl;
            _isSignedInPage = isSignedInPage ?? GoogleWebSession.IsSheetPage;
            Loaded += OnLoaded;
            Closed += (_, _) => Web.Dispose();
        }

        /// <summary>Returns true if the sheet page was reached (i.e. sign-in worked).</summary>
        // isSignedInPage decides when the target page has been reached (= sign-in worked). Defaults
        // to "a Google Sheet loaded" for the Maintenance tab; Build Repo passes
        // GoogleWebSession.IsDriveFolderPage instead since it starts on a Drive folder.
        // title/instructions let non-Google sign-ins (Confluence / Nexon SSO for the self-updater -
        // see UpdateViewModel) reuse this same window and its shared WebView2 profile.
        public static bool Prompt(Window? owner, string startUrl, Func<string?, bool>? isSignedInPage = null,
            string? title = null, string? instructions = null)
        {
            var window = new GoogleSignInWindow(startUrl, isSignedInPage, title, instructions);
            if (owner != null && owner.IsVisible) window.Owner = owner;
            window.ShowDialog();
            return window._signedIn;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            try
            {
                var environment = await GoogleWebSession.Shared.GetEnvironmentAsync();
                await Web.EnsureCoreWebView2Async(environment);
                Web.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
                Web.CoreWebView2.Navigate(_startUrl);
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Couldn't start the embedded browser: {ex.Message} (is the WebView2 Runtime installed?)";
            }
        }

        private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            if (_signedIn || !e.IsSuccess) return;
            if (!_isSignedInPage(Web.CoreWebView2.Source)) return;

            _signedIn = true;
            StatusText.Text = "Signed in. Closing...";
            // Keep the SSO sign-in behind it across restarts/updates (see GoogleWebSession.RememberSignInAsync).
            await GoogleWebSession.Shared.RememberSignInAsync(Web.CoreWebView2.CookieManager, force: true);
            await Task.Delay(800);
            if (IsLoaded) Close();
        }

        private void Done_Click(object sender, RoutedEventArgs e)
        {
            if (!_signedIn && Web.CoreWebView2 != null)
                _signedIn = _isSignedInPage(Web.CoreWebView2.Source);
            Close();
        }
    }
}
