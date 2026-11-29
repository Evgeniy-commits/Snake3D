using LiteNetLib;
using LiteNetLib.Utils;
using System;
using System.Windows.Threading;

namespace Snake3D.Net
{
    public enum NetRole { None, Host, Guest }

    public static class NetTags
    {
        public const byte CREATE = 1, JOIN = 2;
        public const byte ROOM_CLOSED = 3, ROOM_CREATED = 4, ROOM_NOT_FOUND = 5;
        public const byte HELLO = 16, WELCOME = 17;
        public const byte SNAPSHOT = 18, INPUT = 20;
    }

    // Коды действий в пакете INPUT
    public static class InputCode
    {
        public const byte Left = 1, Right = 2, Up = 3, Down = 4;
        public const byte Fire = 5;
        public const byte ToggleWalls = 6;
        public const byte TapModeOn = 7;
        public const byte TapModeOff = 8;
        public const byte ReleaseFlag = 0x80;   // 0x80|code = отпускание
    }

    public sealed class NetworkClient : IDisposable
    {
        private readonly ITransport _transport;
        private readonly NetDataWriter _w = new();
        private readonly DispatcherTimer _timer;
        private bool _disposed;

        // Гонка JOIN/HELLO: HELLO может дойти до релея раньше JOIN и быть
        // выброшен как «игрок вне комнаты». Шлём HELLO повторно, пока не
        // придёт WELCOME — повтор обходится без изменения логики сервера
        private int _helloPending;
        private DateTime _lastHelloSent;

        private long _lastRawMs;

        // Хост: имя гостя → его место (1..N). Повторный HELLO не создаёт второе место
        private readonly Dictionary<string, int> _seatByGuest = new();

        private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;

        public bool IsAlive => !_disposed;

        public event Action? RelayConnected;
        public event Action<string>? RelayDisconnected;
        public event Action? RoomCreated;
        public event Action? RoomNotFound;
        public event Action<int>? WelcomeReceived;
        public event Action<string>? GuestJoined;
        public event Action? RoomClosed;
        public event Action<NetDataReader>? SnapshotReceived;   // гость
        public event Action<int, byte>? InputReceived;          // хост: (seat, код)

        public string Name { get; }

        public NetworkClient(string playerName)
        {
            Name = string.IsNullOrWhiteSpace(playerName) ? "player" : playerName.Trim();

            _transport = new LiteNetLibTransport();

            // ← FIX: Connected/Disconnected приходят с сетевого потока.
            // Их обработчики трогают UI (кнопки, текст ошибок, окна) —
            // маршалируем в UI-поток так же, как и Received
            _transport.Connected += () => _ui.BeginInvoke(
                new Action(() => RelayConnected?.Invoke()), DispatcherPriority.Send);
            _transport.Disconnected += r => _ui.BeginInvoke(
                new Action(() => RelayDisconnected?.Invoke(r)), DispatcherPriority.Send);

            _transport.Received += data => _ui.BeginInvoke(
                new Action(() => OnPacket(data)), DispatcherPriority.Send);

            // таймер ретрая HELLO — как раньше
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _timer.Tick += (_, _) =>
            {
                if (_helloPending == 1)
                {
                    _lastHelloSent = DateTime.UtcNow;
                    _w.Reset();
                    _w.Put(NetTags.HELLO);
                    _w.Put(Name);
                    _transport.Send(_w.CopyData(), reliable: true);
                    System.Diagnostics.Trace.WriteLine("[Net] HELLO → ретрай");
                }
            };
        }

        public void Start()
        {
            _transport.Connect(NetSession.RelayHost, NetSession.RelayPort, NetSession.Key);
            _timer.Start();
        }

        public void CreateRoom()
        {
            _w.Reset();
            _w.Put(NetTags.CREATE);
            _transport.Send(_w.CopyData(), reliable: true);
        }

        public void JoinRoom(string code)
        {
            _w.Reset();
            _w.Put(NetTags.JOIN);
            _w.Put(code);
            _transport.Send(_w.CopyData(), reliable: true);

            _helloPending = 1;              // тикер пошлёт HELLO
            _lastHelloSent = DateTime.UtcNow;
        }

        // Хост: пакет всем гостям (релей пересылает каждому в комнате)
        public void Broadcast(NetDataWriter packet) =>
            _transport.Send(packet.CopyData(), reliable: true);

