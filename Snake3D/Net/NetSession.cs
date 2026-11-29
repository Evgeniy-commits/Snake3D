using System;
using System.Collections.Generic;
using System.Linq;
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

        // Оба известных адреса релея: домашняя сеть и раздача телефона
        private const string RelayHome = "192.168.1.101";
        private const string RelayPhone = "10.94.99.51";

        public static string RelayHost => PickRelay();
        public const int RelayPort = 11000;
        public const string Key = "snake3d-v1";

        // Смотрим свой IPv4: если в подсети 10.94 — телефонная раздача,
        // иначе — домашняя. Правило простое, но надёжнее ручного
        // переключения: однажды забытая константа дала бы час тупой отладки.

        // FIX SHIP: корабль, выбранный в кастомайзере ДО входа в сеть.
        // GameConfig.Ship.Selected после WELCOME показывает корабль хоста
        // (модель для плеерских частей), поэтому свой выбор храним отдельно
        public static int MyShipIndex = 0;

        private static string PickRelay()
        {
            string fallback = RelayHome;
            bool haveHome = false, havePhone = false;

            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = addr.Address.ToString();
                    if (ip.StartsWith("10.94.")) havePhone = true;
                    else if (ip.StartsWith("192.168.")) haveHome = true;
                }
            }
            // телефон важнее: если он есть, всегда он
            return havePhone ? RelayPhone : RelayHome;
        }
    }
}
