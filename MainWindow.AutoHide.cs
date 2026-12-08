using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace EmojiManager
{
    /// <summary>
    /// 失焦自动隐藏：失焦后不立即隐藏，而是周期判定用户是否还要操作本窗口
    /// （正在从别的窗口拖图片过来、指针还在窗口内、本次显示已拖入过图片）
    /// </summary>
    public partial class MainWindow
    {
        // GetCursorPos 与 GetWindowRect 都返回物理像素，无需做 DPI 换算
        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            public int X;
            public int Y;
        }

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetCursorPos(out Point lpPoint);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

        // 拖拽源在别的进程里，本进程收不到它的鼠标消息，只能读左键的物理状态
        [LibraryImport("user32.dll")]
        private static partial short GetAsyncKeyState(int vKey);

        private const int VkLButton = 0x01;

        private static readonly TimeSpan AutoHideWatchdogInterval = TimeSpan.FromMilliseconds(120);

        private DispatcherTimer? _autoHideWatchdog;

        // 拖拽期间的临时置顶：只改 Topmost，不写入钉住设置，隐藏或重新获得焦点时还原
        private bool _temporaryTopmost;

        // 本次显示期间已成功拖入过图片：之后指针离开窗口也不自动隐藏，直到显式隐藏
        private bool _keepVisibleAfterDrop;

        private void Window_Deactivated(object sender, EventArgs e)
        {
            SaveWindowState();

            // 如果钉住了，不自动隐藏
            if (_isPinned)
                return;

            StartAutoHideWatchdog();
        }

        private void StartAutoHideWatchdog()
        {
            if (_autoHideWatchdog == null)
            {
                _autoHideWatchdog = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = AutoHideWatchdogInterval
                };
                _autoHideWatchdog.Tick += AutoHideWatchdog_Tick;
            }

            // 每次失焦重新计时
            _autoHideWatchdog.Stop();
            _autoHideWatchdog.Start();
        }

        private void AutoHideWatchdog_Tick(object? sender, EventArgs e)
        {
            // 已隐藏、重新获得焦点或已被钉住
            if (!_isVisible || IsActive || _isPinned)
            {
                _autoHideWatchdog?.Stop();
                RestoreTemporaryTopmost();
                return;
            }

            // 正在拖拽：保持显示并临时置顶。源窗口最大化时会盖住本窗口，
            // 而拖放按 Z 序找目标，被盖住时图片会落回源窗口
            if (IsLeftButtonDown())
            {
                SetTemporaryTopmost();
                return;
            }

            // 指针还在窗口内，或本次显示已拖入过图片：保持显示，但不置顶，以免挡住其他程序
            if (IsCursorInsideWindow() || _keepVisibleAfterDrop)
            {
                RestoreTemporaryTopmost();
                return;
            }

            _autoHideWatchdog?.Stop();
            RestoreTemporaryTopmost();
            HideWindow();
        }

        private static bool IsLeftButtonDown() => (GetAsyncKeyState(VkLButton) & 0x8000) != 0;

        private bool IsCursorInsideWindow()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            return hwnd != IntPtr.Zero
                && GetCursorPos(out var cursor)
                && GetWindowRect(hwnd, out var window)
                && cursor.X >= window.Left && cursor.X < window.Right
                && cursor.Y >= window.Top && cursor.Y < window.Bottom;
        }

        private void SetTemporaryTopmost()
        {
            if (_temporaryTopmost)
                return;

            _temporaryTopmost = true;
            Topmost = true;
        }

        private void RestoreTemporaryTopmost()
        {
            if (!_temporaryTopmost)
                return;

            _temporaryTopmost = false;
            Topmost = _isPinned;
        }
    }
}
