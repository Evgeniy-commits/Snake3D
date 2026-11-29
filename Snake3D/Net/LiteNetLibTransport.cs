using System;
using System.Threading;
using LiteNetLib;

namespace Snake3D.Net
{
    public sealed class LiteNetLibTransport : ITransport
    {
        private readonly NetManager _net;
        private readonly EventBasedNetListener _listener;
        private NetPeer? _server;

        // ← FIX: поллинг переезжает с UI-потока на выделенный фоновый поток.
        // DispatcherTimer голодал под рендером WPF — Poll() вызывался рывками
        // с паузами 200–2200 мс ([NetPOLL]), пакеты копились в сокете и
        // выгружались пачками. Отсюда рывки на госте
        private Thread? _pollThread;
        private volatile bool _running;

        private long _lastPollMs;

        public event Action? Connected;
        public event Action<string>? Disconnected;
        public event Action<byte[]>? Received;

        public bool IsConnected => _server != null && _net.IsRunning;

        public LiteNetLibTransport()
        {
            _listener = new EventBasedNetListener();
            _net = new NetManager(_listener)
            {
                AutoRecycle = true,
                IPv6Enabled = false
            };

            _listener.PeerConnectedEvent += p =>
            {
                _server = p;
                Connected?.Invoke();
            };

            _listener.PeerDisconnectedEvent += (p, info) =>
            {
                _server = null;
                Disconnected?.Invoke(info.Reason.ToString());
            };

            _listener.NetworkReceiveEvent += (p, reader, channel, method) =>
            {
                int len = reader.AvailableBytes;
                byte[] data = new byte[len];
                reader.GetBytes(data, len);
                Received?.Invoke(data);
            };
        }

        public void Connect(string host, int port, string key)
        {
            if (!_net.IsRunning) _net.Start();
            _server = _net.Connect(host, port, key);

            // ← FIX: сетевой поток запускается один раз, при первом Connect
            if (_pollThread == null)
            {
                _running = true;
                _pollThread = new Thread(PollLoop)
                {
                    IsBackground = true,
                    Name = "LiteNetLibPoll"
                };
                _pollThread.Start();
            }
        }

        private void PollLoop()
        {
            // Датчик теперь мерит здоровье самого сетевого потока.
            // Если он молчит — Poll не голодает, и все паузы в [Net←]
            // означают лишь занятый UI-поток в момент обработки,
            // а не копящиеся пакеты
            while (_running)
            {
                long now = Environment.TickCount64;
                if (_lastPollMs != 0)
                {
                    long gap = now - _lastPollMs;
                    if (gap > 200)
                        System.Diagnostics.Trace.WriteLine($"[NetPOLL] пауза {gap} мс");
                }
                _lastPollMs = now;

                _net.PollEvents();
                Thread.Sleep(10);
            }
        }

        public void Send(byte[] data, bool reliable) =>
            _server?.Send(data, reliable
                ? DeliveryMethod.ReliableOrdered
                : DeliveryMethod.Unreliable);

        // ← FIX: пусто — поллинг теперь живёт в фоновом потоке,
        // интерфейсный метод оставлен для совместимости
        public void Poll() { }

        public void Dispose()
        {
            _running = false;
            _pollThread?.Join(200);
            _net.Stop();
        }
    }
}