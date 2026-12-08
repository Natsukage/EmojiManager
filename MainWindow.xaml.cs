using Hardcodet.Wpf.TaskbarNotification;
using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;

namespace EmojiManager
{
    public partial class MainWindow
    {
        private const int HotkeyId = 9000;

        private HwndSource? _source;
        private Settings _settings = null!;
        private bool _isVisible;
        private bool _isPinned;
        private FileSystemWatcher? _fileWatcher;
        private readonly object _reloadLock = new();
        private CancellationTokenSource? _reloadCts;
        private readonly SemaphoreSlim _loadSemaphore = new(1, 1);
        private TaskbarIcon? _taskbarIcon;
        private System.Windows.Threading.DispatcherTimer? _foregroundWindowTracker;
        private static readonly TimeSpan ReloadDebounceInterval = TimeSpan.FromMilliseconds(300);
        
        // 缓存 JsonSerializerOptions 实例
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool UnregisterHotKey(IntPtr hWnd, int id);

        [LibraryImport("user32.dll")]
        private static partial IntPtr GetForegroundWindow();

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetForegroundWindow(IntPtr hWnd);

        [LibraryImport("user32.dll")]
        private static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        private const ushort VkControl = 0x11;
        private const ushort VkV = 0x56;

        private IntPtr _lastActiveWindow = IntPtr.Zero;
        private IntPtr _previousForegroundWindow = IntPtr.Zero;

        public MainWindow()
        {
            InitializeComponent();
            LoadSettings();
            InitializeWindow();
            InitializeFileWatcher();
            InitializeTaskbarIcon();
            StartForegroundWindowTracking();
        }

