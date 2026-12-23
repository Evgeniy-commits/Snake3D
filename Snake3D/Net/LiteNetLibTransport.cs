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

        private Thread? _pollThread;
        private volatile bool _running;

        private long _lastPollMs;

        // FIX THREAD: Send зовётся из UI-потока, PollEvents — из фонового.
        // LiteNetLib не обещает потокобезопасность — отправку уводим в PollLoop
        private readonly System.Collections.Concurrent.ConcurrentQueue<(byte[] data, bool reliable)>
            _outQueue = new();

        public event Action? Connected;
        public event Action<string>? Disconnected;
        public event Action<byte[]>? Received;

        public bool IsConnected => _server != null && _net.IsRunning;

        // FIX DIAG: наружу для статистики NetworkClient.RawManager
        public NetManager Manager => _net;

        public LiteNetLibTransport()
        {
            _listener = new EventBasedNetListener();
            _net = new NetManager(_listener)
            {
                AutoRecycle = true,
                IPv6Enabled = false,
                // MergeEnabled добавлено для поддержки слияния пакетов
                //MergeEnabled = true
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

                while (_outQueue.TryDequeue(out var item))
                    _server?.Send(item.data, item.reliable
                        ? DeliveryMethod.ReliableOrdered
                        : DeliveryMethod.Unreliable);

                Thread.Sleep(10);
            }
        }

        public void Send(byte[] data, bool reliable) => _outQueue.Enqueue((data, reliable));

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