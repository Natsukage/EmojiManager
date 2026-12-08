using System;
using System.Threading.Tasks;

namespace EmojiManager
{
    /// <summary>
    /// 窗口隐藏时回收内存：页面释放已解码的图片，随后挂起 WebView2，并压缩一次宿主的托管堆。
    /// 唤起时恢复，速度不受影响
    /// </summary>
    public partial class MainWindow
    {
        // 隐藏后等待一会儿再挂起：让页面先处理完释放图片的消息，也避免快速隐藏/唤起时反复挂起
        private static readonly TimeSpan SuspendDelayAfterHide = TimeSpan.FromMilliseconds(1500);
        private const long HostTrimIntervalMs = 15000;

        private int _suspendGeneration;
        private bool _reloadPendingWhileHidden;
        private long _lastHostTrimTick = long.MinValue;

        private void OnWindowShownForMemory()
        {
            _suspendGeneration++; // 取消尚未执行的挂起

            var core = WebView?.CoreWebView2;
            if (core == null)
            {
                return;
            }

            // 显示窗口也会自动恢复，这里显式调用以免页面在第一帧时还处于挂起状态
            if (core.IsSuspended)
            {
                core.Resume();
            }

            _ = PostToPage(new { type = "appVisibility", visible = true });

            if (_reloadPendingWhileHidden)
            {
                _reloadPendingWhileHidden = false;
                QueueEmojiReload();
            }
        }

        private void OnWindowHiddenForMemory()
        {
            if (WebView?.CoreWebView2 is { IsSuspended: false })
            {
                _ = PostToPage(new { type = "appVisibility", visible = false });
            }

            ScheduleSuspendAfterHidden();
        }

        /// <summary>
        /// 隐藏一段时间后再挂起与回收：隐藏通常紧接着自动粘贴，不能让回收拖慢粘贴
        /// </summary>
        private async void ScheduleSuspendAfterHidden()
        {
            var generation = ++_suspendGeneration;
            try
            {
                await Task.Delay(SuspendDelayAfterHide);
                if (generation != _suspendGeneration || _isVisible)
                {
                    return;
                }

                var core = WebView?.CoreWebView2;
                if (core is { IsSuspended: false })
                {
                    // 只有 WebView 不可见时才能挂起；失败只是少回收一些内存，不影响功能
                    await core.TrySuspendAsync();
                }
            }
            catch
            {
                // 挂起失败时保持运行状态
            }

            if (generation == _suspendGeneration && !_isVisible)
            {
                TrimHostMemory();
            }
        }

        /// <summary>
        /// 隐藏且 WebView2 已挂起时，向页面执行脚本会把它唤醒。
        /// 这期间的表情库刷新推迟到下次显示时再做
        /// </summary>
        private bool DeferWhileSuspended()
        {
            if (_isVisible || WebView?.CoreWebView2 is not { IsSuspended: true })
            {
                return false;
            }

            _reloadPendingWhileHidden = true;
            return true;
        }

        /// <summary>
        /// 压缩宿主托管堆（含大对象堆）并把空闲内存还给系统。限制频率，避免频繁隐藏/唤起时反复全量回收
        /// </summary>
        private void TrimHostMemory()
        {
            var now = Environment.TickCount64;
            if (now - _lastHostTrimTick < HostTrimIntervalMs)
            {
                return;
            }

            _lastHostTrimTick = now;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }
}
