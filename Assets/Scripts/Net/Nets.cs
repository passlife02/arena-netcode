using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Arena.Net
{
    public enum PacketType : byte { Hello = 1, Welcome = 2, Input = 3, Snapshot = 4 }

    /// <summary>一个 tick 的输入。客户端 60Hz 采样，服务器 20Hz 消费最新一条。</summary>
    public struct InputState
    {
        public uint Seq;
        public float MoveX, MoveY;   // -1..1
        public bool Dash;
        public float AimX, AimY;     // 归一化方向
        public bool Fire;
        /// <summary>客户端自己估的「我看到的世界落后服务器多少毫秒」= RTT/2 + 插值延迟。</summary>
        public float ViewLagMs;

        public static InputState None(uint seq) => new InputState { Seq = seq };
    }

    public struct BulletState
    {
        public ushort Id;
        public float X, Y, VX, VY;
        public byte Owner;
    }

    public struct PlayerState
    {
        public float X, Y;
        public float VX, VY;
        public byte Hp;
        public bool Alive;
        public float DashCooldown;
        public uint AckSeq;          // 服务器已处理的最后一条输入序号
        public float AimX, AimY;
    }

    public sealed class Snapshot
    {
        public int Tick;
        public PlayerState[] Players = new PlayerState[2];
        public readonly List<BulletState> Bullets = new List<BulletState>(16);
    }

    public static class Wire
    {
        public static byte[] BuildHello() => new[] { (byte)PacketType.Hello };

        public static byte[] BuildWelcome(byte clientId)
        {
            var buf = new byte[2];
            buf[0] = (byte)PacketType.Welcome;
            buf[1] = clientId;
            return buf;
        }

        /// <summary>一个 Input 包最多带几帧历史输入。丢包时靠它补，不靠重传。</summary>
        public static int InputRedundancy = 3;

        /// <summary>单帧版，老调用方不用改。</summary>
        public static byte[] BuildInput(byte playerId, in InputState s)
            => BuildInput(playerId, new[] { s });

        /// <summary>
        /// 多帧版：frames 按时间顺序（最后一个是本次新输入）。
        /// 收方按 Seq 去重，所以同一帧被发两次不会重复计算。
        /// </summary>
        public static byte[] BuildInput(byte playerId, InputState[] frames)
        {
            int count = frames == null ? 0 : frames.Length;
            using var ms = new MemoryStream(8 + 25 * count);
            using var w = new BinaryWriter(ms);
            w.Write((byte)PacketType.Input);
            w.Write(playerId);
            w.Write((byte)count);
            for (int i = 0; i < count; i++) WriteFrame(w, frames[i]);   // 由旧到新，先到的先应用
            return ms.ToArray();
        }

        private static void WriteFrame(BinaryWriter w, in InputState f)
        {
            w.Write(f.Seq);
            w.Write(f.MoveX);
            w.Write(f.MoveY);
            w.Write(f.Dash);
            w.Write(f.AimX);
            w.Write(f.AimY);
            w.Write(f.Fire);
            w.Write(f.ViewLagMs);
        }

        private static InputState ReadFrame(BinaryReader r) => new InputState
        {
            Seq = r.ReadUInt32(),
            MoveX = r.ReadSingle(),
            MoveY = r.ReadSingle(),
            Dash = r.ReadBoolean(),
            AimX = r.ReadSingle(),
            AimY = r.ReadSingle(),
            Fire = r.ReadBoolean(),
            ViewLagMs = r.ReadSingle(),
        };

        public static (byte playerId, InputState[] frames) ReadInputFrames(byte[] data)
        {
            using var ms = new MemoryStream(data);
            using var r = new BinaryReader(ms);
            r.ReadByte();
            byte playerId = r.ReadByte();
            int count = r.ReadByte();
            var frames = new InputState[count];
            for (int i = 0; i < count; i++) frames[i] = ReadFrame(r);
            return (playerId, frames);
        }

        /// <summary>只取最新一帧，等价于原来单帧接口的返回值。</summary>
        public static (byte playerId, InputState input) ReadInput(byte[] data)
        {
            var (playerId, frames) = ReadInputFrames(data);
            return (playerId, frames.Length > 0 ? frames[frames.Length - 1] : default);
        }

        public static byte[] BuildSnapshot(Snapshot snap)
        {
            using var ms = new MemoryStream(64 + snap.Bullets.Count * 16);
            using var w = new BinaryWriter(ms);
            w.Write((byte)PacketType.Snapshot);
            w.Write(snap.Tick);
            for (int i = 0; i < 2; i++)
            {
                var p = snap.Players[i];
                w.Write(p.X); w.Write(p.Y);
                w.Write(p.VX); w.Write(p.VY);
                w.Write(p.Hp);
                w.Write(p.Alive);
                w.Write(p.DashCooldown);
                w.Write(p.AckSeq);
                w.Write(p.AimX); w.Write(p.AimY);
            }
            w.Write((byte)snap.Bullets.Count);
            foreach (var b in snap.Bullets)
            {
                w.Write(b.Id);
                w.Write(b.X); w.Write(b.Y);
                w.Write(b.VX); w.Write(b.VY);
                w.Write(b.Owner);
            }
            return ms.ToArray();
        }

        public static Snapshot ReadSnapshot(byte[] data)
        {
            using var ms = new MemoryStream(data);
            using var r = new BinaryReader(ms);
            r.ReadByte();
            var snap = new Snapshot { Tick = r.ReadInt32() };
            for (int i = 0; i < 2; i++)
            {
                snap.Players[i] = new PlayerState
                {
                    X = r.ReadSingle(), Y = r.ReadSingle(),
                    VX = r.ReadSingle(), VY = r.ReadSingle(),
                    Hp = r.ReadByte(),
                    Alive = r.ReadBoolean(),
                    DashCooldown = r.ReadSingle(),
                    AckSeq = r.ReadUInt32(),
                    AimX = r.ReadSingle(), AimY = r.ReadSingle(),
                };
            }
            int count = r.ReadByte();
            for (int i = 0; i < count; i++)
            {
                snap.Bullets.Add(new BulletState
                {
                    Id = r.ReadUInt16(),
                    X = r.ReadSingle(), Y = r.ReadSingle(),
                    VX = r.ReadSingle(), VY = r.ReadSingle(),
                    Owner = r.ReadByte(),
                });
            }
            return snap;
        }
    }

    /// <summary>传输层抽象：真实 UDP 与测试用的内存回环走同一套接口。</summary>
    public interface ITransport : IDisposable
    {
        void Send(byte[] data);
        bool TryReceive(out byte[] data);
    }

    /// <summary>同进程内存传输，可注入延迟与丢包，测试与本地双开都用它。</summary>
    public sealed class LoopbackTransport : ITransport
    {
        private readonly Queue<byte[]> _inbox = new Queue<byte[]>();
        private readonly Queue<(double dueMs, byte[] data)> _delayed = new Queue<(double, byte[])>();
        private LoopbackTransport _peer;
        private readonly Random _rng;
        private readonly double _baseTimeMs;
        private double _elapsedMs;

        public double LatencyMs = 0;
        public double JitterMs = 0;
        public double LossRate = 0;

        public LoopbackTransport(int seed = 1, double baseTimeMs = 0)
        {
            _rng = new Random(seed);
            _baseTimeMs = baseTimeMs;
        }

        public static (LoopbackTransport a, LoopbackTransport b) Pair(int seed = 1)
        {
            var a = new LoopbackTransport(seed);
            var b = new LoopbackTransport(seed + 1);
            a._peer = b;
            b._peer = a;
            return (a, b);
        }

        public void AdvanceTime(double ms) => _elapsedMs += ms;

        public void Send(byte[] data)
        {
            if (LossRate > 0 && _rng.NextDouble() < LossRate) return;
            double delay = LatencyMs + (JitterMs > 0 ? _rng.NextDouble() * JitterMs : 0);
            _peer._delayed.Enqueue((_peer._baseTimeMs + _peer._elapsedMs + delay, data));
        }

        public bool TryReceive(out byte[] data)
        {
            while (_delayed.Count > 0 && _delayed.Peek().dueMs <= _baseTimeMs + _elapsedMs)
            {
                _inbox.Enqueue(_delayed.Dequeue().data);
            }
            if (_inbox.Count > 0) { data = _inbox.Dequeue(); return true; }
            data = null;
            return false;
        }

        public void Dispose() { }
    }

    /// <summary>真实 UDP 传输（127.0.0.1 双开用）。</summary>
    public sealed class UdpTransport : ITransport
    {
        private readonly UdpClient _udp;
        private IPEndPoint _remote;

        public UdpTransport(int localPort, string remoteHost, int remotePort)
        {
            _udp = new UdpClient(localPort);
            _udp.Client.Blocking = false;
            _remote = new IPEndPoint(IPAddress.Parse(remoteHost), remotePort);
        }

        public UdpTransport(int localPort) : this(localPort, "127.0.0.1", 0) { }

        public void SetRemote(string host, int port) => _remote = new IPEndPoint(IPAddress.Parse(host), port);

        public void Send(byte[] data)
        {
            try { _udp.Send(data, data.Length, _remote); } catch (SocketException) { }
        }

        public bool TryReceive(out byte[] data)
        {
            try
            {
                if (_udp.Available > 0)
                {
                    IPEndPoint any = null;
                    data = _udp.Receive(ref any);
                    if (any != null) _remote = any;
                    return true;
                }
            }
            catch (SocketException) { }
            data = null;
            return false;
        }

        public void Dispose() => _udp.Close();
    }
}
