using System;
using Arena.Game;
using Arena.Net;
using UnityEditor;
using UnityEngine;

namespace Arena.EditorTools
{
    /// <summary>
    /// 离线网络模拟：不开场景、不进游戏，直接把 服务器 + 两个客户端 跑 N 秒，
    /// 输出「收敛误差 / 快照数 / 修正次数 / 上行带宽 / 命中 / 回滚深度」。菜单和批处理都能调。
    /// </summary>
    public static class NetSim
    {
        private sealed class CountingTransport : ITransport
        {
            private readonly ITransport _inner;
            public long BytesOut;
            public CountingTransport(ITransport inner) { _inner = inner; }
            public void Send(byte[] data) { BytesOut += data?.Length ?? 0; _inner.Send(data); }
            public bool TryReceive(out byte[] data) => _inner.TryReceive(out data);
            public void Dispose() => _inner.Dispose();
        }

        [MenuItem("Arena/Run Net Simulation")]
        public static void RunFromMenu()
        {
            RunMatrix(10.0);
        }

        /// <summary>四种组合：无冗余 / 有冗余 × 好网 / 弱网，用来量化冗余与缓冲各自的价值。</summary>
        private static void RunMatrix(double seconds)
        {
            Run(seconds, 60, 0, redundancy: 1);
            Run(seconds, 60, 0, redundancy: 3);
            Run(seconds, 120, 5, redundancy: 1);
            Run(seconds, 120, 5, redundancy: 3);
        }

        /// <summary>批处理入口：Unity -executeMethod Arena.EditorTools.NetSim.RunHeadless -quit</summary>
        public static void RunHeadless()
        {
            try
            {
                RunMatrix(20.0);
            }
            catch (Exception e)
            {
                Debug.LogError("[NetSim] 失败：" + e);
            }
            finally
            {
                EditorApplication.Exit(0);
            }
        }

        private static void Run(double seconds, double latencyMs, double lossPercent, int redundancy = 3)
        {
            Wire.InputRedundancy = redundancy;
            var hub = new LoopbackHub(11) { LatencyMs = latencyMs, LossRate = lossPercent / 100.0 };
            var serverLink = new CountingTransport(hub.CreateLink());
            var server = new NetServer(serverLink);

            var clients = new NetClient[2];
            for (int i = 0; i < 2; i++)
            {
                clients[i] = new NetClient(hub.CreateLink(), (byte)i);
                clients[i].SendHello();
            }

            double frameSec = 1.0 / 60.0, frameMs = 1000.0 / 60.0, tickAcc = 0;
            double sumErr = 0, maxErr = 0;
            int samples = 0, maxRewind = 0;

            for (int f = 0; f < seconds * 60.0; f++)
            {
                for (int i = 0; i < 2; i++)
                {
                    var input = new InputState
                    {
                        Seq = (uint)(f + 1),
                        MoveX = i == 0 ? Mathf.Sin(f * 0.05f) : 0f,
                        MoveY = i == 0 ? Mathf.Cos(f * 0.05f) : 0f,
                        AimX = 1f, AimY = 0f,
                        Fire = f % 30 == 0,
                    };
                    clients[i].Frame(frameSec, input);
                }

                server.Pump();
                tickAcc += frameSec;
                while (tickAcc >= NetServer.TickDt)
                {
                    tickAcc -= NetServer.TickDt;
                    server.Tick();
                    maxRewind = Math.Max(maxRewind, server.LastRewindTicks);
                }
                hub.Advance(frameMs);

                var auth = server.Sim.Fighters[0].Pos;
                var local = clients[0].LocalPos;
                double dx = local.X - auth.X, dy = local.Y - auth.Y;
                double err = Math.Sqrt(dx * dx + dy * dy);
                if (f > 30) { sumErr += err; maxErr = Math.Max(maxErr, err); samples++; }
            }

            double kbPerSec = serverLink.BytesOut / 1024.0 / seconds;
            Debug.Log("[NetSim] latency=" + latencyMs + "ms loss=" + lossPercent + "%  平均误差="
                      + (sumErr / Math.Max(1, samples) * 100).ToString("F2") + "cm  最大="
                      + (maxErr * 100).ToString("F2") + "cm  快照=" + clients[0].Snapshots
                      + "  修正=" + clients[0].Corrections + "  服务器上行=" + kbPerSec.ToString("F1") + "KB/s  命中=" + server.Hits + "  最大回滚=" + maxRewind + " tick  输入缺口=" + server.InputGaps + "  饥饿tick=" + server.StarvedTicks + "  冗余=" + redundancy);
        }
    }
}
