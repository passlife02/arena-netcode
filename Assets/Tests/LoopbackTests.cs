using Arena.Game;
using Arena.Net;
using NUnit.Framework;

namespace Arena.Tests
{
    /// <summary>全部走 LoopbackHub：不启进程、不开 socket，但延迟与丢包是真的按时间注入的。</summary>
    public sealed class LoopbackTests
    {
        private const double FrameMs = 1000.0 / 60.0;
        private const double FrameSec = 1.0 / 60.0;

        private static InputState Move(float x, float y = 0f, uint seq = 1, bool fire = false, float aimX = 1f, float aimY = 0f)
            => new InputState { Seq = seq, MoveX = x, MoveY = y, AimX = aimX, AimY = aimY, Fire = fire };

        private sealed class Rig
        {
            public LoopbackHub Hub;
            public NetServer Server;
            public NetClient[] Clients;
            public double TickAccum;

            public static Rig Create(int clientCount, double latencyMs = 0, double lossRate = 0)
            {
                var rig = new Rig
                {
                    Hub = new LoopbackHub(7) { LatencyMs = latencyMs, LossRate = lossRate },
                };
                rig.Server = new NetServer(rig.Hub.CreateLink());
                rig.Clients = new NetClient[clientCount];
                for (int i = 0; i < clientCount; i++)
                {
                    var c = new NetClient(rig.Hub.CreateLink(), (byte)i);
                    c.SendHello();
                    rig.Clients[i] = c;
                }
                return rig;
            }

            public void Step(InputState[] inputs)
            {
                for (int i = 0; i < Clients.Length; i++)
                    Clients[i].Frame(FrameSec, inputs[i]);

                Server.Pump();
                TickAccum += FrameSec;
                while (TickAccum >= NetServer.TickDt)
                {
                    TickAccum -= NetServer.TickDt;
                    Server.Tick();
                }

                Hub.Advance(FrameMs);
            }
        }

        [Test]
        public void Input_Roundtrip_PreservesFields()
        {
            var sent = new InputState { Seq = 42, MoveX = -0.5f, MoveY = 0.25f, Dash = true, AimX = 0.6f, AimY = -0.8f, Fire = true };

            var bytes = Wire.BuildInput(1, sent);
            var got = Wire.ReadInput(bytes);

            Assert.That(got.playerId, Is.EqualTo(1));
            Assert.That(got.input.Seq, Is.EqualTo(42u));
            Assert.That(got.input.MoveX, Is.EqualTo(-0.5f).Within(0.001f));
            Assert.That(got.input.Dash, Is.True);
            Assert.That(got.input.Fire, Is.True);
            Assert.That(got.input.AimY, Is.EqualTo(-0.8f).Within(0.001f));
        }

        [Test]
        public void Snapshot_Roundtrip_PreservesPlayersAndBullets()
        {
            var snap = new Snapshot { Tick = 9 };
            snap.Players[0] = new PlayerState { X = 1.5f, Y = -2f, Hp = 88, Alive = true, AckSeq = 17 };
            snap.Players[1] = new PlayerState { X = -1.5f, Y = 2f, Hp = 100, Alive = true };
            snap.Bullets.Add(new BulletState { Id = 3, X = 0.1f, Y = 0.2f, VX = 14f, VY = 0f, Owner = 0 });

            var bytes = Wire.BuildSnapshot(snap);
            var back = Wire.ReadSnapshot(bytes);

            Assert.That(back.Tick, Is.EqualTo(9));
            Assert.That(back.Players[0].Hp, Is.EqualTo((byte)88));
            Assert.That(back.Players[0].AckSeq, Is.EqualTo(17u));
            Assert.That(back.Players[1].X, Is.EqualTo(-1.5f).Within(0.001f));
            Assert.That(back.Bullets.Count, Is.EqualTo(1));
            Assert.That(back.Bullets[0].VX, Is.EqualTo(14f).Within(0.001f));
        }

        [Test]
        public void Server_DropsOutOfOrderInput()
        {
            var rig = Rig.Create(1);
            var server = rig.Server;

            server.Pump();
            server.ApplyInput(0, Move(1f, seq: 10));
            server.Tick();

            float afterNewest = server.Sim.Fighters[0].Pos.X;

            // 迟到的旧包不能把角色往回拽
            server.ApplyInput(0, Move(-1f, seq: 4));
            server.Tick();

            Assert.That(server.Sim.Fighters[0].Pos.X, Is.GreaterThanOrEqualTo(afterNewest - 0.001f));
        }

        [Test]
        public void Client_ConvergesToServer_Under60msLatency()
        {
            var rig = Rig.Create(1, latencyMs: 60);
            var input = Move(1f, 0f, 1);

            for (int i = 0; i < 300; i++)
                rig.Step(new[] { input });

            var client = rig.Clients[0];
            var serverPos = rig.Server.Sim.Fighters[0].Pos;
            var clientPos = client.LocalPos;

            float dx = clientPos.X - serverPos.X;
            float dy = clientPos.Y - serverPos.Y;

            Assert.That(client.Snapshots, Is.GreaterThan(80), "快照太少：20Hz×5s≈100，扣掉 60ms 延迟仍应 >80");
            Assert.That((float)System.Math.Sqrt(dx * dx + dy * dy), Is.LessThan(0.5f), "客户端与服务器偏差过大，回滚没收敛");
        }

        [Test]
        public void RemoteEntity_InterpolatesWithoutJumps()
        {
            var rig = Rig.Create(2, latencyMs: 50);

            for (int i = 0; i < 240; i++)
            {
                rig.Step(new[] { Move(1f, 0f, (uint)(i + 1)), Move(0f, 0f, (uint)(i + 1)) });
            }

            var observer = rig.Clients[1];
            float maxStep = 0f;
            var prev = observer.RemotePos;

            for (int i = 0; i < 120; i++)
            {
                rig.Step(new[] { Move(1f, 0f, (uint)(240 + i)), Move(0f, 0f, (uint)(240 + i)) });
                var now = observer.RemotePos;
                float step = System.Math.Abs(now.X - prev.X) + System.Math.Abs(now.Y - prev.Y);
                if (step > maxStep) maxStep = step;
                prev = now;
            }

            // 插值后单帧位移不该超过速度上限太多；超过说明出现瞬移
            Assert.That(maxStep, Is.LessThan(ArenaSim.MoveSpeed * FrameSec * 3f + 0.05f), "远端出现跳帧瞬移");
        }

        [Test]
        public void Bullet_DamagesOpponent()
        {
            var rig = Rig.Create(2);
            var firing = Move(0f, 0f, 1, fire: true, aimX: 1f, aimY: 0f);

            for (int i = 0; i < 90; i++)
                rig.Step(new[] { firing, Move(0f, 0f, (uint)(i + 1)) });

            var target = rig.Server.Sim.Fighters[1];
            Assert.That(target.Hp, Is.LessThan(ArenaSim.MaxHp), "子弹没有打到对手");
        }
    }
}
