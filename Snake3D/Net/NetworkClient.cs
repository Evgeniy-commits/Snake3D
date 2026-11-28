using System;
using System.Windows.Threading;
using LiteNetLib.Utils;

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

        // Хост: имя гостя → его место (1..N). Повторный HELLO не создаёт второе место
        private readonly Dictionary<string, int> _seatByGuest = new();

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
            _transport.Connected += () => RelayConnected?.Invoke();
            _transport.Disconnected += r => RelayDisconnected?.Invoke(r);
            _transport.Received += OnPacket;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
            _timer.Tick += (_, _) =>
            {
                _transport.Poll();

                if (_helloPending == 1 && (DateTime.UtcNow - _lastHelloSent).TotalMilliseconds >= 300)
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
                    if (NetSession.Role == NetRole.Guest) SnapshotReceived?.Invoke(r);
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