using System;
using System.Collections.Generic;

namespace Arena.Net
{
    /// <summary>
    /// 本机回环枢纽：多个 Link 共享一个虚拟总线，不需要开两个进程也不需要真 socket。
    /// 可以注入固定延迟与丢包，用来验证预测/回滚在弱网下的表现。
    /// </summary>
    public sealed class LoopbackHub
    {
        private readonly List<Link> _links = new List<Link>();
        private readonly Random _rng;
        private double _clock;

        public double LatencyMs = 0;
        public double JitterMs = 0;
        public double LossRate = 0;

        public LoopbackHub(int seed = 1) { _rng = new Random(seed); }

        public ITransport CreateLink()
        {
            var link = new Link(this, _links.Count);
            _links.Add(link);
            return link;
        }

        /// <summary>推进虚拟时间；测试里手动调，Unity 里每帧调。</summary>
        public void Advance(double ms)
        {
            _clock += ms;
            foreach (var l in _links) l.Flush(_clock);
        }

        internal void Route(Link from, byte[] data)
        {
            if (LossRate > 0 && _rng.NextDouble() < LossRate) return;
            double delay = LatencyMs + (JitterMs > 0 ? _rng.NextDouble() * JitterMs : 0);
            foreach (var l in _links)
            {
                if (ReferenceEquals(l, from)) continue;
                l.Enqueue(_clock + delay, data);
            }
        }

        internal sealed class Link : ITransport
        {
            private readonly LoopbackHub _hub;
            private readonly Queue<byte[]> _ready = new Queue<byte[]>();
            private readonly List<(double due, byte[] data)> _inFlight = new List<(double, byte[])>();

            public int Id { get; }

            public Link(LoopbackHub hub, int id) { _hub = hub; Id = id; }

            public void Send(byte[] data) => _hub.Route(this, data);

            public bool TryReceive(out byte[] data)
            {
                if (_ready.Count > 0) { data = _ready.Dequeue(); return true; }
                data = null;
                return false;
            }

            internal void Enqueue(double due, byte[] data) => _inFlight.Add((due, data));

            internal void Flush(double now)
            {
                for (int i = _inFlight.Count - 1; i >= 0; i--)
                {
                    if (_inFlight[i].due > now) continue;
                    _ready.Enqueue(_inFlight[i].data);
                    _inFlight.RemoveAt(i);
                }
            }

            public void Dispose() { }
        }
    }
}
