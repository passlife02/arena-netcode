using System;
using System.Collections.Generic;

namespace Arena.Net
{
    /// <summary>
    /// 在真实 UDP 传输外面套一层「单向延迟 + 丢包」模拟。
    /// 目的是让 ArenaBootstrap 上的 simulateLatencyMs / simulateLossPercent 真能起作用，
    /// 而不是只在本机回环总线里才有效。
    ///
    /// 只推迟「发出」这一侧：两端各套一层，往返就是 2 × latency。
    /// </summary>
    public sealed class SimulatedTransport : ITransport
    {
        private readonly ITransport _inner;
        private readonly Random _rng;
        private readonly List<(double due, byte[] data)> _inFlight = new List<(double, byte[])>();
        private readonly double _latencyMs;
        private readonly double _lossRate;
        private double _clock;

        public int Dropped { get; private set; }
        public int Delivered { get; private set; }
        public int Pending => _inFlight.Count;

        public SimulatedTransport(ITransport inner, int latencyMs, int lossPercent, int seed = 7)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _latencyMs = Math.Max(0, latencyMs);
            _lossRate = Math.Max(0, Math.Min(100, lossPercent)) / 100.0;
            _rng = new Random(seed);
        }

        public bool Passthrough => _latencyMs <= 0 && _lossRate <= 0;

        /// <summary>按帧推进模拟时钟（毫秒）。不推进就永远不会投递。</summary>
        public void Tick(double deltaMs)
        {
            if (deltaMs > 0) _clock += deltaMs;
        }

        public void Send(byte[] data)
        {
            if (data == null) return;
            if (Passthrough) { _inner.Send(data); Delivered++; return; }
            if (_lossRate > 0 && _rng.NextDouble() < _lossRate) { Dropped++; return; }
            _inFlight.Add((_clock + _latencyMs, data));
        }

        public bool TryReceive(out byte[] data)
        {
            if (!Passthrough) Flush();
            return _inner.TryReceive(out data);
        }

        private void Flush()
        {
            for (int i = _inFlight.Count - 1; i >= 0; i--)
            {
                if (_inFlight[i].due > _clock) continue;
                _inner.Send(_inFlight[i].data);
                _inFlight.RemoveAt(i);
                Delivered++;
            }
        }

        public void Dispose() => _inner.Dispose();
    }
}
