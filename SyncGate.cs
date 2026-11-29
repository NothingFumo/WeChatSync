using System.Threading;

namespace WeChatSync
{
    /// <summary>
    /// 同步闸门：暂停/恢复全部后台消费。worker 只依赖这个 interface，
    /// 新增队列无需再各自实现暂停状态。
    /// </summary>
    public sealed class SyncGate
    {
        private readonly ManualResetEventSlim _gate = new ManualResetEventSlim(true);
        private volatile bool _paused;

        public bool IsPaused
        {
            get { return _paused; }
        }

        public void Pause()
        {
            _paused = true;
            _gate.Reset();
        }

        public void Resume()
        {
            _paused = false;
            _gate.Set();
        }

        /// <summary>worker 在处理下一项前等待；恢复后继续。</summary>
        public void Wait(CancellationToken token)
        {
            _gate.Wait(token);
        }
    }
}