        private void LoadSettings()
        {
            try
            {
                _settings = Settings.Load();
            }
            catch (Exception ex)
            {
                // 如果加载设置失败，使用默认设置
                _settings = new Settings();
                MessageBox.Show($"加载设置时发生错误，将使用默认设置: {ex.Message}", "警告",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void InitializeWindow()
        {
            // 从设置中恢复窗口属性
            Width = _settings.WindowWidth;
            Height = _settings.WindowHeight;
            WindowState = _settings.WindowState;

            // 恢复窗口位置
            if (!double.IsNaN(_settings.WindowLeft) && !double.IsNaN(_settings.WindowTop))
            {
                Left = _settings.WindowLeft;
                Top = _settings.WindowTop;

                // 确保窗口在屏幕范围内
                EnsureWindowInBounds();
            }
            else
            {
                // 默认位置在屏幕右下角
                var workingArea = SystemParameters.WorkArea;
                Left = workingArea.Right - Width - 20;
                Top = workingArea.Bottom - Height - 20;
            }

            // 恢复钉住状态
            _isPinned = _settings.IsPinned;
            Topmost = _isPinned;

            // 窗口初始显示，让用户知道程序已启动；--hidden 启动时只驻留托盘
            _isVisible = !App.StartHidden;
        }

        private void EnsureWindowInBounds()
        {
            var workingArea = SystemParameters.WorkArea;

            // 确保窗口不超出屏幕边界
            if (Left < workingArea.Left) Left = workingArea.Left;
            if (Top < workingArea.Top) Top = workingArea.Top;
            if (Left + Width > workingArea.Right) Left = workingArea.Right - Width;
            if (Top + Height > workingArea.Bottom) Top = workingArea.Bottom - Height;
        }

        private void InitializeFileWatcher()
        {
            // 检查表情包路径是否存在，如果不存在则不启用文件监听
            if (!Directory.Exists(_settings.EmojiBasePath))
            {
                return; // 路径不存在时跳过文件监听器初始化
            }

            try
            {
                _fileWatcher = new FileSystemWatcher(_settings.EmojiBasePath)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                };

                _fileWatcher.Created += OnFileSystemChanged;
                _fileWatcher.Deleted += OnFileSystemChanged;
                _fileWatcher.Renamed += OnFileSystemChanged;
                _fileWatcher.EnableRaisingEvents = true;
            }
            catch
            {
                // 如果初始化失败，忽略错误继续运行
                _fileWatcher?.Dispose();
                _fileWatcher = null;
            }
        }

        private void InitializeTaskbarIcon()
        {
            try
            {
                _taskbarIcon = new TaskbarIcon();

                // 托盘图标优先级：exe 旁的 icon.ico → exe 内嵌图标（单文件发布或只拷贝了 exe 时）→ 生成的默认图标
                var iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icon.ico");
                var iconSource = File.Exists(iconPath) ? LoadBitmapFromFile(iconPath) : LoadEmbeddedApplicationIcon();
                _taskbarIcon.IconSource = iconSource ?? CreateDefaultIcon;

                _taskbarIcon.ToolTipText = "表情管理器";

                // 左键单击事件
                _taskbarIcon.TrayLeftMouseUp += (_, _) =>
                {
                    if (_isVisible)
                    {
                        HideWindow();
                    }
                    else
                    {
                        ShowWindowFromTray();
                    }
                };

                // 右键菜单
                var contextMenu = new System.Windows.Controls.ContextMenu();

                var exitMenuItem = new System.Windows.Controls.MenuItem
                {
                    Header = "退出程序"
                };
                exitMenuItem.Click += (_, _) =>
                {
                    ExitApplication();
                };
                contextMenu.Items.Add(exitMenuItem);

                _taskbarIcon.ContextMenu = contextMenu;
            }
            catch (Exception ex)
            {
                // 如果托盘图标初始化失败，记录错误但继续运行
                MessageBox.Show($"托盘图标初始化失败: {ex.Message}", "警告",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private static System.Windows.Media.ImageSource? LoadBitmapFromFile(string path)
        {
            try
            {
                var bitmapImage = new System.Windows.Media.Imaging.BitmapImage();
                bitmapImage.BeginInit();
                bitmapImage.UriSource = new Uri(path, UriKind.Absolute);
                // 立即读入内存，避免一直占用图标文件
                bitmapImage.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bitmapImage.EndInit();
                bitmapImage.Freeze();
                return bitmapImage;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 读取 exe 内嵌的应用图标（来自项目文件中的 ApplicationIcon）
        /// </summary>
        private static System.Windows.Media.ImageSource? LoadEmbeddedApplicationIcon()
        {
            try
            {
                var exePath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exePath))
                {
                    return null;
                }

                using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                if (icon == null)
                {
                    return null;
                }

                var source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            catch
            {
                return null;
            }
        }

        private static System.Windows.Media.ImageSource CreateDefaultIcon
        {
            get
            {
                // 创建一个简单的默认图标（16x16像素的纯色图标）
                var bitmap = new System.Windows.Media.Imaging.WriteableBitmap(16, 16, 96, 96,
                    System.Windows.Media.PixelFormats.Bgra32, null);

                // 填充为蓝色
                var color = System.Windows.Media.Colors.DodgerBlue;
                var pixels = new uint[16 * 16];
                var colorValue = (uint)((color.A << 24) | (color.R << 16) | (color.G << 8) | color.B);

                for (var i = 0; i < pixels.Length; i++)
                {
                    pixels[i] = colorValue;
                }

                bitmap.WritePixels(new Int32Rect(0, 0, 16, 16), pixels, 16 * 4, 0);
                return bitmap;
            }
        }

        private void StartForegroundWindowTracking()
        {
            // 启动一个定时器，定期记录前台窗口（仅在窗口隐藏时）
            _foregroundWindowTracker = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500) // 每500ms检查一次
            };

            _foregroundWindowTracker.Tick += (_, _) =>
            {
                // 只有在窗口隐藏时才更新前台窗口记录
                if (_isVisible)
                    return;
                var currentForeground = GetForegroundWindow();
                // 不记录自己的窗口、任务栏/桌面以及不可见的窗口：
                // 点击托盘或任务栏唤起时焦点会短暂落到任务栏上，记录它会导致粘贴目标错误
                if (currentForeground != new WindowInteropHelper(this).Handle &&
                    IsUsableTargetWindow(currentForeground))
                {
                    _previousForegroundWindow = currentForeground;
                }
            };

            _foregroundWindowTracker.Start();
        }

        private void OnFileSystemChanged(object sender, FileSystemEventArgs e)
        {
            // 忽略目录内的变化不影响显示；重命名时新旧路径都在忽略目录内才跳过（可能是移出了忽略目录）
            if (IsInIgnoredDirectory(e.FullPath) &&
                (e is not RenamedEventArgs renamed || IsInIgnoredDirectory(renamed.OldFullPath)))
            {
                return;
            }

            // 检查是否应该处理此文件变化
            var shouldProcess = false;
            var extension = Path.GetExtension(e.FullPath).ToLower();

            // 删除操作总是处理
            if (e.ChangeType == WatcherChangeTypes.Deleted)
            {
                shouldProcess = true;
            }
            else
            {
                // 检查是否为已知的图片格式
                var supportedExtensions = ImageFormatDetector.GetSupportedExtensions();
                var extensionsWithDot = supportedExtensions.Select(ext => "." + ext);

                if (extensionsWithDot.Contains(extension, StringComparer.OrdinalIgnoreCase))
                {
                    shouldProcess = true;
                }
                // 或者是可疑的文件（可能是QQNT错误命名的图片）
                else if (extension == ".null" || string.IsNullOrEmpty(extension) ||
                         !IsCommonNonImageExtension(extension))
                {
                    shouldProcess = true;
                }
            }

            if (shouldProcess)
            {
                QueueEmojiReload();
            }
        }

        /// <summary>
        /// 路径是否位于（或本身就是）表情包目录下的某个忽略目录
        /// </summary>
        private bool IsInIgnoredDirectory(string fullPath)
        {
            var ignoredDirectories = _settings.IgnoredDirectories;
            if (ignoredDirectories.Count == 0)
            {
                return false;
            }

            var relativePath = Path.GetRelativePath(_settings.EmojiBasePath, fullPath);
            return relativePath
                .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => ignoredDirectories.Contains(segment, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 目录名是否在忽略列表中
        /// </summary>
        private static bool IsIgnoredDirectory(string directoryPath, IReadOnlyCollection<string> ignoredDirectories)
        {
            return ignoredDirectories.Count > 0 &&
                   ignoredDirectories.Contains(Path.GetFileName(directoryPath), StringComparer.OrdinalIgnoreCase);
        }

        private void QueueEmojiReload()
        {
            CancellationTokenSource cts;
            lock (_reloadLock)
            {
                _reloadCts?.Cancel();
                _reloadCts?.Dispose();
                _reloadCts = new CancellationTokenSource();
                cts = _reloadCts;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(ReloadDebounceInterval, cts.Token);
                    var loadTask = await Dispatcher.InvokeAsync(() => LoadEmojiData(cts.Token));
                    await loadTask;
                }
                catch (OperationCanceledException)
                {
                    // 忽略被取消的刷新请求
                }
                catch (Exception ex)
                {
                    _ = Dispatcher.InvokeAsync(() => ShowToast($"刷新失败: {ex.Message}", ToastType.Error));
                }
            });
        }

        private void Window_SourceInitialized(object? sender, EventArgs e)
        {
            // 窗口句柄创建后立即注册热键。隐藏启动时窗口不会 Show，也不会触发 Loaded，
            // 由 App 调用 EnsureHandle 创建句柄，热键照样可用
            _source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)!;
            _source.AddHook(HwndHook);
            RegisterHotkey();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // 初始化WebView2（隐藏启动时推迟到第一次显示窗口）
            await InitializeWebView();
        }

        private void RegisterHotkey()
        {
            if (_source?.Handle != null && _source.Handle != IntPtr.Zero)
            {
                // 先注销之前的热键
                UnregisterHotKey(_source.Handle, HotkeyId);
                // 注册新的热键
                RegisterHotKey(_source.Handle, HotkeyId, _settings.HotkeyModifiers, _settings.HotkeyVirtualKey);
            }
        }

        /// <summary>
        /// 临时注销快捷键（用于测试）
        /// </summary>
        public bool TemporarilyUnregisterHotkey()
        {
            if (_source?.Handle != null && _source.Handle != IntPtr.Zero)
            {
                UnregisterHotKey(_source.Handle, HotkeyId);
                return true;
            }
            return false;
        }

        /// <summary>
        /// 恢复快捷键注册
        /// </summary>
        public void RestoreHotkeyRegistration()
        {
            RegisterHotkey();
        }

        /// <summary>
        /// 刷新表情数据（供设置窗口调用）
        /// </summary>
        public Task RefreshEmojiData()
        {
            QueueEmojiReload();
            return Task.CompletedTask;
        }

        private async Task InitializeWebView()
        {
            var environment = await CreateWebViewEnvironmentAsync();
            // 环境创建失败时传 null,回退到默认初始化,保证程序可用
            await WebView.EnsureCoreWebView2Async(environment);

            // 设置WebView2选项
            WebView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            WebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            WebView.CoreWebView2.Settings.IsZoomControlEnabled = false;

            WebView.CoreWebView2.Settings.AreDefaultScriptDialogsEnabled = true;
            WebView.CoreWebView2.Settings.IsScriptEnabled = true;

            // 页面不需要麦克风、摄像头等任何设备权限,统一拒绝,防止运行时意外激活音频设备
            WebView.CoreWebView2.PermissionRequested += OnPermissionRequested;

            // 文件落在页面没有接管的位置时，WebView2 默认会新开窗口（或在当前页导航）显示该文件，
            // 页面本身不需要任何新窗口和外部导航，统一拦截
            WebView.CoreWebView2.NewWindowRequested += (_, e) => e.Handled = true;
            WebView.CoreWebView2.NavigationStarting += (_, e) =>
            {
                if (e.Uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    e.Cancel = true;
                }
            };

            // 设置虚拟主机映射以访问本地文件
            await SetupVirtualHostMapping();

            // 注册JavaScript交互
            WebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

            // 加载HTML内容
            var htmlContent = await GetHtmlContent();
            WebView.NavigateToString(htmlContent);

            // 等待页面加载完成后加载表情数据
            WebView.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess)
                {
                    QueueEmojiReload();
                    _ = UpdatePinnedState();
                }
            };
        }

        /// <summary>
        /// 创建 WebView2 运行环境：用户数据目录放在 %LOCALAPPDATA%，并关闭音频相关功能。
        /// 全部失败时返回 null，由调用方回退到默认初始化
        /// </summary>
        private static async Task<CoreWebView2Environment?> CreateWebViewEnvironmentAsync()
        {
            // 阻止 WebView2(Chromium)在启动时初始化音频服务、注册系统媒体控件(SMTC)或
            // 触碰音频采集设备。本应用只展示本地图片,不需要任何音频能力;
            // 否则部分蓝牙驱动会因免提(HFP)端点被激活而让耳机切换到通话模式(降噪被关闭)
            var environmentOptions = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments =
                    "--disable-features=AudioServiceLaunchOnStartup,HardwareMediaKeyHandling,MediaSessionService " +
                    "--use-fake-device-for-media-stream " +
                    "--autoplay-policy=user-gesture-required"
            };

            // 默认的用户数据目录在 exe 旁（<exe>.WebView2），程序放在无写权限的目录（如 Program Files）时会初始化失败
            try
            {
                var userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EmojiManager", "WebView2");
                Directory.CreateDirectory(userDataFolder);
                return await CoreWebView2Environment.CreateAsync(null, userDataFolder, environmentOptions);
            }
            catch
            {
                // 用户数据目录不可用时退回默认目录，但保留音频相关参数
            }

            try
            {
                return await CoreWebView2Environment.CreateAsync(null, null, environmentOptions);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 拒绝页面的所有设备权限请求（麦克风、摄像头等），本应用不需要它们
        /// </summary>
        private void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
        {
            e.State = CoreWebView2PermissionState.Deny;
            e.Handled = true;
        }

        /// <summary>
        /// 设置WebView2的虚拟主机映射
        /// </summary>
        private async Task SetupVirtualHostMapping()
        {
            if (WebView?.CoreWebView2 == null)
                return;

            try
            {
                // 先尝试清除现有的虚拟主机映射
                try
                {
                    WebView.CoreWebView2.ClearVirtualHostNameToFolderMapping("local.images");
                }
                catch
                {
                    // 忽略清除失败的错误（可能映射不存在）
                }

                // 确保表情包路径存在
                var emojiPath = _settings.EmojiBasePath;
                if (string.IsNullOrEmpty(emojiPath))
                {
                    // 使用默认路径
                    emojiPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "表情包");
                    _settings.EmojiBasePath = emojiPath;
                }

                // 如果路径不存在，尝试创建
                if (!Directory.Exists(emojiPath))
                {
                    try
                    {
                        Directory.CreateDirectory(emojiPath);
                    }
                    catch
                    {
                        // 如果无法创建，显示提示并使用临时目录
                        await ShowToast("无法访问表情包目录，请检查路径设置", ToastType.Error);
                        emojiPath = Path.GetTempPath();
                    }
                }

                // 规范化路径（确保是绝对路径）
                emojiPath = Path.GetFullPath(emojiPath);

                // 设置新的虚拟主机映射
                WebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "local.images",
                    emojiPath,
                    CoreWebView2HostResourceAccessKind.Allow);

                // 等待映射设置生效
                await Task.Delay(100);

                Console.WriteLine($"Virtual host mapping set: local.images -> {emojiPath}");
            }
            catch (Exception ex)
            {
                await ShowToast($"设置文件访问权限失败: {ex.Message}", ToastType.Error);
                Console.WriteLine($"SetupVirtualHostMapping failed: {ex}");
            }
        }

