using System;
using System.Collections.Generic;
using Arena.Game;

namespace Arena.Net
{
    /// <summary>服务器：唯一权威。20Hz 固定 tick，输入与 tick 同频，每 tick 广播一次快照。</summary>
    public sealed class NetServer
    {
        public const float TickDt = 0.05f;

        /// <summary>每个玩家最多缓存多少帧待消费输入（够扛住 1 秒抖动）。</summary>
        private const int BufferSize = 64;

        private readonly ITransport _transport;
        private readonly ArenaSim _sim = new ArenaSim();
        private readonly InputState[] _inputs = new InputState[2];

        // 输入缓冲：收到的输入先进缓冲，每个 tick 只消费「该消费的那一帧」
        private readonly Dictionary<uint, InputState>[] _buffered =
        {
            new Dictionary<uint, InputState>(BufferSize),
            new Dictionary<uint, InputState>(BufferSize),
        };
        private readonly uint[] _nextSeq = new uint[2];
        private readonly uint[] _appliedSeq = new uint[2];
        private readonly int[] _rewind = new int[2];

        /// <summary>命中回滚开关：关掉就是"服务器按当前帧判定"的朴素实现。</summary>
        public bool LagCompensation { get; set; } = true;
        public int LastRewindTicks => _sim.LastRewindTicks;
        public int Hits => _sim.DamageEvents;

        public int TicksSent { get; private set; }
        public int PacketsIn { get; private set; }
        /// <summary>收到过但序号跳号的次数（有输入彻底没到）。</summary>
        public int InputGaps { get; private set; }
        /// <summary>到点时该帧还没到、只能用上一帧顶替的 tick 数——这才是「真缺输入」。</summary>
        public int StarvedTicks { get; private set; }
        public ArenaSim Sim => _sim;

        public NetServer(ITransport transport)
        {
            _transport = transport;
            _sim.Reset();
        }

        /// <summary>收包：Hello 回 Welcome，Input 逐帧塞进缓冲。</summary>
        public void Pump()
        {
            while (_transport.TryReceive(out var data))
            {
                if (data == null || data.Length == 0) continue;
                PacketsIn++;
                var type = (PacketType)data[0];
                if (type == PacketType.Hello)
                {
                    _transport.Send(Wire.BuildWelcome(0));
                }
                else if (type == PacketType.Input)
                {
                    var (playerId, frames) = Wire.ReadInputFrames(data);
                    for (int i = 0; i < frames.Length; i++) ApplyInput(playerId, frames[i]);
                }
            }
        }

        public void ApplyInput(byte playerId, in InputState input)
        {
            if (playerId > 1) return;
            if (input.Seq <= _appliedSeq[playerId]) return;   // 乱序/重复包直接丢
            if (_appliedSeq[playerId] != 0 && input.Seq > _appliedSeq[playerId] + 1) InputGaps++;
            _appliedSeq[playerId] = input.Seq;

            var buf = _buffered[playerId];
            buf[input.Seq] = input;
            if (buf.Count > BufferSize + 8) Prune(playerId);
        }

        /// <summary>丢掉已经被消费过、或者落后太多的帧。</summary>
        private void Prune(byte playerId)
        {
            var buf = _buffered[playerId];
            uint floor = _nextSeq[playerId];
            var stale = new List<uint>();
            foreach (var key in buf.Keys)
            {
                if (key < floor) stale.Add(key);
            }
            foreach (var key in stale) buf.Remove(key);
        }

        /// <summary>推进一个 tick 并广播快照。</summary>
        public void Tick()
        {
            for (byte p = 0; p < 2; p++)
            {
                var buf = _buffered[p];
                if (buf.Count == 0)
                {
                    StarvedTicks++;
                    continue;           // 一次输入都没来过：沿用初始输入
                }

                if (_nextSeq[p] == 0)
                {
                    uint min = uint.MaxValue;
                    foreach (var key in buf.Keys) if (key < min) min = key;
                    _nextSeq[p] = min;
                }

                if (buf.TryGetValue(_nextSeq[p], out var input))
                {
                    buf.Remove(_nextSeq[p]);
                    _inputs[p] = input;
                    _rewind[p] = LagCompensation
                        ? (int)Math.Round(Math.Clamp(input.ViewLagMs, 0f, 1000f) / (TickDt * 1000f))
                        : 0;
                    _nextSeq[p]++;
                }
                else
                {
                    StarvedTicks++;     // 这一帧没到：用上一帧顶一次，等它到了再补
                }
            }

            _sim.Step(_inputs, TickDt, _rewind);
            for (int i = 0; i < 2; i++)
            {
                _sim.Fighters[i].AckSeq = _nextSeq[i] == 0 ? 0 : _nextSeq[i] - 1;
            }
            _transport.Send(Wire.BuildSnapshot(_sim.ToSnapshot()));
            TicksSent++;
        }
    }

    /// <summary>客户端：本地预测 + 快照回滚重放（reconciliation）+ 远端插值。</summary>
    public sealed class NetClient
    {
        private readonly ITransport _transport;
        private readonly ArenaSim _predicted = new ArenaSim();
        private readonly Queue<InputState> _pending = new Queue<InputState>();
        private readonly Queue<(double t, Vec2 pos)> _remote = new Queue<(double, Vec2)>();

