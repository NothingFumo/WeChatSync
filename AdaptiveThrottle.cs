using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace WeChatSync
{
    /// <summary>
    /// 自适应节流：按系统与微信进程负载调节同步节奏。
    ///
    /// 目标（后台静默无痕）：微信活跃 / 系统繁忙时让位（拉长间隔），
    /// 空闲时加速追赶。所有等待带随机抖动，避免固定周期的机器特征。
    /// 通过降低自身进程/线程优先级减少对前台应用的影响。
    /// </summary>
    public sealed class AdaptiveThrottle
    {
        private readonly TimeSpan _minDelay;
        private readonly TimeSpan _maxDelay;
        private readonly Random _random = new Random();
        private DateTime _lastSampleUtc = DateTime.UtcNow;
        private TimeSpan _lastWeixinCpu = TimeSpan.Zero;
        private double _lastLoad = 0;

        public AdaptiveThrottle(TimeSpan minDelay, TimeSpan maxDelay)
        {
            _minDelay = minDelay;
            _maxDelay = maxDelay;
            TryLowerSelfPriority();
        }

        /// <summary>最近一次采样的负载系数（0 空闲 ~ 1 繁忙）。</summary>
        public double LastLoad
        {
            get { return _lastLoad; }
        }

        /// <summary>
        /// 依据当前负载休眠：负载越高等待越久（min ~ max 之间），并附随机抖动。
        /// </summary>
        public void Pace(CancellationToken token)
        {
            var delay = NextDelay();
            if (delay <= TimeSpan.Zero)
            {
                return;
            }
            try
            {
                Task.Delay(delay, token).Wait(token);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 忽略等待异常：节流失败不应中断同步
            }
        }

        public TimeSpan NextDelay()
        {
            var load = SampleLoad();
            var span = (_maxDelay - _minDelay).TotalMilliseconds;
            var baseMs = _minDelay.TotalMilliseconds + span * load;
            // ±30% 抖动，避免固定节奏被识别
            var jitter = (_random.NextDouble() - 0.5) * 0.6;
            var ms = baseMs * (1 + jitter);
            if (ms < 0) ms = 0;
            return TimeSpan.FromMilliseconds(ms);
        }

        /// <summary>采样微信进程 CPU 占用（相对单核百分比）；不可用时返回 0。</summary>
        private double SampleLoad()
        {
            try
            {
                var now = DateTime.UtcNow;
                var elapsed = (now - _lastSampleUtc).TotalMilliseconds;
                if (elapsed < 500)
                {
                    return _lastLoad;
                }
                _lastSampleUtc = now;

                var processes = Process.GetProcessesByName("Weixin");
                double busy = 0;
                var found = false;
                foreach (var process in processes)
                {
                    try
                    {
                        var cpu = process.TotalProcessorTime;
                        busy += Math.Max(0, (cpu - _lastWeixinCpu).TotalMilliseconds);
                        _lastWeixinCpu = cpu;
                        found = true;
                    }
                    catch
                    {
                        // 进程退出/权限：忽略
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
                if (!found)
                {
                    _lastWeixinCpu = TimeSpan.Zero;
                    _lastLoad = 0;
                    return 0;
                }
                // 单核百分比：busy / elapsed
                var load = busy / elapsed;
                if (load < 0) load = 0;
                if (load > 1) load = 1;
                // 低负载区平滑：<20% 视为空闲
                if (load < 0.2) load = 0;
                _lastLoad = load;
                return load;
            }
            catch
            {
                _lastLoad = 0;
                return 0;
            }
        }

        /// <summary>降低自身进程与当前线程优先级（静默让位前台）。</summary>
        private static void TryLowerSelfPriority()
        {
            try
            {
                using (var current = Process.GetCurrentProcess())
                {
                    current.PriorityClass = ProcessPriorityClass.BelowNormal;
                }
            }
            catch
            {
                // 权限或平台限制：忽略
            }
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            }
            catch
            {
                // 忽略
            }
        }
    }
}