        private static async Task<string> GetHtmlContent()
        {
            // 尝试从同目录下加载HTML文件
            var htmlPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "EmojiManager.html");
            if (File.Exists(htmlPath))
            {
                return await File.ReadAllTextAsync(htmlPath);
            }

            // 如果文件不存在，返回内嵌的HTML
            return GetEmbeddedHtml();
        }

        private async Task LoadEmojiData(CancellationToken cancellationToken = default)
        {
            if (WebView?.CoreWebView2 == null || DeferWhileSuspended())
            {
                return;
            }

            await _loadSemaphore.WaitAsync(cancellationToken);
            try
            {
                // 清理无效的最近表情
                _settings.CleanupRecentEmojis();

                var basePath = _settings.EmojiBasePath;
                var recentEmojis = _settings.RecentEmojis.ToList();
                var recentLimit = _settings.RecentEmojisLimit;
                var enableFilenameSearch = _settings.EnableFilenameSearch;
                var baseThumbnailSize = _settings.BaseThumbnailSize;
                var enableCtrlScrollResize = _settings.EnableCtrlScrollResize;
                var recentEmojiScale = _settings.RecentEmojiScale;
                var ignoredDirectories = _settings.IgnoredDirectories.ToList();

                var dataObject = await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var emojiData = ScanEmojiDirectory(basePath, ignoredDirectories, cancellationToken);

                    // 构建最近表情文件夹
                    var recentFolder = new EmojiFolder
                    {
                        Name = "最近使用",
                        Path = "",
                        Images = [.. recentEmojis],
                        Children = []
                    };

                    // 将最近表情插入到文件夹列表的最前面（只有当有最近表情时）
                    var allFolders = new List<EmojiFolder>();
                    if (recentFolder.Images.Count > 0)
                    {
                        allFolders.Add(recentFolder);
                    }
                    allFolders.AddRange(emojiData);

                    // 加载所有文件夹的缩放配置
                    var folderScales = LoadAllFolderScales(basePath);
                    
                    // 添加最近使用表情的缩放配置
                    if (recentEmojiScale != 1.0)
                    {
                        folderScales[""] = recentEmojiScale;
                    }

                    // 加载所有子文件夹的图片备注，聚合为以绝对路径为 Key 的字典
                    var absoluteRemarks = LoadAllFolderRemarks(basePath);

                    return new
                    {
                        folders = allFolders,
                        basePath,
                        recentLimit,
                        enableFilenameSearch,
                        baseThumbnailSize,
                        enableCtrlScrollResize,
                        folderScales,
                        imageRemarks = absoluteRemarks
                    };
                }, cancellationToken);

                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                var json = JsonSerializer.Serialize(dataObject, JsonOptions);
                await WebView.CoreWebView2.ExecuteScriptAsync($"loadEmojiData({json})");
            }
            catch (OperationCanceledException)
            {
                // 忽略被取消的刷新
            }
            catch (Exception ex)
            {
                await ShowToast($"刷新失败: {ex.Message}", ToastType.Error);
            }
            finally
            {
                _loadSemaphore.Release();
            }
        }

        private List<EmojiFolder> ScanEmojiDirectory(string path, IReadOnlyCollection<string> ignoredDirectories, CancellationToken cancellationToken)
        {
            var result = new List<EmojiFolder>();

            if (!Directory.Exists(path))
                return result;

            try
            {
                var directories = Directory.GetDirectories(path);
                foreach (var dir in directories)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (IsIgnoredDirectory(dir, ignoredDirectories))
                        continue;

                    var folder = new EmojiFolder
                    {
                        Name = Path.GetFileName(dir),
                        Path = dir,
                        Images = GetImages(dir, cancellationToken),
                        Children = ScanEmojiDirectory(dir, ignoredDirectories, cancellationToken)
                    };

                    if (folder.Images.Count > 0 || folder.Children.Count > 0)
                    {
                        result.Add(folder);
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                // 忽略无权限访问的文件夹
            }

            return result;
        }

        private List<string> GetImages(string path, CancellationToken cancellationToken)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                var validImages = new List<string>();
                var supportedExtensions = ImageFormatDetector.GetSupportedExtensions();

                // 首先按扩展名筛选已知的图片文件
                var extensionsWithDot = supportedExtensions.Select(ext => "." + ext).ToArray();
                var filesByExtension = Directory.GetFiles(path)
                    .Where(f => extensionsWithDot.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                    .ToList();

                validImages.AddRange(filesByExtension);

                // 然后检查那些可能被QQNT错误命名的文件（如.null, 无扩展名等）
                var suspiciousFiles = Directory.GetFiles(path)
                    .Where(f =>
                    {
                        var ext = Path.GetExtension(f).ToLower();
                        return ext == ".null" || string.IsNullOrEmpty(ext) ||
                               (!extensionsWithDot.Contains(ext, StringComparer.OrdinalIgnoreCase) &&
                                !IsCommonNonImageExtension(ext));
                    })
                    .ToList();

                // 对可疑文件进行格式检测
                foreach (var file in suspiciousFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (ImageFormatDetector.DetectImageFormatFromFile(file) != null)
                        {
                            validImages.Add(file);
                        }
                    }
                    catch
                    {
                        // 忽略无法读取的文件
                    }
                }

                // 根据设置排序图片
                if (_settings.SortImagesByTime)
                {
                    // 按创建时间排序（从最新到最老）
                    validImages = [.. validImages.OrderByDescending(file =>
                    {
                        try
                        {
                            return File.GetCreationTime(file);
                        }
                        catch
                        {
                            return DateTime.MinValue; // 无法获取时间的文件排在最后
                        }
                    })];
                }
                else
                {
                    // 按文件名排序（默认行为）
                    validImages.Sort(StringComparer.OrdinalIgnoreCase);
                }

                return validImages;
            }
            catch
            {
                return [];
            }
        }

        /// <summary>
        /// 检查是否为常见的非图片扩展名
        /// </summary>
        private static bool IsCommonNonImageExtension(string extension)
        {
            var nonImageExtensions = new[]
            {
                ".txt", ".doc", ".docx", ".pdf", ".zip", ".rar", ".exe", ".dll",
                ".mp3", ".mp4", ".avi", ".mov", ".mkv", ".wav", ".flac",
                ".json", ".xml", ".html", ".css", ".js", ".cs", ".cpp", ".h"
            };

            return nonImageExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 修正指定目录下所有图片文件的扩展名
        /// </summary>
        /// <param name="rootPath">要处理的根目录路径</param>
        /// <param name="ignoredDirectories">跳过的目录名</param>
        /// <param name="progress">进度回调</param>
        /// <returns>修正结果统计</returns>
        public static async Task<(int corrected, int skipped, int errors)> CorrectImageExtensions(
            string rootPath, IReadOnlyCollection<string> ignoredDirectories, IProgress<ImageCorrectionProgress>? progress = null)
        {
            var correctedCount = 0;
            var skippedCount = 0;
            var errorCount = 0;
            var processedCount = 0;
            var totalFiles = 0;

            try
            {
                await Task.Run(() =>
                {
                    totalFiles = CountFilesSafe(rootPath, ignoredDirectories);
                    progress?.Report(new ImageCorrectionProgress(0, totalFiles));
                    ProcessDirectory(rootPath, ignoredDirectories, ref correctedCount, ref skippedCount, ref errorCount, ref processedCount, totalFiles, progress);
                    progress?.Report(new ImageCorrectionProgress(processedCount, totalFiles));
                });
            }
            catch
            {
                errorCount++;
            }

            return (correctedCount, skippedCount, errorCount);

            static int CountFilesSafe(string directory, IReadOnlyCollection<string> ignored)
            {
                try
                {
                    return Directory.EnumerateFiles(directory).Count() +
                           Directory.EnumerateDirectories(directory)
                               .Where(subdirectory => !IsIgnoredDirectory(subdirectory, ignored))
                               .Sum(subdirectory => CountFilesSafe(subdirectory, ignored));
                }
                catch
                {
                    return 0;
                }
            }

            static void ProcessDirectory(
                string directory,
                IReadOnlyCollection<string> ignored,
                ref int corrected,
                ref int skipped,
                ref int errors,
                ref int processed,
                int total,
                IProgress<ImageCorrectionProgress>? progress)
            {
                const int ReportBatchSize = 25;
                try
                {
                    // 处理当前目录的文件
                    var files = Directory.GetFiles(directory);
                    foreach (var file in files)
                    {
                        try
                        {
                            var actualFormat = ImageFormatDetector.DetectImageFormatFromFile(file);

                            if (actualFormat != null)
                            {
                                var currentExt = Path.GetExtension(file).TrimStart('.').ToLower();
                                if (currentExt != actualFormat && currentExt != "null") // 不处理.null文件，让拖拽功能处理
                                {
                                    var fileDirectory = Path.GetDirectoryName(file)!;
                                    var nameWithoutExt = Path.GetFileNameWithoutExtension(file);
                                    var newFileName = $"{nameWithoutExt}.{actualFormat}";
                                    var newFilePath = Path.Combine(fileDirectory, newFileName);

                                    if (File.Exists(newFilePath))
                                    {
                                        // 如果目标文件已存在，删除原文件；同步清理原文件的孤儿备注
                                        File.Delete(file);
                                        SaveImageRemark(file, string.Empty);
                                        skipped++;
                                    }
                                    else
                                    {
                                        // 重命名文件；同步迁移备注的键名
                                        File.Move(file, newFilePath);
                                        RenameImageRemark(file, newFilePath);
                                        corrected++;
                                    }
                                }
                            }
                        }
                        catch
                        {
                            errors++;
                        }
                        finally
                        {
                            processed++;
                            if (progress != null && (processed % ReportBatchSize == 0 || (total > 0 && processed == total)))
                            {
                                progress.Report(new ImageCorrectionProgress(processed, total));
                            }
                        }
                    }

                    // 递归处理子目录
                    var subdirectories = Directory.GetDirectories(directory);
                    foreach (var subdirectory in subdirectories)
                    {
                        if (IsIgnoredDirectory(subdirectory, ignored))
                            continue;

                        ProcessDirectory(subdirectory, ignored, ref corrected, ref skipped, ref errors, ref processed, total, progress);
                    }
                }
                catch
                {
                    errors++;
                }
            }
        }

        private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            var message = e.TryGetWebMessageAsString();
            if (string.IsNullOrEmpty(message)) return;

            try
            {
                // 先尝试解析为缩放相关消息
                using var doc = JsonDocument.Parse(message);
                var root = doc.RootElement;
                
                if (root.TryGetProperty("type", out var typeElement))
                {
                    var type = typeElement.GetString();
                    
                    // 处理缩放相关消息
                    switch (type)
                    {
                        case "saveFolderScale":
                            if (root.TryGetProperty("folderPath", out var folderPathElement) &&
                                root.TryGetProperty("scale", out var scaleElement))
                            {
                                var folderPath = folderPathElement.GetString();
                                var scale = scaleElement.GetDouble();
                                if (!string.IsNullOrEmpty(folderPath))
                                {
                                    // 如果不是绝对路径，将其转换为绝对路径
                                    var fullPath = Path.IsPathRooted(folderPath) ? 
                                        folderPath : 
                                        Path.Combine(_settings.EmojiBasePath, folderPath);
                                    SaveFolderScale(fullPath, scale);
                                }
                            }
                            return;
                            
                        case "deleteFolderScale":
                            if (root.TryGetProperty("folderPath", out var delFolderPathElement))
                            {
                                var folderPath = delFolderPathElement.GetString();
                                if (!string.IsNullOrEmpty(folderPath))
                                {
                                    // 如果不是绝对路径，将其转换为绝对路径
                                    var fullPath = Path.IsPathRooted(folderPath) ? 
                                        folderPath : 
                                        Path.Combine(_settings.EmojiBasePath, folderPath);
                                    DeleteFolderScale(fullPath);
                                }
                            }
                            return;
                            
                        case "saveRecentEmojiScale":
                            if (root.TryGetProperty("scale", out var recentScaleElement))
                            {
                                var scale = recentScaleElement.GetDouble();
                                _settings.RecentEmojiScale = scale;
                                _settings.Save();
                            }
                            return;
                            
                        case "resetRecentEmojiScale":
                            _settings.RecentEmojiScale = 1.0;
                            _settings.Save();
                            return;
                            
                        case "setRemark":
                            if (root.TryGetProperty("imagePath", out var imgPathElement) &&
                                root.TryGetProperty("remark", out var remarkElement))
                            {
                                var imgPath = imgPathElement.GetString();
                                var remark = remarkElement.GetString();
                                if (!string.IsNullOrEmpty(imgPath))
                                {
                                    SaveImageRemark(imgPath, remark ?? string.Empty);
                                }
                            }
                            return;
                    }
                }

                // 如果不是缩放消息，尝试作为 WebMessage 处理
                WebMessage? data = null;
                try
                {
                    data = JsonSerializer.Deserialize<WebMessage>(message, JsonOptions);
                }
                catch (JsonException)
                {
                    // 如果无法解析为 WebMessage，说明是未知消息格式，直接返回
                    Console.WriteLine($"Unknown message format: {message?[..Math.Min(100, message?.Length ?? 0)]}");
                    return;
                }

                switch (data?.Type)
                {
                    case "copyImage":
                        await CopyImageToClipboard(data.Path);
                        _copyGeneration++;

                        // 记录到最近使用表情
                        _settings.AddRecentEmoji(data.Path);

                        // 只更新最近表情分组，避免全量刷新
                        await UpdateRecentEmojisOnly();

                        if (!_isPinned)
                        {
                            HideWindow();
                        }

                        // 钉住时不隐藏窗口，但同样要还原焦点并粘贴
                        RestoreFocusAndPaste();
                        break;

                    case "hideWindow":
                        HideWindow();
                        break;

                    case "togglePin":
                        TogglePin();
                        break;

                    case "dropFiles":
                        await HandleDropFiles(data.Files, data.TargetPath);
                        break;

                    case "prepareFolderContextMenu":
                        await ShowFolderContextMenu(data.TargetPath, data.X, data.Y, data.RequestId);
                        break;

                    case "pasteClipboardImage":
                        await PasteClipboardImageToFolder(data.TargetPath);
                        break;

                    case "openLocation":
                        OpenFileLocation(data.Path);
                        break;

                    case "deleteImage":
                        await DeleteImageFile(data.Path);
                        break;

                    case "openSettings":
                        OpenSettingsWindow();
                        break;
                }
            }
            catch (Exception ex)
            {
                // 只有非预期的错误才显示给用户
                await ShowToast($"错误: {ex.Message}", ToastType.Error);
            }
        }

        private async Task ShowToast(string message, ToastType type)
        {
            var toastTypeStr = type switch
            {
                ToastType.Success => "success",
                ToastType.Error => "error",
                _ => "info"
            };

            await PostToPage(new { type = "showToast", text = message, toastType = toastTypeStr });
        }

        /// <summary>
        /// 向页面的 handleMessage 发送消息。消息经 JSON 序列化后再拼进脚本，
        /// 文本中的引号、换行、反斜杠都不会破坏脚本语法
        /// </summary>
        private async Task PostToPage(object message)
        {
            if (WebView?.CoreWebView2 == null)
            {
                return;
            }

            var json = JsonSerializer.Serialize(message, JsonOptions);
            await WebView.CoreWebView2.ExecuteScriptAsync($"handleMessage({json})");
        }

        private async Task UpdateRecentEmojisOnly()
        {
            if (WebView?.CoreWebView2 == null)
            {
                return;
            }

            var recentEmojis = _settings.RecentEmojis.ToList();
            var json = JsonSerializer.Serialize(recentEmojis, JsonOptions);
            await WebView.CoreWebView2.ExecuteScriptAsync($"updateRecentEmojis({json})");
        }

        [GeneratedRegex(@"^[a-fA-F0-9]{32}$")]
        private static partial Regex Md5FileNameRegex();

        private static bool IsMd5FileName(string fileName)
        {
            var nameWithoutExt = Path.GetFileNameWithoutExtension(fileName);
            return Md5FileNameRegex().IsMatch(nameWithoutExt);
        }

        private async Task HandleDropFiles(List<FileData>? files, string targetPath)
        {
            if (files == null || files.Count == 0)
                return;

            var counters = new SaveCounters();

            try
            {
                foreach (var fileData in files)
                {
                    if (string.IsNullOrEmpty(fileData.Name) || fileData.Content == null)
                        continue;

                    // 将Base64内容解码为字节数组
                    var bytes = Convert.FromBase64String(fileData.Content);
                    counters.Apply(await SaveImageToFolder(targetPath, fileData.Name, bytes));
                }

                await ShowToast(counters.BuildToastMessage(), counters.HasSuccess ? ToastType.Success : ToastType.Info);

                if (counters.HasSuccess)
                {
                    // 用户可能还要接着拖几张进来，本次显示期间不再因指针离开而自动隐藏
                    _keepVisibleAfterDrop = true;
                    QueueEmojiReload();
                }
            }
            catch (Exception ex)
            {
                await ShowToast($"添加失败: {ex.Message}", ToastType.Error);
            }
        }

        /// <summary>
        /// 把剪贴板中的图片粘贴到文件夹：优先取复制的图片文件（保留原文件名），
        /// 没有文件时取位图数据并编码为 PNG
        /// </summary>
        private async Task PasteClipboardImageToFolder(string targetPath)
        {
            if (string.IsNullOrWhiteSpace(targetPath) || !Directory.Exists(targetPath))
            {
                await ShowToast("目标目录不存在", ToastType.Error);
                return;
            }

            var counters = new SaveCounters();

            try
            {
                var handledClipboardContent = false;

                if (Clipboard.ContainsFileDropList())
                {
                    foreach (var filePath in Clipboard.GetFileDropList().Cast<string>())
                    {
                        // 先按扩展名粗筛，避免把大体积的非图片文件整个读进内存
                        if (!File.Exists(filePath) || !IsLikelyImageFile(filePath))
                            continue;

                        var bytes = await File.ReadAllBytesAsync(filePath);
                        counters.Apply(await SaveImageToFolder(targetPath, Path.GetFileName(filePath), bytes));
                        handledClipboardContent = true;
                    }
                }

                if (!handledClipboardContent && Clipboard.ContainsImage())
                {
                    var bitmapSource = Clipboard.GetImage();
                    if (bitmapSource != null)
                    {
                        var pngBytes = EncodeBitmapSourceToPng(bitmapSource);
                        counters.Apply(await SaveImageToFolder(targetPath, $"{CreateAutoImageName()}.png", pngBytes));
                        handledClipboardContent = true;
                    }
                }

                if (!handledClipboardContent)
                {
                    await ShowToast("剪贴板中没有可添加的图片", ToastType.Info);
                    return;
                }

                await ShowToast(counters.BuildToastMessage(), counters.HasSuccess ? ToastType.Success : ToastType.Info);

                if (counters.HasSuccess)
                {
                    QueueEmojiReload();
                }
            }
            catch (Exception ex)
            {
                await ShowToast($"粘贴失败: {ex.Message}", ToastType.Error);
            }
        }

        /// <summary>
        /// 检查剪贴板后让页面弹出文件夹右键菜单（剪贴板里有图片时才显示「粘贴图片」）
        /// </summary>
        private async Task ShowFolderContextMenu(string targetPath, double x, double y, int requestId)
        {
            var canPasteImage = false;
            if (!string.IsNullOrWhiteSpace(targetPath) && Directory.Exists(targetPath))
            {
                try
                {
                    canPasteImage = HasClipboardImageContent();
                }
                catch (Exception ex)
                {
                    // 剪贴板被其他程序占用时提示，但不阻止菜单弹出
                    await ShowToast($"无法读取剪贴板: {ex.Message}", ToastType.Error);
                }
            }

            await PostToPage(new { type = "showFolderContextMenu", x, y, canPasteImage, requestId });
        }

        // QQNT 复制出的图片可能带 .null 扩展名
        private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tiff", ".tif", ".ico", ".null"
        };

        private static bool IsLikelyImageFile(string filePath) => ImageExtensions.Contains(Path.GetExtension(filePath));

        private static bool HasClipboardImageContent()
        {
            if (Clipboard.ContainsFileDropList() &&
                Clipboard.GetFileDropList().Cast<string>().Any(path => File.Exists(path) && IsLikelyImageFile(path)))
            {
                return true;
            }

            return Clipboard.ContainsImage();
        }

        private static byte[] EncodeBitmapSourceToPng(System.Windows.Media.Imaging.BitmapSource bitmapSource)
        {
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmapSource));

            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.ToArray();
        }

        /// <summary>
        /// 把一张图片保存到目标文件夹：按实际格式修正扩展名，
        /// 同名时 MD5 文件名视为重复跳过，其他文件名追加数字后缀
        /// </summary>
        private static async Task<SaveOutcome> SaveImageToFolder(string targetPath, string originalName, byte[] bytes)
        {
            // 检测文件的实际图像格式
            var actualFormat = ImageFormatDetector.DetectImageFormat(bytes);
            if (actualFormat == null)
            {
                // 不是有效的图像文件，跳过
                return new SaveOutcome(Invalid: true);
            }

            // 获取原始文件名（不含扩展名）；去掉可能带入的目录部分，没有文件名时自动命名
            var safeFileName = Path.GetFileName(originalName);
            var originalNameWithoutExt = Path.GetFileNameWithoutExtension(safeFileName);
            if (string.IsNullOrWhiteSpace(originalNameWithoutExt))
            {
                originalNameWithoutExt = CreateAutoImageName();
            }
            var originalExt = Path.GetExtension(safeFileName).TrimStart('.').ToLower();

            // 确定最终的文件名（使用正确的扩展名）
            var destPath = Path.Combine(targetPath, $"{originalNameWithoutExt}.{actualFormat}");

            // 记录是否进行了格式修正
            var isFormatCorrected = !string.IsNullOrEmpty(originalExt) &&
                                    originalExt != actualFormat &&
                                    originalExt != "null"; // QQNT可能生成.null文件
            var renamed = false;

            // 检查文件是否已存在（使用正确的扩展名）
            if (File.Exists(destPath))
            {
                // 如果是MD5文件名且文件已存在，跳过
                if (IsMd5FileName(originalNameWithoutExt))
                {
                    return new SaveOutcome(Skipped: true);
                }

                // 非MD5文件名，添加数字后缀
                var counter = 1;
                while (File.Exists(destPath))
                {
                    destPath = Path.Combine(targetPath, $"{originalNameWithoutExt}_{counter}.{actualFormat}");
                    counter++;
                }
                renamed = true;
            }

            // 写入文件
            await File.WriteAllBytesAsync(destPath, bytes);
            return new SaveOutcome(Success: true, Renamed: renamed, FormatCorrected: isFormatCorrected);
        }

        /// <summary>
        /// 没有来源文件名时使用的自动文件名（不含扩展名）
        /// </summary>
        private static string CreateAutoImageName() => $"image_{DateTime.Now:yyyyMMdd_HHmmss_fff}";

        private record SaveOutcome(
            bool Success = false, bool Skipped = false, bool Renamed = false, bool FormatCorrected = false, bool Invalid = false);

        /// <summary>
        /// 汇总多张图片的保存结果并生成提示信息
        /// </summary>
        private sealed class SaveCounters
        {
            private int _success;
            private int _skipped;
            private int _renamed;
            private int _formatCorrected;
            private int _invalid;

            public bool HasSuccess => _success > 0;

            public void Apply(SaveOutcome outcome)
            {
                if (outcome.Success) _success++;
                if (outcome.Skipped) _skipped++;
                if (outcome.Renamed) _renamed++;
                if (outcome.FormatCorrected) _formatCorrected++;
                if (outcome.Invalid) _invalid++;
            }

            public string BuildToastMessage()
            {
                var messages = new List<string>();
                if (_success > 0) messages.Add($"{_success} 个文件");
                if (_formatCorrected > 0) messages.Add($"{_formatCorrected} 个格式修正");
                if (_skipped > 0) messages.Add($"{_skipped} 个重复");
                if (_renamed > 0) messages.Add($"{_renamed} 个重命名");
                if (_invalid > 0) messages.Add($"{_invalid} 个无效");

                return messages.Count > 0
                    ? $"添加完成：{string.Join("，", messages)}"
                    : "没有添加任何文件";
            }
        }

        private void TogglePin()
        {
            _isPinned = !_isPinned;
            _settings.IsPinned = _isPinned;
            _temporaryTopmost = false; // 用户明确切换了钉住状态，拖拽时的临时置顶让位
            Topmost = _isPinned; // 根据钉住状态设置窗口置顶
            _ = UpdatePinnedState();
        }

        private async Task UpdatePinnedState()
        {
            await WebView.CoreWebView2.ExecuteScriptAsync($"updatePinnedState({_isPinned.ToString().ToLower()})");
        }

        private async Task CopyImageToClipboard(string imagePath)
        {
            try
            {
                var dataObject = new DataObject();
                var fileList = new System.Collections.Specialized.StringCollection { imagePath };
                dataObject.SetFileDropList(fileList);

                if (_settings.EnableLegacyClipboardCompatibility)
                {
                    // 设置图像数据以确保怀旧版QQ能正确处理
                    try
                    {
                        await using var stream = new FileStream(imagePath, FileMode.Open, FileAccess.Read);
                        var bitmapImage = new System.Windows.Media.Imaging.BitmapImage();
                        bitmapImage.BeginInit();
                        bitmapImage.StreamSource = stream;
                        bitmapImage.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                        // 添加 IgnoreColorProfile 选项来忽略 ICC profile
                        bitmapImage.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile;
                        bitmapImage.EndInit();
                        bitmapImage.Freeze();
                        dataObject.SetImage(bitmapImage);
                    }
                    catch
                    {
                        // 如果加载图像失败，仍然可以使用文件列表方式
                        // 大多数程序都支持从文件列表粘贴
                    }
                }

                // 设置剪贴板（copy=false）
                Clipboard.SetDataObject(dataObject, false);

                await ShowToast("表情已复制到剪贴板", ToastType.Success);
            }
            catch
            {
                // 忽略剪贴板API异常，通常数据已经成功写入
                await ShowToast("表情已复制到剪贴板", ToastType.Success);
            }
        }

        /// <summary>
        /// 在资源管理器中打开文件位置
        /// </summary>
        /// <param name="filePath">文件路径</param>
        private void OpenFileLocation(string filePath)
        {
            // explorer 的 /select 只认反斜杠路径，交给它之前先归一化
            filePath = LibraryPath.Normalize(filePath);

            try
            {
                // 文件夹右键菜单也会走到这里，所以文件和文件夹都要接受
                if (!Path.Exists(filePath))
                {
                    _ = ShowToast("文件或文件夹不存在", ToastType.Error);
                    return;
                }

                // 使用explorer.exe的/select参数来选中文件
                // 这个方法兼容大多数第三方文件管理器，因为它们通常会接管这个命令
                var startInfo = new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{filePath}\"",
                    UseShellExecute = true
                };

                Process.Start(startInfo);
            }
            catch (Exception ex)
            {
                // 如果explorer.exe失败，尝试直接打开包含目录
                try
                {
                    var directory = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = directory,
                            UseShellExecute = true
                        });
                    }
                }
                catch
                {
                    _ = ShowToast($"无法打开文件位置: {ex.Message}", ToastType.Error);
                }
            }
        }

        /// <summary>
        /// 删除图片文件
        /// </summary>
        /// <param name="filePath">文件路径</param>
        private async Task DeleteImageFile(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    await ShowToast("文件不存在", ToastType.Error);
                    return;
                }

                // 获取文件名用于确认对话框
                var fileName = Path.GetFileName(filePath);

                // 显示确认对话框
                var result = MessageBox.Show(
                    $"确定要删除这个表情吗？\n\n文件: {fileName}\n\n此操作不可撤销。",
                    "确认删除",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No); // 默认选择"否"，更安全

                if (result != MessageBoxResult.Yes)
                {
                    return; // 用户取消删除
                }

                // 删除文件
                File.Delete(filePath);

                // 从最近使用列表中移除（如果存在）
                _settings.RemoveRecentEmoji(filePath);
                _settings.Save();

                // 刷新表情数据
                QueueEmojiReload();

                await ShowToast("文件已删除", ToastType.Success);
            }
            catch (Exception ex)
            {
                await ShowToast($"删除失败: {ex.Message}", ToastType.Error);
            }
        }

        private IntPtr HwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int wmHotkey = 0x0312;

            if (msg == wmHotkey && wParam.ToInt32() == HotkeyId)
            {
                if (_isVisible)
                {
                    HideWindow();
                }
                else
                {
                    ShowWindow();
                }
                handled = true;
            }

            return IntPtr.Zero;
        }

        private void ShowWindow()
        {
            RecordForegroundWindowOnShow();
            ShowCore();
        }

        private void ShowWindowFromTray()
        {
            // 点击托盘时前台是任务栏，所以使用隐藏期间定时记录的前台窗口
            _lastActiveWindow = IsUsableTargetWindow(_previousForegroundWindow)
                ? _previousForegroundWindow
                : IntPtr.Zero;
            RecordForegroundWindowOnShow();
            ShowCore();
        }

        private void ShowCore()
        {
            Show();
            Activate();
            WebView.Focus();
            _isVisible = true;
            OnWindowShownForMemory();
        }

        private void HideWindow()
        {
            RestoreTemporaryTopmost();
            _keepVisibleAfterDrop = false;
            Hide();
            _isVisible = false;
            OnWindowHiddenForMemory();
        }

        private void OpenSettingsWindow()
        {
            var settingsWindow = new SettingsWindow(_settings)
            {
                Owner = this
            };

            if (settingsWindow.ShowDialog() == true)
            {
                // 获取更新后的设置
                _settings = settingsWindow.GetSettings();

                // 应用新设置
                ApplySettings();
            }
        }

        private void ApplySettings()
        {
            // 重新初始化文件监听器
            _fileWatcher?.Dispose();
            _fileWatcher = null;
            InitializeFileWatcher();

            // 重新注册热键
            RegisterHotkey();

            // 重新设置虚拟主机映射和加载数据
            Task.Run(async () =>
            {
                await Dispatcher.InvokeAsync(async () =>
                {
                    // 清除WebView2缓存并重新加载
                    await RefreshWebViewWithNewPath();
                });
            });
        }

        /// <summary>
        /// 刷新WebView2并使用新的路径设置
        /// </summary>
        private async Task RefreshWebViewWithNewPath()
        {
            if (WebView?.CoreWebView2 == null)
                return;

            try
            {
                // 清除缓存（可选，但有助于确保干净的状态）
                await WebView.CoreWebView2.CallDevToolsProtocolMethodAsync("Network.clearBrowserCache", "{}");
            }
            catch
            {
                // 忽略清除缓存失败的错误
            }

            try
            {
                // 重新设置虚拟主机映射
                await SetupVirtualHostMapping();

                // 重新加载HTML内容以确保使用新的映射
                var htmlContent = await GetHtmlContent();
                WebView.NavigateToString(htmlContent);

                // 等待页面加载完成后重新加载表情数据
                // 使用一次性事件处理器
                void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
                {
                    WebView.NavigationCompleted -= OnNavigationCompleted;
                    if (e.IsSuccess)
                    {
                        Dispatcher.InvokeAsync(() =>
                        {
                            QueueEmojiReload();
                            _ = UpdatePinnedState();
                        });
                    }
                }

                WebView.NavigationCompleted += OnNavigationCompleted;
            }
            catch (Exception ex)
            {
                await ShowToast($"刷新失败: {ex.Message}", ToastType.Error);

                // 如果刷新失败，至少尝试重新加载数据
                await Task.Delay(200);
                QueueEmojiReload();
            }
        }

        private void SaveWindowState()
        {
            try
            {
                // 总是保存窗口状态
                _settings.WindowLeft = Left;
                _settings.WindowTop = Top;
                _settings.WindowWidth = Width;
                _settings.WindowHeight = Height;
                _settings.WindowState = WindowState;
                _settings.Save();
            }
            catch
            {
                // 如果保存失败，忽略错误
            }
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            // 取消关闭事件，改为隐藏窗口
            e.Cancel = true;
            HideWindow();
        }

        private void Window_LocationChanged(object sender, EventArgs e)
        {
        }

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            OpenSettingsWindow();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            // 仅隐藏窗口，不退出程序
            HideWindow();
        }

        private void ExitApplication()
        {
            var result = MessageBox.Show(
                this, // 指定父窗口
                "确定要退出表情管理器吗？\n程序将完全关闭，需要手动重新启动。",
                "确认退出",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question,
                MessageBoxResult.No); // 默认选择"否"

            if (result == MessageBoxResult.Yes)
            {
                // 清理资源
                CleanupResources();

                // 退出应用程序
                Application.Current.Shutdown();
            }
        }

        private void CleanupResources()
        {
            try
            {
                // 保存窗口状态
                SaveWindowState();

                // 注销热键
                if (_source != null)
                {
                    UnregisterHotKey(_source.Handle, HotkeyId);
                }

                // 释放文件监听器
                _fileWatcher?.Dispose();

                // 释放托盘图标
                _taskbarIcon?.Dispose();

                // 停止前台窗口追踪
                _foregroundWindowTracker?.Stop();
                _foregroundWindowTracker = null;

                // 取消可能的刷新任务
                _reloadCts?.Cancel();
                _reloadCts?.Dispose();
                _reloadCts = null;
            }
            catch
            {
                // 忽略清理过程中的错误
            }
        }

        private static string GetEmbeddedHtml()
        {
            // 作为后备，保留一个最小化的内嵌HTML
            return """
                   <!DOCTYPE html>
                   <html>
                   <head>
                       <meta charset='utf-8'>
                       <style>
                           body {
                               font-family: 'Microsoft YaHei', Arial, sans-serif;
                               background: #1e1e1e;
                               color: #e0e0e0;
                               display: flex;
                               align-items: center;
                               justify-content: center;
                               height: 100vh;
                               margin: 0;
                           }
                       </style>
                   </head>
                   <body>
                       <div>请确保 EmojiManager.html 文件存在于程序目录中</div>
                   </body>
                   </html>
                   """;
        }

        /// <summary>
        /// 加载所有文件夹的缩放配置
        /// </summary>
        private static Dictionary<string, double> LoadAllFolderScales(string basePath)
        {
            var scales = new Dictionary<string, double>();
            
            if (!Directory.Exists(basePath))
                return scales;
            
            try
            {
                // 递归加载所有文件夹的缩放配置
                LoadFolderScalesRecursive(basePath, scales);
            }
            catch { }
            
            return scales;
        }

        private static void LoadFolderScalesRecursive(string path, Dictionary<string, double> scales)
        {
            try
            {
                // 检查当前文件夹的缩放配置
                var scaleFile = Path.Combine(path, "emoji_scale.json");
                if (File.Exists(scaleFile))
                {
                    try
                    {
                        var json = File.ReadAllText(scaleFile);
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("scale", out var scaleElement))
                        {
                            scales[path] = scaleElement.GetDouble();
                        }
                    }
                    catch { }
                }
                
                // 递归处理子文件夹
                foreach (var dir in Directory.GetDirectories(path))
                {
                    LoadFolderScalesRecursive(dir, scales);
                }
            }
            catch { }
        }

        /// <summary>
        /// 保存文件夹的缩放配置
        /// </summary>
        private static void SaveFolderScale(string folderPath, double scale)
        {
            try
            {
                // 验证路径是否存在
                if (!Directory.Exists(folderPath))
                {
                    Console.WriteLine($"Folder not found: {folderPath}");
                    return;
                }
                
                var scaleFile = Path.Combine(folderPath, "emoji_scale.json");
                var data = new { scale };
                var json = JsonSerializer.Serialize(data, JsonOptions);
                File.WriteAllText(scaleFile, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to save folder scale: {ex.Message}");
            }
        }

        /// <summary>
        /// 删除文件夹的缩放配置
        /// </summary>
        private static void DeleteFolderScale(string folderPath)
        {
            try
            {
                // 验证路径是否存在
                if (!Directory.Exists(folderPath))
                {
                    Console.WriteLine($"Folder not found: {folderPath}");
                    return;
                }

                var scaleFile = Path.Combine(folderPath, "emoji_scale.json");
                if (File.Exists(scaleFile))
                {
                    File.Delete(scaleFile);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to delete folder scale: {ex.Message}");
            }
        }

        /// <summary>
        /// 递归加载所有文件夹的图片备注，聚合为 (图片绝对路径 -> 备注) 字典
        /// </summary>
        private static Dictionary<string, string> LoadAllFolderRemarks(string basePath)
        {
            var remarks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (!Directory.Exists(basePath))
                return remarks;

            try
            {
                LoadFolderRemarksRecursive(basePath, remarks);
            }
            catch { }

            return remarks;
        }

        private static void LoadFolderRemarksRecursive(string path, Dictionary<string, string> remarks)
        {
            try
            {
                var remarkFile = Path.Combine(path, "emoji_remarks.json");
                if (File.Exists(remarkFile))
                {
                    try
                    {
                        var json = File.ReadAllText(remarkFile);
                        var fileRemarks = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions);
                        if (fileRemarks != null)
                        {
                            foreach (var kvp in fileRemarks)
                            {
                                var absPath = Path.Combine(path, kvp.Key);
                                remarks[absPath] = kvp.Value;
                            }
                        }
                    }
                    catch { }
                }

                foreach (var dir in Directory.GetDirectories(path))
                {
                    LoadFolderRemarksRecursive(dir, remarks);
                }
            }
            catch { }
        }

        /// <summary>
        /// 同步图片重命名导致的备注键名变化。仅处理同文件夹内改名（修扩展名场景）。
        /// 旧文件无备注则不操作；目标已有备注则保留目标不覆盖。
        /// </summary>
        private static void RenameImageRemark(string oldImagePath, string newImagePath)
        {
            try
            {
                var folderPath = Path.GetDirectoryName(oldImagePath);
                if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath))
                    return;

                if (!string.Equals(folderPath, Path.GetDirectoryName(newImagePath), StringComparison.OrdinalIgnoreCase))
                    return;

                var remarkFile = Path.Combine(folderPath, "emoji_remarks.json");
                if (!File.Exists(remarkFile)) return;

                Dictionary<string, string>? existing;
                try
                {
                    var existingJson = File.ReadAllText(remarkFile);
                    existing = JsonSerializer.Deserialize<Dictionary<string, string>>(existingJson, JsonOptions);
                }
                catch { return; }

                if (existing == null || existing.Count == 0) return;

                var remarks = new Dictionary<string, string>(existing, StringComparer.OrdinalIgnoreCase);
                var oldName = Path.GetFileName(oldImagePath);
                var newName = Path.GetFileName(newImagePath);

                if (!remarks.TryGetValue(oldName, out var remark)) return;

                remarks.Remove(oldName);
                if (!remarks.ContainsKey(newName))
                {
                    remarks[newName] = remark;
                }

                if (remarks.Count == 0)
                {
                    File.Delete(remarkFile);
                }
                else
                {
                    var json = JsonSerializer.Serialize(remarks, JsonOptions);
                    File.WriteAllText(remarkFile, json);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to rename image remark: {ex.Message}");
            }
        }

        /// <summary>
        /// 保存或清除单张图片的备注。备注为空时移除条目；当所在文件夹没有任何备注时删除整个 json 文件。
        /// </summary>
        private static void SaveImageRemark(string imagePath, string remark)
        {
            try
            {
                var folderPath = Path.GetDirectoryName(imagePath);
                if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath))
                {
                    Console.WriteLine($"Folder not found for image: {imagePath}");
                    return;
                }

                var fileName = Path.GetFileName(imagePath);
                var remarkFile = Path.Combine(folderPath, "emoji_remarks.json");

                var fileRemarks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (File.Exists(remarkFile))
                {
                    try
                    {
                        var existingJson = File.ReadAllText(remarkFile);
                        var existing = JsonSerializer.Deserialize<Dictionary<string, string>>(existingJson, JsonOptions);
                        if (existing != null)
                        {
                            foreach (var kvp in existing)
                                fileRemarks[kvp.Key] = kvp.Value;
                        }
                    }
                    catch { }
                }

                if (string.IsNullOrEmpty(remark))
                {
                    fileRemarks.Remove(fileName);
                }
                else
                {
                    fileRemarks[fileName] = remark;
                }

                if (fileRemarks.Count == 0)
                {
                    if (File.Exists(remarkFile))
                        File.Delete(remarkFile);
                }
                else
                {
                    var json = JsonSerializer.Serialize(fileRemarks, JsonOptions);
                    File.WriteAllText(remarkFile, json);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Failed to save image remark: {ex.Message}");
            }
        }

        /// <summary>
        /// 递归扫描所有子文件夹的 emoji_remarks.json，移除对应图片文件不存在的条目。
        /// 若清理后字典为空则删除整个 json 文件。
        /// </summary>
        /// <returns>(清理的备注条数, 删除的空备注文件数, 处理失败的文件数)</returns>
        public static async Task<(int orphansRemoved, int filesDeleted, int errors)> CleanupOrphanedRemarks(string rootPath)
        {
            var orphansRemoved = 0;
            var filesDeleted = 0;
            var errors = 0;

            if (!Directory.Exists(rootPath))
                return (0, 0, 0);

            await Task.Run(() =>
            {
                Process(rootPath, ref orphansRemoved, ref filesDeleted, ref errors);
            });

            return (orphansRemoved, filesDeleted, errors);

            static void Process(string directory, ref int removed, ref int deleted, ref int errCount)
            {
                try
                {
                    var remarkFile = Path.Combine(directory, "emoji_remarks.json");
                    if (File.Exists(remarkFile))
                    {
                        try
                        {
                            var json = File.ReadAllText(remarkFile);
                            var existing = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions);

                            if (existing == null || existing.Count == 0)
                            {
                                File.Delete(remarkFile);
                                deleted++;
                            }
                            else
                            {
                                var kept = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var kvp in existing)
                                {
                                    var imgPath = Path.Combine(directory, kvp.Key);
                                    if (File.Exists(imgPath))
                                    {
                                        kept[kvp.Key] = kvp.Value;
                                    }
                                    else
                                    {
                                        removed++;
                                    }
                                }

                                if (kept.Count == 0)
                                {
                                    File.Delete(remarkFile);
                                    deleted++;
                                }
                                else if (kept.Count != existing.Count)
                                {
                                    var newJson = JsonSerializer.Serialize(kept, JsonOptions);
                                    File.WriteAllText(remarkFile, newJson);
                                }
                            }
                        }
                        catch
                        {
                            errCount++;
                        }
                    }

                    foreach (var subdir in Directory.GetDirectories(directory))
                    {
                        Process(subdir, ref removed, ref deleted, ref errCount);
                    }
                }
                catch
                {
                    errCount++;
                }
            }
        }
    }

    public readonly struct ImageCorrectionProgress
    {
        public ImageCorrectionProgress(int processed, int total)
        {
            Processed = processed;
            Total = total;
        }

        public int Processed { get; }
        public int Total { get; }
    }

    public class EmojiFolder
    {
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public List<string> Images { get; set; } = [];
        public List<EmojiFolder> Children { get; set; } = [];
    }

    public class WebMessage
    {
        public string Type { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public List<FileData> Files { get; set; } = [];
        public string TargetPath { get; set; } = string.Empty;
        public double X { get; set; }
        public double Y { get; set; }
        public int RequestId { get; set; }
    }

    public class FileData
    {
        public string Name { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty; // Base64编码的文件内容
    }

    public enum ToastType
    {
        Success,
        Error,
        Info
    }
}
