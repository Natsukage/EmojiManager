using System;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Interop;

namespace EmojiManager
{
    public partial class App
    {
        private Mutex? _singleInstanceMutex;

        /// <summary>
        /// 以 --hidden 参数启动：只驻留托盘、不弹出窗口（用于开机自启）
        /// </summary>
        public static bool StartHidden { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            StartHidden = e.Args.Any(arg =>
                string.Equals(arg, "--hidden", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-hidden", StringComparison.OrdinalIgnoreCase));

            // 检查是否已有实例在运行
            _singleInstanceMutex = new Mutex(true, "EmojiManager_SingleInstance", out var isNewInstance);

            if (!isNewInstance)
            {
                MessageBox.Show("表情管理器已经在运行中！", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }

            // 设置未处理异常处理
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            DispatcherUnhandledException += OnDispatcherUnhandledException;

            var window = new MainWindow();
            MainWindow = window;

            if (StartHidden)
            {
                // 不显示窗口，但要创建窗口句柄以注册全局热键
                new WindowInteropHelper(window).EnsureHandle();
            }
            else
            {
                window.Show();
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // 释放Mutex
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
            base.OnExit(e);
        }

        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            var ex = e.ExceptionObject as Exception;
            LogError(ex);
        }

        private static void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        {
            LogError(e.Exception);
            e.Handled = true;
        }

        private static void LogError(Exception? ex)
        {
            MessageBox.Show($"发生错误：{ex?.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}