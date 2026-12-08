using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Interop;

namespace EmojiManager
{
    /// <summary>
    /// 点击表情后的自动粘贴：记录唤起前的目标窗口，复制后把焦点还给它并发送 Ctrl+V
    /// </summary>
    public partial class MainWindow
    {
        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool IsWindow(IntPtr hWnd);

        // 最小化的窗口 IsWindowVisible 仍为 true，只有隐藏的窗口才是 false，
        // 所以用它过滤残留窗口不会影响「目标最小化 → 恢复并粘贴」
        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool IsWindowVisible(IntPtr hWnd);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool IsIconic(IntPtr hWnd);

        // 方法名与本类的 ShowWindow() 重名，改名后必须用 EntryPoint 指向真实导出名，
        // 否则运行时找不到入口点，异常被吞掉后粘贴会静默失败
        [LibraryImport("user32.dll", EntryPoint = "ShowWindow")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool ShowWindowNative(IntPtr hWnd, int nCmdShow);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool BringWindowToTop(IntPtr hWnd);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

        [LibraryImport("user32.dll", EntryPoint = "GetClassNameW", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int GetClassName(IntPtr hWnd, char[] lpClassName, int nMaxCount);

        // 只在 AttachThreadInput 有效期间调用才生效
        [LibraryImport("user32.dll")]
        private static partial IntPtr SetFocus(IntPtr hWnd);

        [LibraryImport("user32.dll", EntryPoint = "GetGUIThreadInfo")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetGuiThreadInfo(uint idThread, ref GuiThreadInfo lpgui);

        [LibraryImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool IsChild(IntPtr hWndParent, IntPtr hWnd);

        [LibraryImport("kernel32.dll")]
        private static partial uint GetCurrentThreadId();

        [LibraryImport("kernel32.dll", SetLastError = true)]
        private static partial IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

        [LibraryImport("kernel32.dll", SetLastError = true, EntryPoint = "QueryFullProcessImageNameW", StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, char[] lpExeName, ref uint lpdwSize);

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            public int cbSize;
            public uint flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public Rect rcCaret;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [LibraryImport("user32.dll", SetLastError = true)]
        private static partial uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

        [LibraryImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
        private static partial uint MapVirtualKey(uint uCode, uint uMapType);

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint type;
            public InputUnion u;
        }

        // 联合体必须包含最大的成员 MOUSEINPUT，否则 cbSize 与系统期望不符，SendInput 会直接失败
        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public MouseInput mi;
            [FieldOffset(0)] public KeybdInput ki;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeybdInput
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        private const uint InputKeyboard = 1;
        private const uint KeyeventfKeyup = 0x0002;
        private const uint MapvkVkToVsc = 0;

        // 目标窗口刚被激活时，QQNT（Chromium）把焦点交给输入框、输入法切换输入上下文都是异步完成的，
        // 立即发送按键会让 Ctrl 和 V 落在切换前后的不同上下文里，输入法把 V 当作普通字母输入
        private const int FocusSettleDelayMs = 40;

        // Ctrl 按下后稍等再按 V，确保输入法先处理完 Ctrl，再收到 V 时能识别为组合键而放行
        private const int CtrlToVDelayMs = 15;

        private const int SwRestore = 9;
        private const uint ProcessQueryLimitedInformation = 0x1000;

        // 列表写成 "QQ" 这类宽泛关键字时，避免误向 QQ 音乐/QQ 浏览器粘贴
        private static readonly string[] BuiltInExcludedProcesses = ["qqmusic", "qqbrowser"];

        private bool _pasteFlowRunning;          // 粘贴流程进行中（钉住时快速连点的重入保护）
        private int _foregroundSampleGeneration; // 唤起补采样的代号，新的唤起使旧采样作废

        // 复制代号：每次复制递增；发送 Ctrl+V 时记下当时的代号；
        // 流程进行中到达的新请求记为排队代号，收尾时若最新一张还没粘出去就补发一次，
        // 保证粘出的内容就是剪贴板里的最新内容
        private long _copyGeneration;
        private long _queuedPasteGeneration;
        private long _pastedGeneration;

        /// <summary>
        /// 还原焦点并自动粘贴（点击表情复制后调用）：
        /// 1. 前台已是记录的目标进程 → 立即发送；
        /// 2. 否则强制激活记录的目标窗口，最多等 200ms 确认前台进程后发送，前台被其他进程占据则中止；
        /// 3. 没有记录时等待系统自然交还焦点，交还给目标列表内的进程才发送。
        /// 每条路径发送前都再等焦点落稳并复核前台进程。未配置目标进程或校验失败时只复制不粘贴
        /// </summary>
        private async void RestoreFocusAndPaste()
        {
            if (_pasteFlowRunning)
            {
                // 上一轮还没结束，记下代号由它收尾时补发，不直接丢弃
                _queuedPasteGeneration = _copyGeneration;
                return;
            }

            if (_settings.PasteTargetProcesses.Count == 0)
            {
                return;
            }

            _pasteFlowRunning = true;
            var myGeneration = _copyGeneration;
            try
            {
                var selfHandle = new WindowInteropHelper(this).Handle;
                var preferred = IsUsableTargetWindow(_lastActiveWindow) ? _lastActiveWindow : IntPtr.Zero;

                // 记录的目标窗口不在粘贴列表内 → 只复制
                if (preferred != IntPtr.Zero && !IsPasteTargetWindow(preferred))
                {
                    return;
                }

                if (preferred != IntPtr.Zero)
                {
                    var expectedProcess = GetWindowProcessName(preferred);

                    // 1) 系统已把焦点交还给目标进程
                    var foregroundNow = GetForegroundWindow();
                    if (foregroundNow != IntPtr.Zero && foregroundNow != selfHandle && !IsShellWindow(foregroundNow) &&
                        string.Equals(GetWindowProcessName(foregroundNow), expectedProcess, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!IsKeyboardFocusIn(preferred))
                        {
                            ForceActivateWindow(preferred);
                        }

                        // 前台通常是刚因隐藏本窗口才交还给目标的，同样要等焦点落稳
                        if (await WaitForFocusSettledAsync(expectedProcess, selfHandle) && !IsStalePaste(myGeneration))
                        {
                            await SendCtrlVAsync();
                        }
                        return;
                    }

                    // 2) 主动拉回目标窗口，确认前台进程后再发送
                    var foregroundMatched = false;
                    ForceActivateWindow(preferred);
                    for (var attempt = 0; attempt < 20; attempt++)
                    {
                        await Task.Delay(10);
                        var foreground = GetForegroundWindow();
                        if (foreground == IntPtr.Zero || foreground == selfHandle || IsShellWindow(foreground))
                        {
                            continue;
                        }
                        if (!string.Equals(GetWindowProcessName(foreground), expectedProcess, StringComparison.OrdinalIgnoreCase))
                        {
                            return; // 前台被其他进程占据，中止以免粘错窗口
                        }

                        foregroundMatched = true;
                        if (IsKeyboardFocusIn(preferred))
                        {
                            break;
                        }

                        // 前台已是目标进程但键盘焦点还没落地，再强制一次
                        ForceActivateWindow(preferred);
                    }

                    // 焦点归属的查询在部分场景不可靠，所以焦点未确认时仍然发送，只在前台进程不符时中止
                    if (foregroundMatched &&
                        await WaitForFocusSettledAsync(expectedProcess, selfHandle) &&
                        !IsStalePaste(myGeneration))
                    {
                        await SendCtrlVAsync();
                    }
                    return;
                }

                // 3) 没有记录的目标窗口：等待系统自然交还焦点
                for (var attempt = 0; attempt < 25; attempt++)
                {
                    await Task.Delay(20);
                    var foreground = GetForegroundWindow();
                    if (foreground == IntPtr.Zero || foreground == selfHandle || IsShellWindow(foreground))
                    {
                        continue;
                    }
                    if (!IsPasteTargetWindow(foreground))
                    {
                        return; // 焦点交还给了非目标应用
                    }

                    if (!IsKeyboardFocusIn(foreground))
                    {
                        ForceActivateWindow(foreground);
                    }
                    if (await WaitForFocusSettledAsync(GetWindowProcessName(foreground), selfHandle) &&
                        !IsStalePaste(myGeneration))
                    {
                        await SendCtrlVAsync();
                    }
                    return;
                }
            }
            catch
            {
                // 粘贴流程出错时退化为只复制
            }
            finally
            {
                _pasteFlowRunning = false;

                // 流程进行中到达了更新的复制请求，且它的内容还没粘出去 → 再走一轮
                var pending = _queuedPasteGeneration;
                _queuedPasteGeneration = 0;
                if (pending > _pastedGeneration && pending > myGeneration)
                {
                    RestoreFocusAndPaste();
                }
            }
        }

        /// <summary>
        /// 本轮要粘贴的内容是否已被更新的复制请求取代；是则跳过，由最新的请求统一粘贴
        /// </summary>
        private bool IsStalePaste(long myGeneration) => _copyGeneration != myGeneration;

        /// <summary>
        /// 等待目标窗口内部的焦点与输入法上下文切换完成，再确认前台仍是目标进程
        /// </summary>
        private static async Task<bool> WaitForFocusSettledAsync(string expectedProcess, IntPtr selfHandle)
        {
            await Task.Delay(FocusSettleDelayMs);

            var foreground = GetForegroundWindow();
            return foreground != IntPtr.Zero && foreground != selfHandle && expectedProcess.Length > 0 &&
                   string.Equals(GetWindowProcessName(foreground), expectedProcess, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 发送 Ctrl+V：用 SendInput 批量注入并带上扫描码（与真实按键一致），
        /// Ctrl 按下后间隔片刻再发送 V，无论中途是否出错都保证 Ctrl 被抬起，避免残留按下状态
        /// </summary>
        private async Task SendCtrlVAsync()
        {
            var ctrlScan = (ushort)MapVirtualKey(VkControl, MapvkVkToVsc);
            var vScan = (ushort)MapVirtualKey(VkV, MapvkVkToVsc);

            if (SendKeys(KeyInput(VkControl, ctrlScan, false)) == 0)
            {
                return; // 注入被拒绝（如目标以管理员权限运行），Ctrl 并未按下
            }

            var completed = false;
            try
            {
                await Task.Delay(CtrlToVDelayMs);

                // 延迟期间可能已复制了更新的表情，按发送 V 这一刻的剪贴板内容记录代号
                _pastedGeneration = _copyGeneration;
                completed = SendKeys(
                    KeyInput(VkV, vScan, false),
                    KeyInput(VkV, vScan, true),
                    KeyInput(VkControl, ctrlScan, true)) == 3;
            }
            finally
            {
                if (!completed)
                {
                    SendKeys(KeyInput(VkV, vScan, true), KeyInput(VkControl, ctrlScan, true));
                }
            }
        }

        private static uint SendKeys(params Input[] inputs)
        {
            return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        }

        private static Input KeyInput(ushort virtualKey, ushort scanCode, bool keyUp)
        {
            return new Input
            {
                type = InputKeyboard,
                u = new InputUnion
                {
                    ki = new KeybdInput
                    {
                        wVk = virtualKey,
                        wScan = scanCode,
                        dwFlags = keyUp ? KeyeventfKeyup : 0
                    }
                }
            };
        }

        /// <summary>
        /// 唤起时记录前台窗口作为粘贴目标。前台是自身或任务栏/桌面时，
        /// 若原有记录已失效，则在 250ms 内快速补采样，捕获真正的上一个应用窗口
        /// </summary>
        private void RecordForegroundWindowOnShow()
        {
            var selfHandle = new WindowInteropHelper(this).Handle;
            var foreground = GetForegroundWindow();
            if (foreground != selfHandle && IsUsableTargetWindow(foreground))
            {
                _lastActiveWindow = foreground;
                return;
            }

            // 原有记录仍有效时保留（例如钉住后再次唤起）
            if (!IsUsableTargetWindow(_lastActiveWindow))
            {
                _lastActiveWindow = IntPtr.Zero;
                SampleForegroundWindowAsync(selfHandle, ++_foregroundSampleGeneration);
            }
        }

        private async void SampleForegroundWindowAsync(IntPtr selfHandle, int generation)
        {
            try
            {
                var deadline = Environment.TickCount64 + 250;
                while (Environment.TickCount64 < deadline)
                {
                    await Task.Delay(25);
                    if (generation != _foregroundSampleGeneration)
                    {
                        return;
                    }

                    var foreground = GetForegroundWindow();
                    if (foreground != selfHandle && IsUsableTargetWindow(foreground))
                    {
                        _lastActiveWindow = foreground;
                        return;
                    }
                }
            }
            catch
            {
                // 采样失败时保留原有记录
            }
        }

        private static string NormalizeProcessName(string name)
        {
            var value = name.Trim().ToLowerInvariant();
            return value.EndsWith(".exe") ? value[..^4] : value;
        }

        /// <summary>
        /// 窗口能否作为粘贴目标：进程名包含目标列表中的某一项（忽略大小写与 .exe 后缀），且不在内置排除项中
        /// </summary>
        private bool IsPasteTargetWindow(IntPtr hWnd)
        {
            var processName = NormalizeProcessName(GetWindowProcessName(hWnd));
            if (processName.Length == 0 || BuiltInExcludedProcesses.Any(processName.Contains))
            {
                return false;
            }

            return _settings.PasteTargetProcesses.Any(entry =>
            {
                var normalizedEntry = NormalizeProcessName(entry);
                return normalizedEntry.Length > 0 && processName.Contains(normalizedEntry);
            });
        }

        /// <summary>
        /// 取窗口所属进程的可执行文件名（小写）。用受限查询权限，对更高权限的进程也能查到
        /// </summary>
        private static string GetWindowProcessName(IntPtr hWnd)
        {
            try
            {
                GetWindowThreadProcessId(hWnd, out var processId);
                if (processId == 0)
                {
                    return string.Empty;
                }

                var process = OpenProcess(ProcessQueryLimitedInformation, false, processId);
                if (process == IntPtr.Zero)
                {
                    return string.Empty;
                }

                try
                {
                    var name = new char[1024];
                    var size = (uint)name.Length;
                    if (!QueryFullProcessImageName(process, 0, name, ref size) || size == 0)
                    {
                        return string.Empty;
                    }

                    return Path.GetFileName(new string(name, 0, (int)size)).ToLowerInvariant();
                }
                finally
                {
                    CloseHandle(process);
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// 任务栏与桌面窗口：从任务栏唤起时焦点会短暂落在它们上面，不能作为粘贴目标
        /// </summary>
        private static bool IsShellWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero)
            {
                return false;
            }

            var className = new char[64];
            var length = GetClassName(hWnd, className, className.Length);
            var classNameString = length > 0 ? new string(className, 0, length) : string.Empty;
            return classNameString is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW";
        }

        /// <summary>
        /// 能否记录为粘贴目标：真实存在、可见、不是任务栏/桌面。
        /// 已关闭对话框的残留句柄仍然有效但不可见，向它粘贴等于按键丢失
        /// </summary>
        private static bool IsUsableTargetWindow(IntPtr hWnd)
        {
            return hWnd != IntPtr.Zero && IsWindow(hWnd) && IsWindowVisible(hWnd) && !IsShellWindow(hWnd);
        }

        /// <summary>
        /// 强制把窗口激活到前台并落地键盘焦点。附加线程输入队列以绕过前台锁定
        /// （焦点在任务栏上时直接 SetForegroundWindow 会失败）
        /// </summary>
        private static void ForceActivateWindow(IntPtr hwnd)
        {
            if (!IsUsableTargetWindow(hwnd))
            {
                return;
            }

            if (IsIconic(hwnd))
            {
                ShowWindowNative(hwnd, SwRestore);
            }

            var currentThread = GetCurrentThreadId();
            var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
            var targetThread = GetWindowThreadProcessId(hwnd, out _);

            var attachedForeground = false;
            var attachedTarget = false;
            if (foregroundThread != 0 && foregroundThread != currentThread)
            {
                attachedForeground = AttachThreadInput(currentThread, foregroundThread, true);
            }
            if (targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread)
            {
                attachedTarget = AttachThreadInput(currentThread, targetThread, true);
            }

            SetForegroundWindow(hwnd);
            BringWindowToTop(hwnd);
            // SetForegroundWindow 只改变活动窗口，键盘焦点可能仍在别处，导致按键送不到输入框
            SetFocus(hwnd);

            if (attachedForeground)
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }
            if (attachedTarget)
            {
                AttachThreadInput(currentThread, targetThread, false);
            }
        }

        /// <summary>
        /// 目标线程的键盘焦点是否落在该窗口或其子窗口内（输入框通常是子控件）
        /// </summary>
        private static bool IsKeyboardFocusIn(IntPtr expectedRoot)
        {
            if (expectedRoot == IntPtr.Zero)
            {
                return false;
            }

            var threadId = GetWindowThreadProcessId(expectedRoot, out _);
            if (threadId == 0)
            {
                return false;
            }

            var info = new GuiThreadInfo { cbSize = Marshal.SizeOf<GuiThreadInfo>() };
            if (!GetGuiThreadInfo(threadId, ref info) || info.hwndFocus == IntPtr.Zero)
            {
                return false;
            }

            return info.hwndFocus == expectedRoot || IsChild(expectedRoot, info.hwndFocus);
        }
    }
}