        private readonly Dictionary<uint, double> _sentAt = new Dictionary<uint, double>();
        private readonly List<InputState> _recent = new List<InputState>(Wire.InputRedundancy + 1);
        private uint _seq;
        private double _accum;
        private double _clock;
        private InputState[] _pair = new InputState[2];

        public byte ClientId { get; }
        public int Snapshots { get; private set; }
        public int Corrections { get; private set; }
        public double TotalCorrection { get; private set; }
        public double AvgCorrection => Corrections > 0 ? TotalCorrection / Corrections : 0;
        public int PendingInputs => _pending.Count;
        public double InterpolationDelayMs { get; set; } = 100;
        /// <summary>平滑后的往返时延（毫秒）。</summary>
        public double RttMs { get; private set; } = 60;
        /// <summary>客户端看到的世界比服务器落后多少：RTT/2 + 插值延迟。</summary>
        public float ViewLagMs => (float)(RttMs * 0.5 + InterpolationDelayMs);
        public Vec2 LocalPos => _predicted.Fighters[ClientId].Pos;
        public byte LocalHp => _predicted.Fighters[ClientId].Hp;
        public Vec2 RemotePos { get; private set; }
        public byte RemoteHp { get; private set; }
        public int BulletCount => _predicted.Bullets.Count;
        public ArenaSim Predicted => _predicted;

        public NetClient(ITransport transport, byte clientId)
        {
            _transport = transport;
            ClientId = clientId;
            _predicted.Reset();
        }

        public void SendHello() => _transport.Send(Wire.BuildHello());

        /// <summary>每帧调用：按 20Hz 采输入并预测，然后处理快照、插值远端。</summary>
        public void Frame(double dt, InputState input)
        {
            _clock += dt;
            _accum += dt;

            while (_accum >= NetServer.TickDt)
            {
                _accum -= NetServer.TickDt;
                input.Seq = ++_seq;
                input.ViewLagMs = ViewLagMs;
                _pending.Enqueue(input);
                _sentAt[input.Seq] = _clock;

                // 冗余：每个包顺带最近几帧，丢一个包不至于丢一段输入
                _recent.Add(input);
                while (_recent.Count > Wire.InputRedundancy) _recent.RemoveAt(0);
                _transport.Send(Wire.BuildInput(ClientId, _recent.ToArray()));

                StepWith(input);
            }

            while (_transport.TryReceive(out var data))
            {
                if (data == null || data.Length < 2) continue;
                if ((PacketType)data[0] != PacketType.Snapshot) continue;
                Reconcile(Wire.ReadSnapshot(data));
            }

            InterpolateRemote();
        }

        private void StepWith(in InputState localInput)
        {
            _pair[ClientId] = localInput;
            _pair[1 - ClientId] = InputState.None(0);
            _predicted.Step(_pair, NetServer.TickDt);
        }

        private void Reconcile(Snapshot snap)
        {
            Snapshots++;
            var before = _predicted.Fighters[ClientId].Pos;
            uint ack = snap.Players[ClientId].AckSeq;

            if (_sentAt.TryGetValue(ack, out var sent))
            {
                double rtt = (_clock - sent) * 1000.0;
                if (rtt > 0 && rtt < 5000) RttMs = RttMs * 0.8 + rtt * 0.2;
            }
            foreach (var key in new List<uint>(_sentAt.Keys))
            {
                if (key <= ack) _sentAt.Remove(key);
            }

            while (_pending.Count > 0 && _pending.Peek().Seq <= ack) _pending.Dequeue();

            _predicted.ApplySnapshot(snap);

            // 重放服务器还没确认的输入，让预测贴回权威轨迹
            foreach (var pending in _pending) StepWith(pending);

            var after = _predicted.Fighters[ClientId].Pos;
            double correction = (after - before).Length;
            if (correction > 0.0005)
            {
                Corrections++;
                TotalCorrection += correction;
            }

            var remote = snap.Players[1 - ClientId];
            RemoteHp = remote.Hp;
            _remote.Enqueue((_clock, new Vec2(remote.X, remote.Y)));
            while (_remote.Count > 32) _remote.Dequeue();
        }

        private void InterpolateRemote()
        {
            if (_remote.Count == 0) return;
            double cutoff = _clock - InterpolationDelayMs / 1000.0;

            // 丢掉已经落在插值窗口之前的样本
            while (_remote.Count > 2 && _remote.Peek().t < cutoff)
            {
                var head = _remote.Peek();
                var next = _remote.ToArray()[1];
                if (next.t >= cutoff) break;
                _remote.Dequeue();
                _ = head;
            }

            var arr = _remote.ToArray();
            if (arr.Length == 0) return;
            if (arr.Length == 1 || cutoff <= arr[0].t) { RemotePos = arr[0].pos; return; }

            for (int i = 0; i < arr.Length - 1; i++)
            {
                if (cutoff >= arr[i].t && cutoff <= arr[i + 1].t)
                {
                    double span = arr[i + 1].t - arr[i].t;
                    float k = span <= 1e-6 ? 1f : (float)((cutoff - arr[i].t) / span);
                    RemotePos = arr[i].pos + (arr[i + 1].pos - arr[i].pos) * Math.Clamp(k, 0f, 1f);
                    return;
                }
            }

            RemotePos = arr[arr.Length - 1].pos;
        }
    }
}
