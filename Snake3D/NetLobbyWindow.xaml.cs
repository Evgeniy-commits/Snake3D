using System;
using System.Windows;
using Snake3D.Net;

namespace Snake3D
{
    public partial class NetLobbyWindow : Window
    {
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
            c.GuestJoined += name =>
            {
                StatusText.Text += $"\nхост: подключился {name}";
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

            NetSession.Client = c;
            c.Start();
            StatusText.Text = $"релей: {NetSession.RelayHost}:{NetSession.RelayPort}…";
            return c;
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

            // 3. Закрываем лобби (опционально — можно оставить как модальное)
            this.Close();

            // 4. Показываем игру
            gameWindow.Show();
        }
    }
}