using LiteNetLib;
using LiteNetLib.Utils;
using System;
using System.Collections.Generic;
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

        // FIX SHIP: конфигурация кораблей по местам: хост → всем.
        // Пакет: byte count, затем пары (byte seat, byte shipIndex)
        public const byte SHIPCFG = 21;
        public const byte OPTS = 22;   // настройки игры хоста → гостям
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

        private int _helloPending;
        private DateTime _lastHelloSent;

        private long _lastRawMs;

        // Хост: имя гостя → его место (1..N). Повторный HELLO не создаёт второе место
        private readonly Dictionary<string, int> _seatByGuest = new();

        // FIX SHIP: хост: место → индекс корабля гостя (приехал в HELLO)
        private readonly Dictionary<int, byte> _shipBySeat = new();

        private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
        // FIX NET-BIG: сборщик чанков живёт здесь — кормим его до события,
        // гостю наружу уходит только ЦЕЛЫЙ снапшот
        private readonly SnapshotAssembler _assembler = new();

        // OPTS: кэш последнего пакета настроек — если гость ещё не подписался
        // на OptionsReceived, пакет не теряется, а ждёт первого читателя
        private byte[]? _lastOptionsBytes;
        public NetDataReader? TakeCachedOptions()
        {
            var b = _lastOptionsBytes;
            _lastOptionsBytes = null;
            return b != null ? new NetDataReader(b) : null;
        }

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
        // OPTS: настройки игры хоста(сырой reader — парсит SnakeView)
        public event Action<NetDataReader>? OptionsReceived;

        // FIX SHIP: хост раздал корабли: место → индекс из кастомайзера
        public event Action<Dictionary<int, int>>? ShipConfigReceived;

        public string Name { get; }

        // FIX SHIP: сколько гостей в комнате (для сборки SHIPCFG на хосте)
        public int GuestCount => _seatByGuest.Count;

        // FIX SHIP: корабль гостя по месту; 0 — дефолт, если HELLO был без байта
        public byte GuestShipIndex(int seat) =>
            _shipBySeat.TryGetValue(seat, out var s) ? s : (byte)0;

        public NetworkClient(string playerName)
        {
            Name = string.IsNullOrWhiteSpace(playerName) ? "player" : playerName.Trim();

            _transport = new LiteNetLibTransport();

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
                    _w.Put((byte)NetSession.MyShipIndex);   // FIX SHIP: байт-индекс пресета, не строка
                    _transport.Send(_w.CopyData(), reliable: true);
                    System.Diagnostics.Trace.WriteLine("[Net] HELLO → ретрай");
                }
            };
        }

        public void Start()
        {
            _transport.Connect(NetSession.RelayHost, NetSession.RelayPort, NetSession.Key);
            _timer.Start();
            // FIX SHIP: мёртвый _w.Put(ShipSpec) удалён — он ничего не слал
        }

        public void CreateRoom()
        {
            _w.Reset();
            _w.Put(NetTags.CREATE);
            _transport.Send(_w.CopyData(), reliable: true);
        }

        public void JoinRoom(string code)
        {
            // FIX SHIP: свой корабль фиксируем в момент входа в комнату,
            // ДО того как гостевая ветка SnakeView перетрёт
            // GameConfig.Ship.Selected кораблём хоста (WELCOME → HostShipIndex)
            NetSession.MyShipIndex = GameConfig.Ship.Selected;

            _w.Reset();
            _w.Put(NetTags.JOIN);
            _w.Put(code);
            _transport.Send(_w.CopyData(), reliable: true);

            _helloPending = 1;
            _lastHelloSent = DateTime.UtcNow;
        }

        public void Broadcast(NetDataWriter packet) =>
            _transport.Send(packet.CopyData(), reliable: true);

        public void Broadcast(NetDataWriter packet, DeliveryMethod method) =>
            _transport.Send(packet.CopyData(), reliable: method != DeliveryMethod.Unreliable);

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

            // FIX SHIP: печатаем только редкие теги — SNAPSHOT идёт 15/с и
            // INPUT сыплется на каждое нажатие, они забивали Output
            if (tag != NetTags.SNAPSHOT && tag != NetTags.INPUT && tag != SnapshotChunker.Tag)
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
                    _helloPending = 0;
                    NetSession.MySeat = seat;
                    if (r.AvailableBytes >= 1)
                        NetSession.HostShipIndex = r.GetByte();
                    NetSession.Role = NetRole.Guest;
                    WelcomeReceived?.Invoke(seat);
                    break;

                case NetTags.HELLO:
                    string guestName = r.GetString();

                    // FIX SHIP: корабль гостя едет следом за именем.
                    // Старые гости без байта — дефолт 0
                    byte guestShip = r.AvailableBytes >= 1 ? r.GetByte() : (byte)0;

                    GuestJoined?.Invoke(guestName);

                    if (NetSession.Role == NetRole.Host)
                    {
                        if (!_seatByGuest.TryGetValue(guestName, out int gSeat))
                        {
                            gSeat = _seatByGuest.Count + 1;
                            _seatByGuest[guestName] = gSeat;
                        }
                        _shipBySeat[gSeat] = guestShip;   // FIX SHIP: запомнили

                        _w.Reset();
                        _w.Put(NetTags.WELCOME);
                        _w.Put(gSeat);
                        _w.Put(guestName);
                        _w.Put((byte)GameConfig.Ship.Selected);
                        _transport.Send(_w.CopyData(), reliable: true);
                        System.Diagnostics.Trace.WriteLine($"[Net] WELCOME → {guestName}, место {gSeat}, корабль {guestShip}");
                    }
                    break;

                case NetTags.SNAPSHOT:
                    if (NetSession.Role == NetRole.Guest)
                    {
                        long sw = System.Diagnostics.Stopwatch.GetTimestamp();
                        SnapshotReceived?.Invoke(r);
                        long ms = (long)((System.Diagnostics.Stopwatch.GetTimestamp() - sw)
                                         * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                        if (ms > 100)
                            System.Diagnostics.Trace.WriteLine($"[NetHND] обработка снапшота {ms} мс");
                    }
                    break;

                case SnapshotChunker.Tag:   // 0x20: чанк длинного снапшота
                    if (NetSession.Role == NetRole.Guest)
                    {
                        var full = _assembler.Feed(r);
                        if (full != null)
                        {
                            // FIX: Split резал CopyData() вместе с тегом SNAPSHOT, поэтому
                            // собранный буфер начинается с тега. Быстрый путь отдаёт Apply
                            // данные ПОСЛЕ тега (OnPacket его уже съел). Приводим чанковый
                            // путь к тому же виду
                            var rr = new NetDataReader(full);
                            if (rr.GetByte() == NetTags.SNAPSHOT)
                                SnapshotReceived?.Invoke(rr);
                            else
                                SnapshotReceived?.Invoke(new NetDataReader(full));   // тег не в начале — как есть
                        }
                    }
                    break;

                case NetTags.INPUT:
                    if (NetSession.Role == NetRole.Host)
                        InputReceived?.Invoke(r.GetByte(), r.GetByte());
                    break;

                case NetTags.SHIPCFG:   // FIX SHIP: пары (seat, byte index)
                    {
                        int cnt = r.GetByte();
                        var ships = new Dictionary<int, int>(cnt);
                        for (int i = 0; i < cnt; i++)
                        {
                            byte s = r.GetByte();
                            ships[s] = r.GetByte();
                        }
                        ShipConfigReceived?.Invoke(ships);
                        break;
                    }

                case NetTags.OPTS:
                    OptionsReceived?.Invoke(r);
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