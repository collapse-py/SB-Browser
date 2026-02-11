using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace SBBrowser
{
    public partial class MainWindow : Window, INotifyPropertyChanged
    {
        public ObservableCollection<TabModel> Tabs { get; set; } = [];
        public ObservableCollection<DownloadTask> DownloadHistory { get; set; } = [];
        private TabModel? _selectedTab;
        private DateTime _lastClosedTime = DateTime.MinValue; // 用於鎖定點擊判定
        private bool _isFullScreen = false; // 用於記錄全螢幕狀態

        // 儲存切換前狀態以便還原
        private WindowStyle _prevWindowStyle;
        private ResizeMode _prevResizeMode;
        private WindowState _prevWindowState;
        private bool _prevTopmost;
        private GridLength _prevTabRowHeight;
        private GridLength _prevToolRowHeight;

        public TabModel? SelectedTab
        {
            get => _selectedTab;
            set { _selectedTab = value; OnPropertyChanged(nameof(SelectedTab)); }
        }

        public MainWindow()
        {
            InitializeComponent();
            DataContext = this;

            // 初始化儲存值（作為還原的預設）
            _prevWindowStyle = this.WindowStyle;
            _prevResizeMode = this.ResizeMode;
            _prevWindowState = this.WindowState;
            _prevTopmost = this.Topmost;
            _prevTabRowHeight = TabRow.Height;
            _prevToolRowHeight = ToolRow.Height;

            // 初始化事件訂閱
            DownloadPopup.Closed += (s, e) => _lastClosedTime = DateTime.Now;

            AddNewTab("https://www.google.com");
        }

        #region 下載按鈕邏輯：解決點擊外部關閉與按鈕衝突

        private void DownloadBtn_Click(object sender, RoutedEventArgs e)
        {
            // 如果 Popup 剛剛因為「失去焦點」關閉（不到 200ms），
            // 代表這次點擊是關閉動作的一部分，我們不再重複開啟它。
            if ((DateTime.Now - _lastClosedTime).TotalMilliseconds < 200)
            {
                return;
            }

            if (!DownloadPopup.IsOpen)
            {
                DownloadPopup.IsOpen = true;
            }
        }

        #endregion

        #region 瀏覽器核心邏輯

        private async void AddNewTab(string url)
        {
            var webView = new WebView2();
            var newTab = new TabModel { Title = "讀取中...", BrowserControl = webView };
            Tabs.Add(newTab);
            SelectedTab = newTab;

            try
            {
                string userDataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SBBrowser_Data");
                var env = await CoreWebView2Environment.CreateAsync(null, userDataPath);
                await webView.EnsureCoreWebView2Async(env);

                webView.CoreWebView2.DownloadStarting += async (s, e) =>
                {
                    e.Handled = true;
                    string fileName = Path.GetFileName(e.DownloadOperation.Uri.Split('?')[0]) ?? "file.bin";
                    var dialog = new Microsoft.Win32.SaveFileDialog { FileName = fileName };

                    if (dialog.ShowDialog() == true)
                    {
                        var task = new DownloadTask { FileName = fileName, Status = "準備下載..." };
                        DownloadHistory.Insert(0, task);
                        DownloadPopup.IsOpen = true;

                        await downloadEngine.StartDownload(e.DownloadOperation.Uri, dialog.FileName, 64, p => {
                            task.Progress = p;
                            task.Status = $"下載中... {p}%";
                        });
                        task.Status = $"已完成 - {DateTime.Now:HH:mm:ss}";
                    }
                };

                webView.CoreWebView2.DocumentTitleChanged += (s, e) => newTab.Title = webView.CoreWebView2.DocumentTitle;
                webView.CoreWebView2.SourceChanged += (s, e) => { if (SelectedTab == newTab) UrlBar.Text = webView.Source.ToString(); };
                webView.Source = new Uri(url);
            }
            catch (Exception ex) { MessageBox.Show(ex.Message); }
        }

        private void UrlBar_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && SelectedTab != null)
            {
                string input = UrlBar.Text.Trim();
                bool isUrl = input.Contains('.') && !input.Contains(' ');
                string target = isUrl ? (input.Contains("://") ? input : "https://" + input) : $"https://www.google.com/search?q={Uri.EscapeDataString(input)}";
                SelectedTab.BrowserControl.Source = new Uri(target);
            }
        }

        private void UrlBar_GotFocus(object sender, RoutedEventArgs e) => (sender as TextBox)?.SelectAll();
        private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void Max_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        private void Close_Click(object sender, RoutedEventArgs e) => Close();
        private void AddTab_Click(object sender, RoutedEventArgs e) => AddNewTab("https://www.google.com");
        private void CloseTab_Click(object sender, RoutedEventArgs e) { if (sender is Button b && b.Tag is TabModel m) { Tabs.Remove(m); m.BrowserControl.Dispose(); } }
        private void Back_Click(object sender, RoutedEventArgs e) => SelectedTab?.BrowserControl.GoBack();
        private void Forward_Click(object sender, RoutedEventArgs e) => SelectedTab?.BrowserControl.GoForward();
        private void Reload_Click(object sender, RoutedEventArgs e) => SelectedTab?.BrowserControl.Reload();

        #endregion

        // F11 終極全螢幕邏輯：蓋過工作列（採用 Win32 API 設為 WS_POPUP 並設定到整個 monitor 範圍）
        private void ToggleFullScreen()
        {
            var hwnd = new WindowInteropHelper(this).Handle;

            if (!_isFullScreen)
            {
                // 儲存當前狀態以便還原
                _prevWindowStyle = this.WindowStyle;
                _prevResizeMode = this.ResizeMode;
                _prevWindowState = this.WindowState;
                _prevTopmost = this.Topmost;
                _prevTabRowHeight = TabRow.Height;
                _prevToolRowHeight = ToolRow.Height;

                // 隱藏 UI 元件
                TabRow.Height = new GridLength(0);
                ToolRow.Height = new GridLength(0);

                // 先將視窗設為無邊框
                SetWindowStyleToPopup(hwnd);

                // 取得視窗所屬顯示器的完整尺寸（包含 taskbar）
                var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                var mi = new MONITORINFO();
                mi.cbSize = (uint)Marshal.SizeOf(mi);
                if (GetMonitorInfo(monitor, ref mi))
                {
                    int width = mi.rcMonitor.right - mi.rcMonitor.left;
                    int height = mi.rcMonitor.bottom - mi.rcMonitor.top;
                    // 將視窗移至顯示器左上並設為最上層以覆蓋 taskbar
                    SetWindowPos(hwnd, HWND_TOPMOST, mi.rcMonitor.left, mi.rcMonitor.top, width, height, SWP_FRAMECHANGED | SWP_SHOWWINDOW);
                }
                else
                {
                    // fallback：最大化並設為最上層
                    this.WindowState = WindowState.Normal;
                    this.Topmost = true;
                    this.WindowState = WindowState.Maximized;
                }

                _isFullScreen = true;
            }
            else
            {
                // 還原視窗樣式與位置
                SetWindowStyleToOverlappedWindow(hwnd);

                // 還原儲存的視窗屬性
                this.Topmost = _prevTopmost;
                this.ResizeMode = _prevResizeMode;
                this.WindowStyle = _prevWindowStyle;
                this.WindowState = _prevWindowState;

                // 將視窗置為非最上層（確保 taskbar 會顯現）
                SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE);

                // 還原 UI
                TabRow.Height = _prevTabRowHeight;
                ToolRow.Height = _prevToolRowHeight;

                _isFullScreen = false;
            }
        }

        // 全局快捷鍵監聽
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            var webView = SelectedTab?.BrowserControl;
            if (e.Key == Key.F11) { ToggleFullScreen(); e.Handled = true; }
            else if (e.Key == Key.F12) { webView?.CoreWebView2?.OpenDevToolsWindow(); e.Handled = true; }
            else if (e.Key == Key.F5 && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                webView?.CoreWebView2?.ExecuteScriptAsync("location.reload(true);");
                e.Handled = true;
            }
            else if (e.Key == Key.T && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                AddNewTab("https://www.google.com");
                e.Handled = true;
            }
            base.OnPreviewKeyDown(e);
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        // ----------------- Win32 interop -----------------

        private const int GWL_STYLE = -16;
        private const int WS_OVERLAPPEDWINDOW = unchecked((int)0x00CF0000);
        private const int WS_POPUP = unchecked((int)0x80000000);

        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const uint SWP_SHOWWINDOW = 0x0040;

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);

        private const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int left, top, right, bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public uint cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("user32.dll", EntryPoint = "GetWindowLong", SetLastError = true)]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong", SetLastError = true)]
        private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong)
        {
            if (IntPtr.Size == 8)
            {
                return SetWindowLongPtr64(hWnd, nIndex, dwNewLong);
            }
            else
            {
                int res = SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32());
                return new IntPtr(res);
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private void SetWindowStyleToPopup(IntPtr hwnd)
        {
            // 設為 WS_POPUP（無邊框）
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(WS_POPUP));
        }

        private void SetWindowStyleToOverlappedWindow(IntPtr hwnd)
        {
            // 還原為一般視窗樣式
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(WS_OVERLAPPEDWINDOW));
        }
    }

    // --- 模型類別 ---

    public class TabModel : INotifyPropertyChanged
    {
        private string _title = "新分頁";
        public string Title { get => _title; set { _title = value; OnPropertyChanged(nameof(Title)); } }
        public required WebView2 BrowserControl { get; set; }
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public class DownloadTask : INotifyPropertyChanged
    {
        private string _status = "";
        private int _progress;
        public required string FileName { get; set; }
        public string Status { get => _status; set { _status = value; OnPropertyChanged(nameof(Status)); } }
        public int Progress { get => _progress; set { _progress = value; OnPropertyChanged(nameof(Progress)); } }
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    // --- 下載引擎 ---

    public static class downloadEngine
    {
        private static readonly HttpClient _client = new(new HttpClientHandler { MaxConnectionsPerServer = 200 });
        public static async Task StartDownload(string url, string path, int threads, Action<int> progressCallback)
        {
            try
            {
                var response = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
                long totalSize = response.Content.Headers.ContentLength ?? 0;
                using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Write);
                fs.SetLength(totalSize);
                long chunkSize = totalSize / threads;
                long downloaded = 0;
                var tasks = Enumerable.Range(0, threads).Select(async i => {
                    long start = i * chunkSize;
                    long end = (i == threads - 1) ? totalSize - 1 : start + chunkSize - 1;
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
                    using var res = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                    using var stream = await res.Content.ReadAsStreamAsync();
                    using var fileStream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Write, 65536, true);
                    fileStream.Seek(start, SeekOrigin.Begin);
                    Memory<byte> buffer = new byte[65536];
                    int read;
                    while ((read = await stream.ReadAsync(buffer)) > 0)
                    {
                        await fileStream.WriteAsync(buffer[..read]);
                        Interlocked.Add(ref downloaded, read);
                        progressCallback((int)(Interlocked.Read(ref downloaded) * 100 / totalSize));
                    }
                });
                await Task.WhenAll(tasks);
            }
            catch { }
        }
    }
}