        // FIX: перегрузка с выбором доставки. Снапшоты шлём ненадёжно:
        // ReliableOrdered тормозит очередь на ретрансмиссии при потере пакета
        // (паузы 200–600 мс между снапшотами = рывки на госте).
        // Потерянный тик не надо повторять — следующий его заменяет
        public void Broadcast(NetDataWriter packet, DeliveryMethod method) =>
            _transport.Send(packet.CopyData(), reliable: method != DeliveryMethod.Unreliable);

        // Гость: ввод со своим местом. Релей не добавляет адрес отправителя —
        // seat едет в пакете, иначе хост не поймёт, чей бот повернуть
        public void SendInput(byte code)
        {
            if (NetSession.Role != NetRole.Guest || NetSession.MySeat < 0) return;
            _w.Reset();
            _w.Put(NetTags.INPUT);
            _w.Put((byte)NetSession.MySeat);
            _w.Put(code);
            _transport.Send(_w.CopyData(), reliable: true);
        }

        private void OnPacket(byte[] data)
        {
            // FIX: датчик нижнего уровня — мерит паузы ДО диспетчеризации.
            // Если он молчит, а [Net←] в SnakeView кричит — виноват внутренний путь
            long nowMs = Environment.TickCount64;
            if (_lastRawMs != 0)
            {
                long gap = nowMs - _lastRawMs;
                if (gap > 200)
                    System.Diagnostics.Trace.WriteLine($"[NetRAW] пауза {gap} мс");
            }
            _lastRawMs = nowMs;

            var r = new NetDataReader(data);
            byte tag = r.GetByte();
            System.Diagnostics.Trace.WriteLine($"[Net] гостю: tag={tag}");

            switch (tag)
            {
                case NetTags.ROOM_CREATED:
                    NetSession.Role = NetRole.Host;
                    NetSession.RoomCode = r.GetString();
                    RoomCreated?.Invoke();
                    break;

                case NetTags.ROOM_NOT_FOUND:
                    RoomNotFound?.Invoke();
                    break;

                case NetTags.ROOM_CLOSED:
                    NetSession.Role = NetRole.None;
                    RoomClosed?.Invoke();
                    break;

                case NetTags.WELCOME:
                    int seat = r.GetInt();
                    string forWhom = r.GetString();
                    if (forWhom != Name) break;
                    System.Diagnostics.Trace.WriteLine($"[Net] WELCOME: seat={seat}, кому={forWhom}, я={Name}");
                    _helloPending = 0;
                    NetSession.MySeat = seat;
                    if (r.AvailableBytes >= 1)
                        NetSession.HostShipIndex = r.GetByte();
                    NetSession.Role = NetRole.Guest;   
                    WelcomeReceived?.Invoke(seat);
                    break;

                case NetTags.HELLO:
                    string guestName = r.GetString();
                    GuestJoined?.Invoke(guestName);

                    // Хост подтверждает гостя сам: релейный WELCOME срабатывает один раз,
                    // а первый HELLO мог быть выброшен гонкой JOIN/HELLO
                    if (NetSession.Role == NetRole.Host)
                    {
                        if (!_seatByGuest.TryGetValue(guestName, out int gSeat))
                        {
                            gSeat = _seatByGuest.Count + 1;
                            _seatByGuest[guestName] = gSeat;
                        }

                        _w.Reset();
                        _w.Put(NetTags.WELCOME);
                        _w.Put(gSeat);
                        _w.Put(guestName);
                        _w.Put((byte)GameConfig.Ship.Selected);
                        _transport.Send(_w.CopyData(), reliable: true);
                        System.Diagnostics.Trace.WriteLine($"[Net] WELCOME → {guestName}, место {gSeat}");
                    }
                    break;

                case NetTags.SNAPSHOT:
                    if (NetSession.Role == NetRole.Guest)
                    {
                        // FIX: если обработчик снапшота ест > 100 мс, он душит Poll()
                        // в DispatcherTimer — и все следующие пакеты копятся в очереди
                        long sw = System.Diagnostics.Stopwatch.GetTimestamp();
                        SnapshotReceived?.Invoke(r);
                        long ms = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - sw)
                                         * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                        if (ms > 100)
                            System.Diagnostics.Trace.WriteLine($"[NetHND] обработка снапшота {ms} мс");
                    }
                    break;

                case NetTags.INPUT:
                    if (NetSession.Role == NetRole.Host)
                        InputReceived?.Invoke(r.GetByte(), r.GetByte());
                    break;
            }
     
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Stop();
            _transport.Dispose();
            if (NetSession.Client == this) NetSession.Client = null;
        }
    }
}