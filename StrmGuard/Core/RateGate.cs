using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace StrmGuard.Core
{
    /// <summary>
    /// 滑动窗口限速器（每分钟最多 N 次）。
    ///
    /// 为什么不用「每条固定 sleep 60000/N 毫秒」：
    ///   固定 sleep 是「匀速串行」的假设，一旦循环改成并发，每条都 sleep 一遍
    ///   就等于把总时长又拉回串行；而且缓存命中的条目根本不该占用配额。
    ///   滑动窗口只在「真的要发请求」的那一次消耗一个令牌，没配额才算等待，
    ///   并发下共享同一个窗口，总量仍然被压住（0.1.29 起刮削跑并发靠它兜底）。
    /// </summary>
    public sealed class RateGate
    {
        private readonly object _sync = new object();
        private readonly Queue<long> _stamps = new Queue<long>();
        private readonly int _perMinute;

        public RateGate(int perMinute)
        {
            _perMinute = perMinute < 1 ? 1 : perMinute;
        }

        public int PerMinute
        {
            get { return _perMinute; }
        }

        /// <summary>窗口内还有配额就立刻返回，否则等到最早那次记录滑出窗口。</summary>
        public async Task WaitAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                int waitMs;

                lock (_sync)
                {
                    var now = DateTime.UtcNow.Ticks;

                    // 丢掉 60 秒之前的记录
                    while (_stamps.Count > 0 && now - _stamps.Peek() >= TimeSpan.TicksPerMinute)
                    {
                        _stamps.Dequeue();
                    }

                    if (_stamps.Count < _perMinute)
                    {
                        _stamps.Enqueue(now);
                        return;
                    }

                    var oldest = _stamps.Peek();
                    var releaseAt = oldest + TimeSpan.TicksPerMinute;
                    waitMs = (int)Math.Ceiling(new TimeSpan(releaseAt - now).TotalMilliseconds);
                }

                if (waitMs < 1)
                {
                    waitMs = 1;
                }

                await Task.Delay(waitMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
