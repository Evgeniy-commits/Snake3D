using Snake3D.Net;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace Snake3D
{
    public partial class NetLobbyWindow : Window
    {
        // Хост: место → имя. Истина о составе комнаты живёт здесь,
        // экран каждый раз пересобирается целиком — ничего не теряется
        private readonly Dictionary<int, string> _guests = new();

        public NetLobbyWindow()
        {
            InitializeComponent();
            DarkTitle.Apply(this);
            NameBox.Text = NetSession.PlayerName;
        }

        private NetworkClient EnsureClient()
        {
            if (NetSession.Client is { IsAlive: true } existing)
                return existing;

            NetSession.PlayerName = NameBox.Text.Trim();
            var c = new NetworkClient(NetSession.PlayerName);

            c.RelayConnected += () => StatusText.Text = "релей: подключён";
            c.RelayDisconnected += r => StatusText.Text = $"релей: отключился ({r})";
            c.RoomNotFound += () => StatusText.Text = "комната не найдена — проверь код";
            c.RoomClosed += () =>
            {
                CodeDisplay.Visibility = Visibility.Collapsed;
                StatusText.Text = "хост ушёл, комната закрыта";
                BtnGo.IsEnabled = false;
            };
            c.RoomCreated += () =>
            {
                CodeDisplay.Text = NetSession.RoomCode;
                CodeDisplay.Visibility = Visibility.Visible;
                StatusText.Text = "ты хост — жди гостей, код выше";
                BtnGo.IsEnabled = true;
            };
            c.WelcomeReceived += seat =>
            {
                StatusText.Text = $"в комнате, место {seat}. Нажми «Дальше».";
                BtnGo.IsEnabled = true;
            };

            // Хост: новый гость — полная пересборка списка по местам.
            // Лента «подключился…» ушла: она обрезалась и врала о составе
            c.GuestAdded += (seat, name) =>
            {
                if (!_guests.ContainsKey(seat)) _guests[seat] = name;
                RebuildRoster();
            };

            NetSession.Client = c;
            c.Start();
            StatusText.Text = $"релей: {NetSession.RelayHost}:{NetSession.RelayPort}…";
            return c;
        }

        private void RebuildRoster()
        {
            var sb = new System.Text.StringBuilder("гости:\n");
            foreach (var kv in _guests.OrderBy(k => k.Key))
                sb.Append($"  место {kv.Key}: ").AppendLine(kv.Value);
            StatusText.Text = sb.ToString();

            // новый гость — прокручиваем к последней строке, иначе он «за кадром»
            if (StatusText.Parent is ScrollViewer sv)
                sv.ScrollToEnd();
        }

        private void BtnCreate_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(NameBox.Text)) { StatusText.Text = "введи имя"; return; }
            EnsureClient().CreateRoom();
        }

        private void BtnJoin_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(NameBox.Text)) { StatusText.Text = "введи имя"; return; }
            string code = CodeBox.Text.Trim().ToUpper();
            if (code.Length != 5) { StatusText.Text = "код — ровно 5 символов"; return; }
            EnsureClient().JoinRoom(code);
        }

        private void BtnGo_Click(object sender, RoutedEventArgs e)
        {
            // 1. Проверяем, что роль уже назначена (хост/гость)
            if (NetSession.Role == NetRole.None) return;

            // 2. Создаём окно игры
            var gameWindow = new SnakeView(NetSession.Role == NetRole.Guest);

            // 3. Закрываем лобби
            this.Close();

            // 4. Показываем игру
            gameWindow.Show();
        }
    }
}