using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace ResultsHistory
{
    /// <summary>
    /// Plan Viewer: a floating tool window hosting WebView2 with PlanViewer\index.html.
    /// - WebView2 assemblies and runtime come from SSMS / Windows; nothing WebView2 is shipped.
    /// - The page is served from the extension folder through a virtual host; it cannot reach the network or other files.
    /// - The plan XML is posted to the page in memory (never written to disk). The profile is InPrivate, so the browser
    ///   keeps its cache and storage in memory; the user data folder (%LOCALAPPDATA%\DaffyResults\WebView2) only holds
    ///   the browser's own settings.
    /// - Closing the window disposes the browser, so its processes exit and the memory is returned.
    /// </summary>
    [Guid("b7d3e1f0-6a2c-4c8e-9f41-5d0a7e3c2b96")]
    public sealed class PlanViewerToolWindow : ToolWindowPane, IVsWindowFrameNotify3
    {
        private const string HostName = "planviewer.daffyresults";
        private readonly Grid _root = new Grid();
        private readonly TextBlock _status = new TextBlock { Margin = new Thickness(14), TextWrapping = TextWrapping.Wrap };
        private WebView2 _web;
        private Task _starting;
        private bool _pageReady, _closing;
        private string _pendingMessage;
        private static bool _sizedThisSession;

        /// <summary>Messages from the page (test hooks log them). Never contains plan text.</summary>
        internal static event Action<string> PageMessage;
        internal static event Action<string> Loaded;

        public PlanViewerToolWindow() : base(null)
        {
            Caption = "Plan Viewer";
            _root.Children.Add(_status);
            Content = _root;
            VSColorTheme.ThemeChanged += OnThemeChanged;
        }

        private void OnThemeChanged(ThemeChangedEventArgs e)
        {
            try { if (_pageReady) _web?.CoreWebView2?.PostWebMessageAsJson("{\"theme\":\"" + ThemeName() + "\"}"); }
            catch (Exception ex) { Log.Error("PlanViewer.ThemeChanged", ex); }
        }

        private static string ThemeName() => IsDarkTheme() ? "dark" : "light";

        /// <summary>
        /// The first time this session the window floats, make it large: 80% of the SSMS window, centred on it.
        /// After that it stays wherever the user moves or docks it.
        /// </summary>
        internal void SizeLargeOnce()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_sizedThisSession) return;
            try
            {
                var frame = (IVsWindowFrame)Frame;
                if (Microsoft.VisualStudio.ErrorHandler.Failed(frame.GetProperty((int)__VSFPROPID.VSFPROPID_FrameMode, out var mode)) || (int)mode != (int)VSFRAMEMODE.VSFM_Float) return;
                var floating = System.Windows.Window.GetWindow(_root);
                var main = Application.Current?.MainWindow;
                if (floating == null || main == null || ReferenceEquals(floating, main)) return;
                _sizedThisSession = true;
                var src = PresentationSource.FromVisual(main);
                if (src?.CompositionTarget == null) return;
                // Main window client area in device pixels -> device-independent units (works when maximized too).
                var topLeft = src.CompositionTarget.TransformFromDevice.Transform(main.PointToScreen(new Point(0, 0)));
                double w = main.ActualWidth * 0.8, h = main.ActualHeight * 0.8;
                floating.WindowState = WindowState.Normal;
                floating.Width = w; floating.Height = h;
                floating.Left = topLeft.X + (main.ActualWidth - w) / 2;
                floating.Top = topLeft.Y + (main.ActualHeight - h) / 2;
                Log.Info($"PlanViewer: floating window sized to {w:N0} x {h:N0}");
            }
            catch (Exception ex) { Log.Error("PlanViewer.SizeLargeOnce", ex); }
        }

        public override void OnToolWindowCreated()
        {
            base.OnToolWindowCreated();
            try { ThreadHelper.ThrowIfNotOnUIThread(); ((IVsWindowFrame)Frame).SetProperty((int)__VSFPROPID.VSFPROPID_ViewHelper, this); }
            catch (Exception ex) { Log.Error("PlanViewer.OnToolWindowCreated", ex); }
        }

        /// <summary>UI thread. Show a plan; starts the browser on first use.</summary>
        /// <param name="result">1-based result set the user came from (0 = none); the page opens the matching query when it can tell.</param>
        public async Task ShowPlanAsync(string xml, string title, int result, int results)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            _pendingMessage = "{\"plan\":" + Json(xml) + ",\"theme\":\"" + ThemeName() + "\",\"result\":" + result + ",\"results\":" + results + "}";
            if (!string.IsNullOrEmpty(title)) Caption = "Plan Viewer - " + title;
            try
            {
                await (_starting ?? (_starting = StartAsync()));
                if (_pageReady) PostPending();
            }
            catch (Exception ex)
            {
                _starting = null;
                Log.Error("PlanViewer.Start", ex);
                _status.Text = "The plan viewer could not start: " + ex.Message + "\n\nIt needs the Microsoft Edge WebView2 Runtime, which Windows 11 and recent Windows 10 include.";
                _status.Visibility = Visibility.Visible;
            }
        }

        private async Task StartAsync()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            _status.Text = "Starting the plan viewer…";
            _status.Visibility = Visibility.Visible;
            var dataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DaffyResults", "WebView2");
            var pageFolder = Path.Combine(Path.GetDirectoryName(typeof(PlanViewerToolWindow).Assembly.Location), "PlanViewer");
            var env = await CoreWebView2Environment.CreateAsync(null, dataFolder, new CoreWebView2EnvironmentOptions());
            var options = env.CreateCoreWebView2ControllerOptions();
            options.IsInPrivateModeEnabled = true;
            options.ProfileName = "PlanViewer";

            _web = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Transparent };
            _root.Children.Add(_web);
            await _web.EnsureCoreWebView2Async(env, options);
            var core = _web.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = ResultsHistoryPackage.Instance?.TestHooks == true;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.SetVirtualHostNameToFolderMapping(HostName, pageFolder, CoreWebView2HostResourceAccessKind.Deny);
            core.NewWindowRequested += (s, e) => e.Handled = true;
            core.NavigationStarting += (s, e) => { if (!e.Uri.StartsWith("https://" + HostName + "/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true; };
            core.WebMessageReceived += OnWebMessage;
            core.ProcessFailed += (s, e) => Log.Info("PlanViewer: browser process failed: " + e.ProcessFailedKind);
            core.Navigate("https://" + HostName + "/index.html");
            _status.Visibility = Visibility.Collapsed;
            Log.Info($"PlanViewer: browser started in {sw.ElapsedMilliseconds} ms (runtime {env.BrowserVersionString})");
        }

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            var json = e.WebMessageAsJson;
            if (json.Contains("\"ready\""))
            {
                _pageReady = true;
                _web.CoreWebView2.PostWebMessageAsJson("{\"theme\":\"" + ThemeName() + "\"}");
                PostPending();
            }
            else if (json.Contains("\"loaded\"")) Loaded?.Invoke(json);
            PageMessage?.Invoke(json);
        }

        private void PostPending()
        {
            if (_pendingMessage == null || _web?.CoreWebView2 == null) return;
            _web.CoreWebView2.PostWebMessageAsJson(_pendingMessage);
            _pendingMessage = null;
        }

        /// <summary>JSON string literal.</summary>
        private static string Json(string v)
        {
            var sb = new System.Text.StringBuilder(v.Length + 16).Append('"');
            foreach (var c in v)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20 || c == '\u2028' || c == '\u2029') sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        private static bool IsDarkTheme()
        {
            var c = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowBackgroundColorKey);
            return (c.R * 299 + c.G * 587 + c.B * 114) / 1000 < 128;
        }

        /// <summary>Test only: save what the page shows as a PNG.</summary>
        internal async Task CaptureAsync(string path)
        {
            using (var fs = File.Create(path)) await _web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
        }

        private void StopBrowser(string why)
        {
            if (_web == null) return;
            try { _root.Children.Remove(_web); _web.Dispose(); } catch (Exception ex) { Log.Error("PlanViewer.Dispose", ex); }
            _web = null; _starting = null; _pageReady = false;
            Log.Info("PlanViewer: browser stopped (" + why + ")");
        }

        // Close (X) = BeforeWinHidden then WinHidden; auto-hide is WinHidden alone (see HistoryToolWindow).
        public int OnShow(int fShow)
        {
            try
            {
                if (ResultsHistoryPackage.Instance?.TestHooks == true) Log.Info("PlanViewer: OnShow " + fShow);
                switch (fShow)
                {
                    case (int)__FRAMESHOW2.FRAMESHOW_BeforeWinHidden: _closing = true; break;
                    case (int)__FRAMESHOW.FRAMESHOW_WinShown: _closing = false; break;
                    case (int)__FRAMESHOW.FRAMESHOW_WinHidden:
                    case (int)__FRAMESHOW.FRAMESHOW_WinClosed:
                        if (_closing) { _closing = false; StopBrowser("window closed"); }
                        break;
                }
            }
            catch (Exception ex) { Log.Error("PlanViewer.OnShow", ex); }
            return 0;
        }
        public int OnMove(int x, int y, int w, int h) => 0;
        public int OnSize(int x, int y, int w, int h) => 0;
        public int OnDockableChange(int fDockable, int x, int y, int w, int h) => 0;
        public int OnClose(ref uint pgrfSaveOptions)
        {
            // The frame is really closing (X, Window.Close). Free the browser so its processes exit.
            try { if (ResultsHistoryPackage.Instance?.TestHooks == true) Log.Info("PlanViewer: OnClose"); StopBrowser("window closed"); }
            catch (Exception ex) { Log.Error("PlanViewer.OnClose", ex); }
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { VSColorTheme.ThemeChanged -= OnThemeChanged; StopBrowser("disposed"); }
            base.Dispose(disposing);
        }
    }
}
