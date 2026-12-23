using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace Snake3D.Net
{
    // Состояние сетевой сессии. Лобби его заполняет,
    // SnakeView/SnakeGame будут читать на следующих шагах.
    public static class NetSession
    {
        public static NetworkClient? Client;
        public static NetRole Role = NetRole.None;
        public static string PlayerName = "";
        public static string RoomCode = "";
        public static int MySeat = -1;
        public static int HostShipIndex;   // индекс варианта корабля хоста из кастомайзера
        public static int MyShipIndex = 0;

        // OPTS: выбор из лобби хоста — живёт между закрытием лобби и постройкой сцены.
        // Nullable: гость и старые сценарии его не заполняют — читатели обязаны дать фолбэк
        public static GameOptions? HostOptions;

        // FIX NET-WAN: маршрут снаружи, через проброс роутера.
        // DDNS-имя вместо IP — переживёт смену динамического адреса провайдера
        private const string RelayInternet = "snakehome.mercusysddns.com";

        // FIX NET-LAN: локальный адрес релея больше не хранится — он обнаруживается
        // широковещательным запросом. Работает в любой сети: домашняя, раздача
        // телефона, чужой Wi-Fi. Не ответил никто — значит мы снаружи
        private const int DiscoveryPort = 11001;
        private const string DiscoveryQuery = "SNAKE3D_DISCOVER?";
        private const string DiscoveryAnswer = "SNAKE3D_RELAY_HERE";

        public const int RelayPort = 11000;
        public const string Key = "snake3d-v1";

        private static string? _relayHost;
        private static Task<string?>? _discoveryTask;

        // FIX DISCOVER: обнаружение релея — фоном, чтобы UI не замерзал на 1.5 с
        public static void WarmUpRelay()
        {
            _discoveryTask ??= Task.Run(() => DiscoverRelay(1500) ?? RelayInternet);
        }

        public static string RelayHost
        {
            get
            {
                WarmUpRelay();
                return _discoveryTask!.GetAwaiter().GetResult();
            }
        }

        // FIX DISCOVER: кэш релея переживает смену сети — сбрасываем при обрыве,
        // следующий коннект переищет (LAN → интернет или наоборот)
        public static void ResetRelay()
        {
            _relayHost = null;
            _discoveryTask = null;
        }

        private static string? DiscoverRelay(int timeoutMs)
        {
            try
            {
                using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.EnableBroadcast = true;
                sock.ReceiveTimeout = timeoutMs;
                sock.Bind(new IPEndPoint(IPAddress.Any, 0));

                // целевые адреса: общий broadcast + направленный в каждую активную подсеть
                var targets = new List<IPEndPoint> { new(IPAddress.Broadcast, DiscoveryPort) };
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var mask = addr.IPv4Mask;
                        if (mask == null) continue;      // например, точка-точка без маски
                        var ip = addr.Address.GetAddressBytes();
                        var m = mask.GetAddressBytes();
                        var bc = new byte[4];
                        for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~m[i]);
                        targets.Add(new IPEndPoint(new IPAddress(bc), DiscoveryPort));
                    }
                }

                var query = Encoding.ASCII.GetBytes(DiscoveryQuery);
                foreach (var t in targets.Distinct())
                {
                    try { sock.SendTo(query, t); } catch { /* интерфейс не принимает broadcast */ }
                }

                var buf = new byte[64];
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try { n = sock.ReceiveFrom(buf, ref from); }
                catch (SocketException) { return null; } // никто не ответил за timeoutMs

                if (!Encoding.ASCII.GetString(buf, 0, n).StartsWith(DiscoveryAnswer)) return null;
                return ((IPEndPoint)from).Address.ToString();
            }
            catch
            {
                return null;
            }
        }
    }
}