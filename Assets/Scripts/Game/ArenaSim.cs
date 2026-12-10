using System;
using System.Collections.Generic;
using Arena.Net;

namespace Arena.Game
{
    public struct Vec2
    {
        public float X, Y;
        public Vec2(float x, float y) { X = x; Y = y; }
        public static Vec2 operator +(Vec2 a, Vec2 b) => new Vec2(a.X + b.X, a.Y + b.Y);
        public static Vec2 operator -(Vec2 a, Vec2 b) => new Vec2(a.X - b.X, a.Y - b.Y);
        public static Vec2 operator *(Vec2 a, float k) => new Vec2(a.X * k, a.Y * k);
        public float Length => (float)Math.Sqrt(X * X + Y * Y);
        public Vec2 Normalized
        {
            get { float l = Length; return l > 1e-4f ? new Vec2(X / l, Y / l) : new Vec2(0, 0); }
        }
    }

    public struct Fighter
    {
        public Vec2 Pos, Vel;
        public byte Hp;
        public bool Alive;
        public float DashCd;
        public float FireCd;
        public Vec2 Aim;
        public uint AckSeq;
    }

    public struct Bullet
    {
        public ushort Id;
        public Vec2 Pos, Vel;
        public byte Owner;
        public float Ttl;
    }

    /// <summary>确定性固定步长模拟：服务器是唯一权威，客户端只做预测与重放。</summary>
    public sealed class ArenaSim
    {
        public const float ArenaW = 16f, ArenaH = 9f;
        public const float PlayerRadius = 0.35f, BulletRadius = 0.12f;
        public const float MoveSpeed = 5f, DashSpeed = 12f, DashTime = 0.15f, DashCooldown = 1.2f;
        public const float BulletSpeed = 14f, BulletTtl = 1.4f, FireCooldown = 0.25f;
        public const byte MaxHp = 100, BulletDamage = 12;

        public Fighter[] Fighters = new Fighter[2];
        public readonly List<Bullet> Bullets = new List<Bullet>(32);
        public int Tick;
        private ushort _nextBulletId = 1;
        private readonly Random _rng = new Random(7);

        public void Reset()
        {
            Tick = 0;
            Bullets.Clear();
            _nextBulletId = 1;
            for (int i = 0; i < 2; i++)
            {
                Fighters[i] = new Fighter
                {
                    Pos = new Vec2(i == 0 ? -3f : 3f, 0f),
                    Hp = MaxHp,
                    Alive = true,
                    Aim = new Vec2(i == 0 ? 1f : -1f, 0f),
                };
            }
        }

        /// <summary>推进一个固定步长；inputs 为两名玩家的当前输入。</summary>
        public void Step(InputState[] inputs, float dt)
        {
            Tick++;
            for (int i = 0; i < 2; i++)
            {
                ref var f = ref Fighters[i];
                if (!f.Alive) continue;

                var input = inputs[i];
                var move = new Vec2(input.MoveX, input.MoveY);
                if (move.Length > 1f) move = move.Normalized;

                f.DashCd = Math.Max(0f, f.DashCd - dt);
                f.FireCd = Math.Max(0f, f.FireCd - dt);

                if (input.Dash && f.DashCd <= 0f && move.Length > 0.01f)
                {
                    f.DashCd = DashCooldown;
                    f.Vel = move.Normalized * DashSpeed;
                }
                else if (f.Vel.Length > MoveSpeed + 0.01f)
                {
                    // 冲刺惯性衰减
                    f.Vel = f.Vel * (1f - 6f * dt);
                }
                else
                {
                    f.Vel = move * MoveSpeed;
                }

                f.Pos = f.Pos + f.Vel * dt;
                f.Pos = new Vec2(
                    Math.Clamp(f.Pos.X, -ArenaW / 2 + PlayerRadius, ArenaW / 2 - PlayerRadius),
                    Math.Clamp(f.Pos.Y, -ArenaH / 2 + PlayerRadius, ArenaH / 2 - PlayerRadius));

                var aim = new Vec2(input.AimX, input.AimY);
                if (aim.Length > 0.01f) f.Aim = aim.Normalized;

                if (input.Fire && f.FireCd <= 0f)
                {
                    f.FireCd = FireCooldown;
                    SpawnBullet(i, f.Pos + f.Aim * 0.5f, f.Aim);
                }
            }

            StepBullets(dt);
        }

