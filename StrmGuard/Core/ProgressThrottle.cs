using System;

namespace StrmGuard.Core
{
    /// <summary>
    /// 进度上报节流器。
    ///
    /// Emby 的计划任务每 Report 一次都会走一遍进度 UI 的通知链，任务里按条目循环上报
    /// （一个库上万条 strm）时，大部分上报对用户毫无区别，纯属白烧。
    /// 这里限两个条件：距上次不足 <c>minIntervalMs</c>、并且变化不到 2 个百分点就丢掉；
    /// 100% 永远放行 —— 完成态必须显示。
    /// </summary>
    public sealed class ProgressThrottle : IProgress<double>
    {
        private readonly IProgress<double> _inner;
        private readonly long _minIntervalTicks;
        private readonly object _sync = new object();

        private long _lastTicks;
        private double _lastValue = -1;

        public ProgressThrottle(IProgress<double> inner, int minIntervalMs = 400)
        {
            _inner = inner;
            _minIntervalTicks = Math.Max(0, minIntervalMs) * TimeSpan.TicksPerMillisecond;
        }

        /// <summary>包一层；inner 为空时原样返回 null，调用方不必判空。</summary>
        public static IProgress<double> Wrap(IProgress<double> inner, int minIntervalMs = 400)
        {
            if (inner == null)
            {
                return null;
            }

            var existing = inner as ProgressThrottle;
            return existing ?? new ProgressThrottle(inner, minIntervalMs);
        }

        public void Report(double value)
        {
            lock (_sync)
            {
                if (value < 100 && _lastValue >= 0 &&
                    DateTime.UtcNow.Ticks - _lastTicks < _minIntervalTicks &&
                    Math.Abs(value - _lastValue) < 2)
                {
                    return;
                }

                _lastTicks = DateTime.UtcNow.Ticks;
                _lastValue = value;
            }

            var target = _inner;
            if (target != null)
            {
                target.Report(value);
            }
        }
    }
}
