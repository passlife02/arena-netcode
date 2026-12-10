using System;
using Arena.Game;
using Arena.Net;
using UnityEngine;

namespace Arena.Unity
{
    /// <summary>把网络会话接进 Unity：Host 跑服务器 + 一个本地客户端，Client 只连服务器。</summary>
    public sealed class ArenaBootstrap : MonoBehaviour
    {
        public enum Mode { Host, Client }

        [Header("网络")]
        public Mode mode = Mode.Host;
        public int serverPort = 7777;
        public string serverAddress = "127.0.0.1";

        [Header("模拟（作用在真实 UDP 上；置 0 则直通）")]
        [Range(0, 300)] public int simulateLatencyMs = 60;
        [Range(0, 30)] public int simulateLossPercent;

        [Header("视图")]
        public float arenaWidth = 16f;
        public float arenaHeight = 9f;

        private NetServer _server;
        private NetClient _client;
        private ITransport _serverTransport;
        private ITransport _clientTransport;
        private SimulatedTransport _simServer;
        private SimulatedTransport _simClient;

        private double _tickAccum;
        private Vector2 _move;
        private Vector2 _aim = Vector2.right;
        private bool _dashQueued;
        private bool _fire;

        public NetClient Client => _client;
        public NetServer Server => _server;

        private void Start()
        {
            if (mode == Mode.Host)
            {
                _serverTransport = Wrap(new UdpTransport(serverPort), 7);
                _server = new NetServer(_serverTransport);

                _clientTransport = Wrap(new UdpTransport(serverPort + 1, serverAddress, serverPort), 11);
                _client = new NetClient(_clientTransport, 0);
                Debug.Log("[Arena] Host 已启动，端口 " + serverPort);
            }
            else
            {
                _clientTransport = Wrap(new UdpTransport(serverPort + 1, serverAddress, serverPort), 11);
                _client = new NetClient(_clientTransport, 1);
                _client.SendHello();
                Debug.Log("[Arena] 连接 " + serverAddress + ":" + serverPort);
            }

            _client.InterpolationDelayMs = 100;
        }

        /// <summary>需要模拟时把真实传输包一层，并把包装器记下来以便每帧推进时钟。</summary>
        private ITransport Wrap(ITransport raw, int seed)
        {
            if (simulateLatencyMs <= 0 && simulateLossPercent <= 0) return raw;

            var sim = new SimulatedTransport(raw, simulateLatencyMs, simulateLossPercent, seed);
            if (_simServer == null) _simServer = sim;
            else _simClient = sim;
            return sim;
        }

        private void Update()
        {
            float dt = Time.deltaTime;
            SampleInput();

            double dtMs = dt * 1000.0;
            _simServer?.Tick(dtMs);
            _simClient?.Tick(dtMs);

            if (_server != null)
            {
                _server.Pump();
                _tickAccum += dt;
                while (_tickAccum >= NetServer.TickDt)
                {
                    _tickAccum -= NetServer.TickDt;
                    _server.Tick();
                }
            }

            if (_client != null)
            {
                var input = new InputState
                {
                    MoveX = _move.x,
                    MoveY = _move.y,
                    Dash = _dashQueued,
                    AimX = _aim.x,
                    AimY = _aim.y,
                    Fire = _fire,
                };
                _client.Frame(dt, input);
                _dashQueued = false;
                _fire = false;
            }
        }

        private void SampleInput()
        {
            _move = new Vector2(
                (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow) ? 1 : 0) -
                (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow) ? 1 : 0),
                (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow) ? 1 : 0) -
                (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow) ? 1 : 0));

            if (Input.GetKeyDown(KeyCode.Space)) _dashQueued = true;
            if (Input.GetMouseButton(0)) _fire = true;

            var cam = Camera.main;
            if (cam != null)
            {
                var world = cam.ScreenToWorldPoint(Input.mousePosition);
                var p = _client != null ? new Vector2(_client.LocalPos.X, _client.LocalPos.Y) : Vector2.zero;
                var d = (Vector2)world - p;
                if (d.sqrMagnitude > 0.01f) _aim = d.normalized;
            }
        }

        private void DrawWorld()
        {
            var cam = Camera.main;
            if (cam == null) return;

            DrawRect(cam, _client.LocalPos, 0.7f, new Color(0.25f, 0.6f, 1f, 0.95f));
            DrawRect(cam, _client.RemotePos, 0.7f, new Color(1f, 0.35f, 0.35f, 0.95f));

            foreach (var b in _client.Predicted.Bullets)
            {
                DrawRect(cam, new Vec2(b.Pos.X, b.Pos.Y), 0.22f, new Color(1f, 0.9f, 0.3f, 0.95f));
            }
        }

        private static void DrawRect(Camera cam, Vec2 world, float size, Color color)
        {
            var sp = cam.WorldToScreenPoint(new Vector3(world.X, world.Y, 0f));
            if (sp.z < 0) return;
            float px = size * Screen.height / (cam.orthographicSize * 2f);
            var old = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(new Rect(sp.x - px / 2f, Screen.height - sp.y - px / 2f, px, px), Texture2D.whiteTexture);
            GUI.color = old;
        }

        private void OnDestroy()
        {
            _serverTransport?.Dispose();
            _clientTransport?.Dispose();
        }

        private void OnGUI()
        {
            if (_client == null) return;

            var style = new GUIStyle(GUI.skin.label) { fontSize = 14 };
            string hud = (mode == Mode.Host ? "HOST" : "CLIENT") + "  id=" + _client.ClientId + "\n"
                         + "HP " + _client.LocalHp + " vs " + _client.RemoteHp + "\n"
                         + "快照 " + _client.Snapshots + "  未确认输入 " + _client.PendingInputs + "\n"
                         + "修正 " + _client.Corrections + " 次  平均 " + (_client.AvgCorrection * 100).ToString("F1") + " cm";

            if (_simServer != null || _simClient != null)
            {
                int dropped = (_simServer != null ? _simServer.Dropped : 0) + (_simClient != null ? _simClient.Dropped : 0);
                hud += "\n模拟 单程 " + simulateLatencyMs + " ms  丢包 " + simulateLossPercent + "%  已丢 " + dropped + " 包";
            }

            GUI.Label(new Rect(12, 12, 360, 130), hud, style);
            GUI.Label(new Rect(12, Screen.height - 34, 620, 24),
                "WASD 移动 · 鼠标瞄准 · 左键开火 · 空格冲刺 ｜ 开两个实例：一个 Host，一个 Client 连 127.0.0.1", style);

            DrawWorld();
        }
    }
}