        private void SpawnBullet(int owner, Vec2 pos, Vec2 dir)
        {
            if (_nextBulletId == 0) _nextBulletId = 1;
            Bullets.Add(new Bullet
            {
                Id = _nextBulletId++,
                Pos = pos,
                Vel = dir * BulletSpeed,
                Owner = (byte)owner,
                Ttl = BulletTtl,
            });
        }

        private void StepBullets(float dt)
        {
            for (int i = Bullets.Count - 1; i >= 0; i--)
            {
                var b = Bullets[i];
                b.Pos = b.Pos + b.Vel * dt;
                b.Ttl -= dt;
                bool remove = b.Ttl <= 0f
                    || Math.Abs(b.Pos.X) > ArenaW / 2 + 1f
                    || Math.Abs(b.Pos.Y) > ArenaH / 2 + 1f;

                if (!remove)
                {
                    for (int j = 0; j < 2; j++)
                    {
                        if (j == b.Owner || !Fighters[j].Alive) continue;
                        if ((Fighters[j].Pos - b.Pos).Length <= PlayerRadius + BulletRadius)
                        {
                            Fighters[j].Hp = (byte)Math.Max(0, Fighters[j].Hp - BulletDamage);
                            if (Fighters[j].Hp == 0) Fighters[j].Alive = false;
                            remove = true;
                            break;
                        }
                    }
                }

                if (remove) Bullets.RemoveAt(i);
                else Bullets[i] = b;
            }
        }

        /// <summary>把权威状态写进快照（含每名玩家最后确认的输入序号）。</summary>
        public Snapshot ToSnapshot()
        {
            var snap = new Snapshot { Tick = Tick };
            for (int i = 0; i < 2; i++)
            {
                var f = Fighters[i];
                snap.Players[i] = new PlayerState
                {
                    X = f.Pos.X, Y = f.Pos.Y,
                    VX = f.Vel.X, VY = f.Vel.Y,
                    Hp = f.Hp, Alive = f.Alive,
                    DashCooldown = f.DashCd,
                    AckSeq = f.AckSeq,
                    AimX = f.Aim.X, AimY = f.Aim.Y,
                };
            }
            foreach (var b in Bullets)
            {
                snap.Bullets.Add(new BulletState
                {
                    Id = b.Id, X = b.Pos.X, Y = b.Pos.Y,
                    VX = b.Vel.X, VY = b.Vel.Y, Owner = b.Owner,
                });
            }
            return snap;
        }

        public void ApplySnapshot(Snapshot snap)
        {
            Tick = snap.Tick;
            for (int i = 0; i < 2; i++)
            {
                var p = snap.Players[i];
                Fighters[i].Pos = new Vec2(p.X, p.Y);
                Fighters[i].Vel = new Vec2(p.VX, p.VY);
                Fighters[i].Hp = p.Hp;
                Fighters[i].Alive = p.Alive;
                Fighters[i].DashCd = p.DashCooldown;
                Fighters[i].AckSeq = p.AckSeq;
                Fighters[i].Aim = new Vec2(p.AimX, p.AimY);
            }
            Bullets.Clear();
            foreach (var b in snap.Bullets)
            {
                Bullets.Add(new Bullet
                {
                    Id = b.Id,
                    Pos = new Vec2(b.X, b.Y),
                    Vel = new Vec2(b.VX, b.VY),
                    Owner = b.Owner,
                    Ttl = BulletTtl,
                });
            }
        }
    }
}
