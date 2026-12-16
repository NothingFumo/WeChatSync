using System;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync.RowSync
{
    /// <summary>时钟 seam：调度等待与重试延迟可替换，单元测试可注入 fake。</summary>
    internal interface ISyncClock
    {
        DateTime Now { get; }
        bool Wait(TimeSpan duration, CancellationToken token);
        Task DelayAsync(TimeSpan duration, CancellationToken token);
    }

    internal sealed class SystemSyncClock : ISyncClock
    {
        public DateTime Now => DateTime.Now;

        public bool Wait(TimeSpan duration, CancellationToken token)
        {
            if (token.IsCancellationRequested) return false;
            return !token.WaitHandle.WaitOne(duration);
        }

        public Task DelayAsync(TimeSpan duration, CancellationToken token)
        {
            return Task.Delay(duration, token);
        }
    }

    /// <summary>
    /// 调度 module：只回答“何时触发”（当日优先重读 / 小表周期重读）。
    /// 读什么与怎么读是调用方传入的回调；时钟由构造参数注入。
    /// </summary>
    internal sealed class SyncScheduler
    {
        private static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(30);
        private readonly ISyncClock _clock;
        private readonly Func<bool> _hasKeys;
        private readonly Action _requestReconcile;
        private readonly Action _requestToday;
        private readonly CancellationToken _token;
        private Thread _todayThread;
        private Thread _reconcileThread;

        public SyncScheduler(
            ISyncClock clock,
            Func<bool> hasKeys,
            Action requestReconcile,
            Action requestToday,
            CancellationToken token)
        {
            _clock = clock;
            _hasKeys = hasKeys;
            _requestReconcile = requestReconcile;
            _requestToday = requestToday;
            _token = token;
        }

        public void Start()
        {
            _todayThread = new Thread(TodayLoop) { IsBackground = true, Name = "TodayPrioritySync" };
            _todayThread.Start();
            _reconcileThread = new Thread(ReconcileLoop) { IsBackground = true, Name = "SmallTableReconcile" };
            _reconcileThread.Start();
        }

        private bool WaitForKeys()
        {
            while (!_token.IsCancellationRequested)
            {
                try
                {
                    if (_hasKeys()) return true;
                }
                catch
                {
                }
                if (!_clock.Wait(TimeSpan.FromSeconds(5), _token)) return false;
            }
            return false;
        }

        private void ReconcileLoop()
        {
            if (!WaitForKeys()) return;
            while (!_token.IsCancellationRequested)
            {
                try
                {
                    _requestReconcile();
                }
                catch
                {
                }
                if (!_clock.Wait(ReconcileInterval, _token)) return;
            }
        }

        private void TodayLoop()
        {
            if (!WaitForKeys()) return;
            while (!_token.IsCancellationRequested)
            {
                try
                {
                    _requestToday();
                }
                catch
                {
                }
                var now = _clock.Now;
                var next = now.Date.AddDays(1).AddMinutes(1) - now;
                if (next < TimeSpan.FromMinutes(1)) next = TimeSpan.FromMinutes(1);
                if (!_clock.Wait(next, _token)) return;
            }
        }
    }
}
