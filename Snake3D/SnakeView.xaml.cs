//Назначение: собрать всё вместе: создать вьюпорт и игру, гонять кадровый цикл,
//раздавать ввод (клавиатура — WPF, мышь — WinForms), обновлять HUD.

using LiteNetLib;
using LiteNetLib.Utils;         // NetDataReader в обработчике снапшотов
using Snake3D.Net;              // NetSession, NetRole, NetSnapshot
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using static Snake3D.GameConfig;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using MouseWheelEventArgs = System.Windows.Input.MouseWheelEventArgs;
using Point = System.Windows.Point;
using UserControl = System.Windows.Controls.UserControl;
// Явные алиасы против конфликта WinForms ↔ WPF
using WF = System.Windows.Forms;

namespace Snake3D
{
    public partial class SnakeView : Window
    {
        //_viewport, _game — объекты, созданные в Loaded.Nullable(?), потому что до
        //Loaded их нет.
        //_lastFrameTime — время прошлого кадра для расчёта dt.
        //_rotating, _winLastPos — состояние перетаскивания камеры мышью.
        //_timer, _renderTimer, _lastRender, _uptime — остатки старой схемы
        //(отдельный таймер рендера): после перехода на единый
        //CompositionTarget.Rendering не используются и подлежат удалению.

        private SnakeViewport? _viewport;
        private SnakeGame? _game;
        private readonly System.Diagnostics.Stopwatch _frameClock = System.Diagnostics.Stopwatch.StartNew();
        private System.TimeSpan _lastElapsed;
        //private DateTime _lastFrameTime;
        //private readonly System.Diagnostics.Stopwatch _uptime = System.Diagnostics.Stopwatch.StartNew();
        private HudOverlay? _hud;
        private DateTime _lastHudUpdate = DateTime.MinValue;
        private bool _menuHandled = false;
        private bool _finished;
        private bool _won;        // последняя партия в миссии: победа или смерть
        private bool _campaignDone;
        private bool _runSaved;

        // ── SAVE: имя игрока текущей миссии — ключ в MissionSaveStore.
        // Заполняется из опций меню/лобби перед StartMission
        private string _missionName = "";

        private bool _markersOn = false;
        private bool _fullscreen;

        private long _lastRecvMs;

        // Кольцо прицела: создаётся один раз, дальше — только Display/Erase
        // на смене состояния и MoveCrosshair каждый кадр (дешёвая матрица)
        private bool _crosshairOn;

        // Свободная камера: до старта, на паузе, после конца партии
        private bool CameraFree =>
            _game == null || !_game.IsRunning || _game.IsPaused;

        //Мышь
        private bool _rotating;   // орбита — правая кнопка
        private bool _panning;    // пан — левая кнопка
        private Point _winLastPos;

        //Замеры производительности
        private readonly System.Diagnostics.Stopwatch _onFrameWatch = new();
        private double _onFrameSum;
        private int _onFrameCount;

        private static int _instances;

        // Изоляция слоёв ботов для поиска пропадающих кусков корабля
        private bool _botsSegmentsOn = true;   // слой 0: сегменты ботов
        private bool _botsShipsOn = true;   // слой 1: корабли ботов
        private bool _botsHalosOn = true;   // слой 2: ореолы ботов

        // ── NET ── сетевое состояние окна
        private SnakeGameShadow? _shadow;      // только у гостя
        private int _snapTick;
        // FIX NET-BIG: сборщик снапшотных чанков
        private readonly Snake3D.Net.SnapshotAssembler _snapAssembler = new();

        // FIX FREEZE-2: фоновый keepalive-рассыльщик. WPF-цикл тормозит при
        // свёрнутом окне — DispatcherTimer молчит, релей закрывает комнату
        // по таймауту. UI-поток только ОБНОВЛЯЕТ последний снапшот, отправку
        // держит фоновый таймер: пока LogicTick жив — он шлёт по своему
        // графику, таймер дублирует раз в 300 мс; при зависании UI — таймер
        // повторяет последний снапшот, поток не встаёт
        private System.Threading.Timer? _snapSendTimer;
        private byte[]? _lastSnapshotBytes;
        private long _lastSendMs;

        private int _lastSnapTick;      // FIX FREEZE-2: тик последнего снапшота — для чанков keepalive

        private bool _netL, _netR, _netU, _netD;
        private DateTime _lastNetKeyRefresh;
        private bool _netTapTurn;

        private bool _netGuest;

        // FIX SHIP: seat → индекс корабля из SHIPCFG; тень применяет модели по этому словарю
        private readonly Dictionary<int, int> _seatShips = new();

        private int _lastNetHealth = GameConfig.Health.MaxHits;

        private GameOptions? _hostOptions;

        // FIX SHIPCFG-IDEMPOTENT: последний применённый конфиг — повторные
        // пакеты раз в секунду не перестраивают части заново
        private Dictionary<int, int>? _lastShipsApplied;

        private GameOptions? _lastOpts; 

        // FIX FREEZE: логический тик хоста живёт на таймере диспетчера, а не в
        // рендер-цикле: рендер WPF останавливается при свёрнутом окне, и хост
        // замирал — гость фиксировал 13–17 с тишины, затем релей рвал комнату
        private DispatcherTimer? _logicTimer;
        private long _lastLogicMs;        
        private double _redrawEma;
        private double _lastRealPeriodMs = 0;

        public SnakeView(bool netGuest = false)
        {
            _netGuest = netGuest;
            _instances++;
            System.Diagnostics.Trace.WriteLine($"[SnakeView] создан экземпляр #{_instances} " +
                $"поток={Environment.CurrentManagedThreadId}\n" +
                new System.Diagnostics.StackTrace().ToString());   // ← стектрейс покажет КТО создал

            DarkTitle.Apply(this);
            InitializeComponent();
            NetSession.WarmUpRelay();   // FIX DISCOVER: ищем релей фоном, UI не замерзает
            Loaded += SnakeView_Loaded;
            Unloaded += SnakeView_Unloaded;
            Deactivated += SnakeView_Deactivated;
            _ = Task.Run(async () =>
            {
                await Task.Delay(2000);
                System.Diagnostics.Trace.WriteLine($"[Net] Relay selected: {NetSession.RelayHost}");
            });
        }

        //Порядок инициализации важен и всегда одинаков:
        //Создать SnakeViewport и вложить в WindowsFormsHost — только после этого у
        //контрола появится HWND и OCCT сможет инициализироваться(OnHandleCreated).

        //InitializeGameScene — нарисовать сетку, подогнать камеру.

        //Создать SnakeGame — конструктор загрузит
        //STEP-модели(голова, хвост, кристалл, мина) один раз.

        //Подписаться на ScoreChanged/GameOver — события из логики приходят из
        //игрового потока, поэтому внутри подписок стоит
        //Dispatcher.Invoke — принудительный переход в UI-поток для обращения
        //к WPF-элементам (ScoreText, StatusText).

        //SetBackgroundColor — фон сцены.

        //Reset() + Start() — построить сцену и запустить игру.

        //Подписать мышь на WinForms-события контрола (airspace!), клавиатуру — на WPF.

        //CompositionTarget.Rendering +=  — единый кадровый цикл:
        //WPF вызывает обработчик на каждом кадре композитора
        //(синхронно с частотой монитора, ~60 Гц).

        //Создать HudOverlay и следить за перемещением/размером окна,
        //чтобы оверлей ехал вместе с вьюпортом.

        private void SnakeView_Loaded(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_menuHandled) return;      // Loaded может сработать повторно
                _menuHandled = true;

                _viewport = new SnakeViewport();
                ViewportHost.Child = _viewport;

                try { _viewport.Proxy?.SetBackgroundColor(2, 2, 5); }   // тёмный космос СРАЗУ
                catch { }

                // ── NET ── гость: сцену строим ТОЛЬКО после прихода настроек хоста
                if (_netGuest)
                {
                    GameConfig.Ship.Selected = NetSession.HostShipIndex;

                    if (NetSession.Client != null)
                    {
                        NetSession.Client.OptionsReceived += OnNetOptions;

                        // OPTS: пакет мог прийти до подписки — забираем из кэша
                        var cached = NetSession.Client.TakeCachedOptions();
                        if (cached != null) OnNetOptions(cached);
                    }

                    StatusText.Text = "Сеть: ждём настройки хоста…";

                    // Фолбэк: хост старой сборки OPTS не шлёт — через 10 сек строим дефолт.
                    // Второй раз таймер объявлять нельзя — потому и «already defined»
                    var fallback = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
                    fallback.Tick += (s, e) =>
                    {
                        fallback.Stop();
                        if (_shadow == null)
                        {
                            System.Diagnostics.Trace.WriteLine("[Net] OPTS не дождались — строю дефолт");
                            BuildScene(new GameOptions
                            {
                                WallsOn = true,
                                Speed = 1.0,
                                ArenaSize = 120.0,
                                GridStep = 2.5
                            }, netGuest: true);
                        }
                    };
                    fallback.Start();
                    return;
                }

                // ── NET ── хост из лобби: сразу сцена, без основного меню
                if (NetSession.Role == NetRole.Host)
                {
                    SetupNetHostScene();
                    return;
                }

                // Меню — НЕ в Loaded: окно ещё не показано, ShowDialog падает
                // с InvalidOperationException (EnsureHandle после закрытия окна).
                // Откладываем до момента, когда окно реально на экране:
                // BeginInvoke выполнит ShowMenu после завершения загрузки.
                Dispatcher.BeginInvoke(new Action(ShowMenu),
                                       System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.ToString(), "Ошибка в Loaded");
            }
        }

        private void SnakeView_Deactivated(object? sender, EventArgs e)
        {
            // FIX FREEZE: хост не паузится при потере фокуса — свёрнутое окно
            // не должно останавливать рассылку снапшотов гостю
            if (NetSession.Role == NetRole.Host) return;

            if (_game is { IsRunning: true } && !_game.IsPaused)
            {
                _game.TogglePause();
                StatusText.Text = "Пауза — SPACE чтобы продолжить";
            }
        }

        // Вся инициализация, зависящая от опций меню. Вызывается через BeginInvoke:
        // к этому моменту окно показано, ShowDialog легален.
        private void ShowMenu()
        {
            try
            {
                if (!IsLoaded || _viewport?.Proxy == null) return;

                Audio.Service.StartMenuMusic();

                var menu = new MenuWindow { Owner = this };
                bool? res = menu.ShowDialog();
                Audio.Service.StopMenuMusic();

                if (menu.ExitRequested) { Close(); return; }

                BuildScene(menu.Options);   // ← весь вырезанный код переехал сюда
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.ToString(), "Ошибка в меню");
            }
        }

        // Постройка сцены по опциям: общий путь для меню и сетевого хоста
        private void BuildScene(GameOptions opt, bool netGuest = false)
        {
            // страховка: крестик/Esc отдают опции без CollectOptions —
            // если GameOptions не предзаполнен из хранилища, тут могут быть нули
            double arena = double.IsFinite(opt.ArenaSize) && opt.ArenaSize >= 60 ? opt.ArenaSize : 120.0;
            double grid = double.IsFinite(opt.GridStep) && opt.GridStep >= 1.0 ? opt.GridStep : 2.5;

            SetFullscreen(opt.Fullscreen);

            _netGuest = netGuest;          // признак гостя — из параметра
            if (!netGuest)
            {
                // Обычная игра из меню: гасим сетевые флаги. Но хост из лобби
                // проходит через ту же ветку — его роль затирать нельзя
                if (NetSession.Role != NetRole.Host)
                {
                    NetSession.Role = NetRole.None;
                    NetSession.MySeat = -1;
                    _netL = _netR = _netU = _netD = false;
                }
            }

            // 1. Сетка + единственная подгонка камеры (небо — внутри, после FitScene)
            _viewport!.InitializeGameScene(arena, grid);

            // 2. Логика игры: модели STEP грузятся один раз в конструкторе
            _game = new SnakeGame(_viewport.Proxy!, arena, grid,
                                  GameConfig.SegmentRadius, GameConfig.FoodRadius);

            // ── NET ── гость: модели загружены, Reset НЕ зовём — мир симулирует хост
            if (netGuest)
            {
                _viewport.Proxy!.SetBackgroundColor(2, 2, 5);
                _viewport.Proxy!.SetViewMode(1);

                _game.BuildSceneForGuest();
                _game.ApplyOptions(opt);

                _shadow = new SnakeGameShadow(_viewport.Proxy!, NetSession.MySeat, new SnakeGameShadow.Tuning
                {
                    SegmentRadius = GameConfig.SegmentRadius,
                    CrystalRadius = GameConfig.FoodRadius,
                    SuperRadius = GameConfig.SuperCrystalRadius,
                    ShellRadius = 2.0,
                    PickupSize = 1.0,
                    ProjectileSize = GameConfig.Weapon.ProjectileSize
                });

                if (NetSession.Client != null)
                {
                    NetSession.Client.SnapshotReceived += OnSnapshotReceived;
                    NetSession.Client.RoomClosed += OnRoomClosed;
                    NetSession.Client.ShipConfigReceived += OnShipConfig;   // FIX SHIP
                    NetSession.Client.PauseChanged += OnHostPauseChanged;   // FIX PAUSE
                }

                // Клавиатура та же, что у хоста: обработчик сам шлёт пакеты гостю
                PreviewKeyDown += SnakeView_PreviewKeyDown;
                PreviewKeyUp += SnakeView_PreviewKeyUp;

                // HUD как у хоста
                _hud = new HudOverlay();
                _hud.Owner = this;
                _hud.Show();
                UpdateHudPlacement();
                LocationChanged += (s, e) => UpdateHudPlacement();
                SizeChanged += (s, e) => UpdateHudPlacement();
                Closed += (s, ev) => { _hud?.Close(); _hud = null; };

                StatusText.Text = "Сеть: ждём снапшоты хоста…";
                CompositionTarget.Rendering -= OnFrame;     // страховка от двойной подписки
                CompositionTarget.Rendering += OnFrame;     // ← было " += ;"

                return;
            }

            _game.CrystalEaten += () => Audio.Service.PlaySfx("crystal1");
            _game.MineHit += () => Audio.Service.PlaySfx("explosion");
            _game.SuperSpawned += () => Audio.Service.PlaySfx("superCrystal");

            // Звук щита: четыре события из SnakeGame
            _game.ShieldSpawned += () => Audio.Service.PlaySfx("shieldSpawn");
            _game.ShieldTaken += () => Audio.Service.PlaySfx("shieldUp");
            _game.ShieldExpired += () => Audio.Service.PlaySfx("shieldDown");
            _game.ShieldWoreOff += () => Audio.Service.PlaySfx("shieldOff");

            _game.BoostSpawned += () => Audio.Service.PlaySfx("shieldSpawn");
            _game.BoostTaken += () => Audio.Service.PlaySfx("shieldUp");
            _game.BoostExpired += () => Audio.Service.PlaySfx("shieldDown");
            _game.BoostWoreOff += () => Audio.Service.PlaySfx("shieldOff");

            // Оружие: пикап на тех же сэмплах «появился/взял/пропал»,
            // мину сбили — взрыв, как при столкновении
            _game.WeaponSpawned += () => Audio.Service.PlaySfx("shieldSpawn");
            _game.WeaponTaken += () => Audio.Service.PlaySfx("shieldUp");
            _game.WeaponExpired += () => Audio.Service.PlaySfx("shieldDown");
            _game.ShotFired += () => Audio.Service.PlaySfx("shot");
            _game.MineDestroyed += () => Audio.Service.PlaySfx("explosion");

            _game.PortalSpawned += () => Audio.Service.PlaySfx("superCrystal");
            _game.PortalEntered += () => Audio.Service.PlaySfx("victory");

            // Здоровье: полоска в HUD + вспышки + звуки.
            // Frame() гоняется в CompositionTarget.Rendering, то есть в UI-потоке,
            // поэтому Dispatcher.Invoke здесь формально лишний — но стоит по образцу
            // остальных подписок: если тик когда-нибудь уедет в фоновый поток, не сломается.

            _game.HealthChanged += (hp) =>
                Dispatcher.Invoke(() => _hud?.UpdateHealth(hp, GameConfig.Health.MaxHits));
            _game.PlayerHit += () =>
                Dispatcher.Invoke(() =>
                {
                    _hud?.ShowRedFlash();
                    Audio.Service.PlaySfx("explosion");
                });
            _game.HitBlocked += () =>
                Dispatcher.Invoke(() =>
                {
                    _hud?.ShowBlueFlash();
                    Audio.Service.PlaySfx("shieldUp");
                });

            // 3. События логики приходят из кадрового цикла — в UI-поток через Dispatcher
            _game.ScoreChanged += (s, score) =>
                Dispatcher.Invoke(() =>
                {
                    ScoreText.Text = score.ToString();
                    ProgressText.Text = _game!.Mode == GameMode.Mission
                        ? $"Кристаллы: {_game.MissionLeft}/{_game.MissionTotal}"
                        : $"Кристаллы: {_game.Crystals.Count}";
                });

            _game.GameOver += (s, ev) =>
                Dispatcher.Invoke(() =>
                {
                    _finished = true;                 // чтобы Space сделал рестарт, а не Start()
                    _won = false;                     // смерть не победа
                    SaveRun();                        // рекорд пишется при любом исходе
                    SaveMissionProgress(won: false);
                    Audio.Service.StopFlight();
                    Audio.Service.StopMusic();          // Stop, не Pause — чтобы следующий старт дал новую музыку
                    Audio.Service.PlaySfx("gameover");
                    StatusText.Text = "Игра окончена! SPACE — рестарт · Esc — меню";
                });

            _game.Victory += (s, ev) => Dispatcher.Invoke(() =>
            {
                _finished = true;
                _won = true;
                SaveRun();
                SaveMissionProgress(won: true);
                Audio.Service.StopFlight();
                Audio.Service.StopMusic();
                Audio.Service.PlaySfx("victory");
                var t = TimeSpan.FromSeconds(_game!.PlayTime);
                bool isFinal = GameConfig.Mission.Level >= GameConfig.Mission.MaxLevel;
                StatusText.Text = $"Миссия выполнена! Очки: {_game.Score} Время: {t.Minutes:00}:{t.Seconds:00} " +
                                  $"SPACE — {(isFinal ? "новая кампания" : "следующая миссия")} · Esc — меню";

                _viewport.Proxy!.SetBackgroundColor(5, 5, 10);
            });

            _game.FiredAtPlayer += OnFiredAtPlayer;

            // 4. Опции ДО Reset: сцена строится сразу с учётом выбора.
            // Источник опций — opt из меню, отдельного _game.Options нет.
            _game.ApplyOptions(opt);
            GameConfig.Difficulty.Current = opt.Difficulty;

            // ── SAVE: запоминаем, за кого играем — без имени прогресс не пишется
            _missionName = opt.MissionName;

            if (NetSession.Role == NetRole.Host)
            {
                _hostOptions = opt;
                SendNetOptions(opt);

                // FIX SNAP-TICK: полный обработчик — BuildSnap + BroadcastBytes.
                // Раньше OnLogicTick только сбрасывал SnapshotReady, а LogicTick его
                // проверял (уже false) → снапшот не отправлялся. [Miss] 2-16 — отсюда.
                _game.OnLogicTick = () =>
                {
                    if (NetSession.Client == null) return;

                    // FIX: тик, который только что прошёл в Update()
                    _snapTick = _game.LogicTick;

                    // FIX CRYSTAL-DELTA: обновляем реестр кристаллов ДО сборки снапшота
                    NetSnapshot.SyncCrystals(_game.Crystals);

                    // FIX SHIPCFG: раз в 5 секунд — конфиг кораблей и опции
                    if (_snapTick % 60 == 0 && _hostOptions != null)
                    {
                        SendNetShipConfig();
                        SendNetOptions(_hostOptions);
                    }

                    var snap = BuildSnap(_snapTick);
                    var w = new LiteNetLib.Utils.NetDataWriter();
                    NetSnapshot.Write(w, snap);
                    byte[] bytes = w.CopyData();

                    _lastSnapshotBytes = bytes;
                    _lastSnapTick = _snapTick;
                    _lastSendMs = Environment.TickCount64;

                    try
                    {
                        // FIX NET-REDUNDANCY: Unreliable теряет 50%. Дублируем.
                        if (bytes.Length <= NetSnapshot.MaxDatagram)
                        {
                            BroadcastBytes(bytes);
                            BroadcastBytes(bytes);
                        }
                        else
                        {
                            foreach (var chunk in _snapAssembler.Split(_snapTick, bytes))
                            {
                                BroadcastBytes(chunk);
                                BroadcastBytes(chunk);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Trace.WriteLine($"[Net→] send failed: {ex.GetType().Name}: {ex.Message}");
                    }

                    System.Diagnostics.Trace.WriteLine($"[Net→] снапшот {_snapTick}, байт={bytes.Length}" +
                        (bytes.Length > NetSnapshot.MaxDatagram ? " → чанки" : ""));
                };
            }

            if (opt.Mode == GameMode.Mission)
            {
                // Миссия: StartMission перезапишет арену, еду и мины из конфига
                // уровня, сам вызовет Reset. autoStart: false — ждём Space, как в охоте
                _game.StartMission(opt.MissionResumeLevel, opt.MissionResumeScore,
                                   autoStart: false, playerName: opt.MissionName);
            }
            else
            {
                _game.Reset();
            }

            // Прицел: строим геометрию заранее, чтобы первый выстрел
            // не платил за сборку кольца. Включение — только при зарядах.
            _viewport.Proxy!.SetCrosshair(false, 0, 0, 0, GameConfig.Weapon.ProjectileRadius * 2.5);

            // 5. Камера на стартовую позицию корабля. Игра НЕ стартует:
            // стоит до Space, игрок может открыть Esc-меню и поменять опции.
            _viewport.Proxy!.SetBackgroundColor(2, 2, 5);
            _viewport.Proxy!.SetViewMode(opt.CockpitView ? 1 : 0);
            _viewport.Proxy!.FollowHead(0, snap: true);
            StatusText.Text = "Space - старт";

            // 6. Мышь — на WinForms-события контрола (airspace: WPF-события
            //    над нативным HWND не срабатывают). Клавиатура — на WPF.
            _viewport.MouseDown += Viewport_WinMouseDown!;
            _viewport.MouseMove += Viewport_WinMouseMove!;
            _viewport.MouseUp += Viewport_WinMouseUp!;
            _viewport.MouseWheel += Viewport_WinMouseWheel!;

            PreviewKeyDown += SnakeView_PreviewKeyDown;
            PreviewKeyUp += SnakeView_PreviewKeyUp;

            // ── NET ── хост: ввод гостей и закрытие комнаты
            if (NetSession.Role == NetRole.Host && NetSession.Client != null)
            {
                NetSession.Client.InputReceived += OnNetInput;
                NetSession.Client.RoomClosed += OnRoomClosed;
                NetSession.Client.GuestAdded += OnGuestAdded;
            }

            // 7. Единый кадровый цикл
            //_lastFrameTime = DateTime.UtcNow;
            CompositionTarget.Rendering -= OnFrame;
            CompositionTarget.Rendering += OnFrame;

            // Интервал таймера = фактический период логики игры. 
            // Раньше: 50 мс хардкодом при LogicInterval=65 — аккумулятор получал 50,
            // тик ждал 65, чередование «1–2 вызова на тик» с джиттером ±50 мс.
            // Теперь: таймер = LogicInterval → ровно 1 тик на вызов, снапшоты идут
            // стабильно каждые 65 мс, [Miss] пропущено тиков → 0.
            double li = _game?.LogicInterval ?? 0.05;
            _lastRealPeriodMs = li * 1000.0;   // FIX CLOCK-3c: семя EMA — номинал игры, а не константа
            _logicTimer = new DispatcherTimer(DispatcherPriority.Send)
            {
                Interval = TimeSpan.FromMilliseconds(li * 500.0)
            };
            _logicTimer.Tick += LogicTick;
            _logicTimer.Start();

            // FIX FREEZE-2: запуск фонового рассыльщика (см. поле выше)
            _snapSendTimer?.Dispose();
            _snapSendTimer = new System.Threading.Timer(_ =>
            {
                try
                {
                    var bytes = _lastSnapshotBytes;
                    if (bytes == null) return;
                    long now = Environment.TickCount64;
                    if (now - _lastSendMs < 300) return;   // UI жив — LogicTick шлёт сам

                    // FIX: большой снапшот тоже годится для keepalive — режем
                    // чанками того же тика, сборщик гостя их понимает
                    if (bytes.Length <= NetSnapshot.MaxDatagram)
                    {
                        BroadcastBytes(bytes);
                        BroadcastBytes(bytes);
                    }
                    else
                        foreach (var chunk in _snapAssembler.Split(_lastSnapTick, bytes))
                        {
                            BroadcastBytes(chunk);
                            BroadcastBytes(chunk);
                        }
                    _lastSendMs = now;                    
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine($"[Net→] keepalive: {ex.GetType().Name}: {ex.Message}");
                }
            }, null, 300, 300);

            // 8. HUD-оверлей
            _hud = new HudOverlay();
            _hud.Owner = this;
            _hud.Show();
            UpdateHudPlacement();
            LocationChanged += (s, e) => UpdateHudPlacement();
            SizeChanged += (s, e) => UpdateHudPlacement();
            Closed += (s, ev) => { _hud?.Close(); _hud = null; };
            _hud?.UpdateHealth(GameConfig.Health.MaxHits, GameConfig.Health.MaxHits);
        }

        // FIX FREEZE: логический тик хоста — не зависит от рендер-цикла.
        // Frame разбирает dt на фиксированные тики (20 Гц) внутри,
        // рассылка уходит на каждом помеченном тике — как раньше
        private void LogicTick(object? sender, EventArgs e)
        {
            if (_game == null) return;

            // FIX MENU-TICK: под модальным меню смерти DispatcherTimer продолжает
            // тикать — логика бежит и дорожает, TriggerGameOver срабатывает
            // повторно уже из-под диалога. Мир заморожен — тик не нужен,
            // но отметку времени обновляем, чтобы пауза не уехала в EMA
            if (_game.IsGameOver || _finished)
            {
                _lastLogicMs = Environment.TickCount64;
                return;
            }

            long now = Environment.TickCount64;
            double dtMs = _lastLogicMs == 0 ? _game.LogicInterval * 1000.0 : now - _lastLogicMs;
            _lastLogicMs = now;
            double dt = dtMs / 1000.0;
            if (dt > 0.25) dt = 0.25;
            if (dt < 0.001) dt = 0.001;

            _game.FrameLogic(dt);

            // FIX CLOCK-5: период тика = номинал, всегда. FrameLogic — аккумуляторная:
            // тики отстоят друг от друга ровно на LogicInterval в игровом времени.
            // Мерять зазоры между вызовами таймера бессмысленно и вредно: при
            // интервале в полтакта (32,5 мс, округляется до сетки 46,9) измерение
            // давало 46,9 вместо 66,7 — отсюда телепорты часов и провалы альфы
            _lastRealPeriodMs = _game.LogicInterval * 1000.0;
        }

        private static void BroadcastBytes(byte[] data)
        {
            var w = new LiteNetLib.Utils.NetDataWriter();
            w.Put(data);
            NetSession.Client?.Broadcast(w, LiteNetLib.DeliveryMethod.Unreliable);
        }

        private static double[] Flatten(IReadOnlyList<Point3D> pts)
        {
            var a = new double[pts.Count * 3];
            for (int i = 0; i < pts.Count; i++)
            { a[i * 3] = pts[i].X; a[i * 3 + 1] = pts[i].Y; a[i * 3 + 2] = pts[i].Z; }
            return a;
        }

        private void OnGuestAdded(int seat, string name)
        {
            if (_game == null || seat < 1 || seat > _game.Bots.Count) return;
            if (string.IsNullOrWhiteSpace(name)) return;
            _game.Bots[seat - 1].Name = name;
            System.Diagnostics.Trace.WriteLine(
                $"[Net] гость на месте {seat}: {name} → бот {seat - 1}");
        }

        // FIX NET-ONE: сбор снапшота v3 из состояния игры. Кодирует
        // NetSnapshot.Write, читает SnakeGameShadow.Apply — третья сторона
        private NetSnapshot.Snap BuildSnap(int tick)
        {
            var g = _game!;
            var s = new NetSnapshot.Snap
            {
                Tick = tick,
                // Гость берёт этот период как базу для span интерполяции.
                // Должен быть РЕАЛЬНЫЙ интервал, а не номинал из конфига —
                // иначе alpha упирается в 1.0 и ждёт (потом дёргается при следующем).
                PeriodMs = (float)_lastRealPeriodMs,
                RotMod = 3
            };

            // ── игрок-хост ──
            s.HostSegsXYZ = Flatten(g.PlayerSegments);
            s.HostPX = g.Head.X; s.HostPY = g.Head.Y; s.HostPZ = g.Head.Z;
            s.HostFX = g.Forward.X; s.HostFY = g.Forward.Y; s.HostFZ = g.Forward.Z;
            s.HostUX = g.Up.X; s.HostUY = g.Up.Y; s.HostUZ = g.Up.Z;
            s.HostShield = g.ProtectionActive;
            s.HostBoost = g.BoostActive;
            s.HostHealth = (int)g.Health;
            s.HostScore = (int)g.Score;
            s.HostAmmo = (int)g.Ammo;

            // ── боты. FIX NET-ONE: ForceFull — свой бот гостя (сид 1..N →
            // ид 0..N-1, как в OnNetInput: botIdx = seat - 1). Этим телом гость
            // управляет — его положение должно доезжать каждый тик, экономить
            // на нём нельзя. ИИ-боты идут по ротации: треть за тик
            int guestBots = NetSession.Client?.GuestCount ?? 0;
            foreach (var b in g.Bots)
            {
                var nb = new NetSnapshot.Bot
                {
                    Id = b.Id,
                    Alive = b.IsAlive,
                    ForceFull = b.Id < guestBots
                };
                if (b.IsAlive)
                {
                    nb.SegsXYZ = Flatten(b.Segments);
                    nb.FX = b.Forward.X; nb.FY = b.Forward.Y; nb.FZ = b.Forward.Z;
                    nb.UX = b.Up.X; nb.UY = b.Up.Y; nb.UZ = b.Up.Z;
                    nb.Shield = b.ShieldActive;
                    nb.Boost = b.BoostActive;
                    nb.Health = (int)b.Health;
                    nb.Score = (int)b.Score;
                    nb.Ammo = (int)b.Ammo;
                }
                s.Bots.Add(nb);
            }

            // ── списки арены: TrackList решает «менялся/не менялся» сам,
            // включая 3 тика повтора после изменения — переживание потери
            s.Crystals = NetSnapshot.TrackList("crystals", g.Crystals);
            s.Mines = NetSnapshot.TrackList("mines", g.Mines);
            s.Supers = NetSnapshot.TrackList("supers", g.SuperCrystals);
            s.Shields = NetSnapshot.TrackList("shields", g.Shields);
            s.Boosts = NetSnapshot.TrackList("boosts", g.Boosts);
            s.Weapons = NetSnapshot.TrackList("weapons", g.WeaponPickups);

            // ── снаряды: через публичные доступы, как в старом Write ──
            int pc = g.ProjectileCount;
            var pp = new double[pc * 3];
            var pd = new double[pc * 3];
            for (int i = 0; i < pc; i++)
            {
                var pos = g.GetProjectilePos(i);
                var dir = g.GetProjectileDir(i);
                pp[i * 3] = pos.X; pp[i * 3 + 1] = pos.Y; pp[i * 3 + 2] = pos.Z;
                pd[i * 3] = dir.X; pd[i * 3 + 1] = dir.Y; pd[i * 3 + 2] = dir.Z;
            }
            s.ProjPosXYZ = pp;
            s.ProjDirXYZ = pd;

            // ── лабиринт: только изменившиеся точки пути ──
            s.LabOpen = g.LabOpen;
            if (g.LabOpen) s.LabPts = NetSnapshot.TrackList("labpath", g.LabPath);

            // ── выстрелы за тик: выгружаем пачку из накопителя ──
            foreach (var a in NetSnapshot.DrainAttacks())
            {
                s.AtkSeat.Add(a.VictimSeat);
                s.AtkDirXYZ.Add(a.Dir.X); s.AtkDirXYZ.Add(a.Dir.Y); s.AtkDirXYZ.Add(a.Dir.Z);
                s.AtkPosXYZ.Add(a.From.X); s.AtkPosXYZ.Add(a.From.Y); s.AtkPosXYZ.Add(a.From.Z);
            }

            return s;
        }

        private void SetupNetHostScene()
        {
            try
            {
                var opt = new GameOptions
                {
                    Mode = GameMode.FreeHunt,
                    ArenaSize = 150.0,
                    GridStep = 5.0,
                    Speed = 1.0,              // множитель скорости; сверь со смыслом поля в ApplyOptions
                    CrystalCount = 200,
                    MinesCount = 100,
                    BotCount = 3,
                    WallsOn = true,
                    Difficulty = GameDifficulty.Normal,
                    CockpitView = false,
                    TapControl = false,
                    Fullscreen = false
                };
                _hostOptions = opt;
                BuildScene(opt);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.ToString(), "Ошибка сетевого хоста");
            }
        }

        private void SaveRun()
        {
            if (_runSaved || _game == null) return;
            _runSaved = true;
            HighScoresWindow.Add
            (
                new HighScoreEntry
                {
                    Mode = _game.Mode.ToString(),
                    Score = _game.Score,
                    Seconds = _game.PlayTime,
                    Date = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
                }
            );
        }

        // ── SAVE: прогресс кампании → missions.json.
        // won=true: сохраняем СЛЕДУЮЩУЮ миссию — резюм продолжит с неё.
        // won=false: сохраняем текущий уровень — рестарт с него же.
        // Внутри Save() стоит Math.Max, поэтому случайные повторные записи
        // прогресс не откатят
        private void SaveMissionProgress(bool won)
        {
            if (_game == null || _game.Mode != GameMode.Mission) return;
            if (string.IsNullOrWhiteSpace(_missionName)) return;   // Save() сам молчит на пустом имени

            if (won && GameConfig.Mission.Level >= GameConfig.Mission.MaxLevel)
            {
                _campaignDone = true;
                // resetLevel: Math.Max не даст записать 1 поверх MaxLevel
                MissionSaveStore.Save(_missionName, 1, _game.Score, resetLevel: true);
                return;
            }

            int savedLevel = won
                ? Math.Min(GameConfig.Mission.Level + 1, GameConfig.Mission.MaxLevel)
                : GameConfig.Mission.Level;


            MissionSaveStore.Save(_missionName, savedLevel, _game.Score);
            System.Diagnostics.Trace.WriteLine(
                $"[Save] прогресс: игрок={_missionName}, миссия={savedLevel}, счёт={_game.Score}");
        }

        private void SnakeView_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            System.Diagnostics.Trace.WriteLine(
                $"[Key] {e.Key}, role={NetSession.Role}, netGuest={_netGuest}");
            // ── NET ── гость: клавиши уходят пакетами на хост
            if (NetSession.Role == NetRole.Guest || _netGuest)
            {
                switch (e.Key)
                {
                    case Key.A: case Key.Left: if (!_netL) { _netL = true; NetSession.Client?.SendInput(InputCode.Left); } break;
                    case Key.D: case Key.Right: if (!_netR) { _netR = true; NetSession.Client?.SendInput(InputCode.Right); } break;
                    case Key.W: case Key.Up: if (!_netU) { _netU = true; NetSession.Client?.SendInput(InputCode.Up); } break;
                    case Key.S: case Key.Down: if (!_netD) { _netD = true; NetSession.Client?.SendInput(InputCode.Down); } break;
                    case Key.T:
                        if (!e.IsRepeat) NetSession.Client?.SendInput(InputCode.ToggleWalls);
                        break;
                    case Key.LeftCtrl:
                    case Key.RightCtrl:
                        if (!e.IsRepeat) NetSession.Client?.SendInput(InputCode.Fire);
                        break;
                    case Key.E:
                        if (!e.IsRepeat) _viewport?.Proxy?.ToggleViewMode();
                        break;
                    case Key.R:
                        if (!e.IsRepeat)
                        {
                            _netTapTurn = !_netTapTurn;
                            NetSession.Client?.SendInput(
                                _netTapTurn ? InputCode.TapModeOn : InputCode.TapModeOff);
                            StatusText.Text = _netTapTurn
                                ? "Поворот: тап 90° + плавный (R — переключить)"
                                : "Поворот: только плавный (R — переключить)";
                        }
                        break;
                }
                e.Handled = true;
                return;
            }

            if (_game == null) return;

            switch (e.Key)
            {
                case Key.Space:
                    if (_game.IsPaused)
                    {
                        _game.TogglePause();
                        _viewport?.Proxy!.FollowHead(0, snap: true);   // камеру за голову мгновенно
                        StatusText.Text = "Идёт игра!";
                        break;
                    }
                    else if (_game.IsGameOver || _finished)
                    {
                        _lastSnapshotBytes = null;
                        _lastSnapTick = 0;

                        _finished = false;
                        _runSaved = false;

                        if (_game.Mode == GameMode.Mission && !_campaignDone)
                        {
                            // Победа в миссии: Space = следующая миссия.
                            // NextMission сам решит — уровень+1 или финал
                            if (_won)
                            {
                                _won = false;
                                _game.NextMission();
                                _campaignDone = _game.CampaignDone;   // финал последней миссии → флаг из игры
                                _viewport?.Proxy?.SetBackgroundColor(2, 2, 5);
                                SnapCameraAfterReset();
                                if (_game.IsRunning)
                                {
                                    Audio.Service.StartMusic();
                                    Audio.Service.StartFlight();
                                    StatusText.Text = "Идёт игра!";
                                }
                                break;
                            }
                            else
                            {
                                // смерть: рестарт текущего уровня
                                _game.StartMission(GameConfig.Mission.Level, 0, autoStart: false);
                                _viewport?.Proxy?.SetBackgroundColor(2, 2, 5);
                                SnapCameraAfterReset();
                                StatusText.Text = "Space — старт";
                                break;
                            }
                        }

                        if (_campaignDone)
                        {
                            // Кампания пройдена: Space — новая кампания с миссии 1
                            _campaignDone = false;
                            _won = false;
                            _game.StartMission(1, 0, autoStart: false);
                            StatusText.Text = "Space — старт";
                            break;
                        }

                        _won = false;
                        _game.Reset();                          // FreeHunt: как раньше
                        _viewport?.Proxy?.SetBackgroundColor(2, 2, 5);
                        SnapCameraAfterReset();
                        StatusText.Text = "Space - старт";
                    }
                    else if (_game.IsRunning)
                    {
                        _game.TogglePause();                    // ← Space паузит на ходу
                        StatusText.Text = "Пауза — SPACE чтобы продолжить";
                    }
                    else if (!_game.IsRunning)
                    {
                        _won = false;              // флаги прошлого исхода — в ноль
                        _finished = false;
                        _runSaved = false;

                        // FIX SHIP: при старте сетевой игры — одеть ботов в корабли гостей
                        // и разослать конфиг ДО первого снапшота
                        if (NetSession.Role == NetRole.Host)
                        {
                            _game.PrepareNetShips(CollectSeatShips());
                            _game.Reset();
                            SnapCameraAfterReset();
                            SendNetShipConfig();
                            if (_hostOptions != null) SendNetOptions(_hostOptions);
                        }


                        _game.Start();
                        Audio.Service.StartMusic();
                        Audio.Service.StartFlight();
                        StatusText.Text = "Идёт игра!";
                    }
                    break;
                case Key.A: case Key.Left: _game.StartTurn(1); break;
                case Key.D: case Key.Right: _game.StartTurn(2); break;
                case Key.W: case Key.Up: _game.StartTurn(3); break;
                case Key.S: case Key.Down: _game.StartTurn(4); break;
                case Key.E:
                    if (e.IsRepeat) break;
                    _viewport?.Proxy?.ToggleViewMode();
                    if (CameraFree)
                        _viewport?.Proxy?.FollowHead(0, snap: true);
                    break;
                case Key.P:
                    if (e.IsRepeat) break;
                    _game.TogglePause();
                    StatusText.Text = _game.IsPaused ? "Пауза — P чтобы продолжить" : "Идёт игра!";
                    break;
                case Key.R:
                    if (e.IsRepeat) break;
                    _game.TapTurnEnabled = !_game.TapTurnEnabled;
                    StatusText.Text = _game.TapTurnEnabled ? "Тап-поворот: ВКЛ" : "Тап-поворот: ВЫКЛ";
                    break;
                case Key.T:
                    if (e.IsRepeat) break;
                    _game.ToggleWalls();
                    StatusText.Text = _game.WallsOff
                        ? "Режим: без стен — границу показывает подсветка"
                        : "Стены: ВКЛ";
                    break;
                case Key.Escape:
                    if (e.IsRepeat) break;
                    if (_game == null) break;

                    bool canMenu = true;

                    if (canMenu && _game.IsRunning && !_game.IsPaused)
                    {
                        _game.TogglePause();                          // паузим, если игра шла
                    }

                    // FIX PAUSE: гость должен знать, что хост в меню —
                    // иначе его часы экстраполируют и мир улетает за стену
                    bool wasNetPause = NetSession.Role == NetRole.Host && _game.IsRunning;   // FIX PAUSE
                    if (wasNetPause)
                        BroadcastPause(1);

                    if (canMenu)
                    {
                        // игра ещё не стартовала — показываем полное меню (можно выбрать режим),
                        // на паузе — меню паузы (кнопка «Продолжить»)
                        bool paused = _game.IsPaused;
                        bool lobbyLike = !_game.IsRunning && !_game.IsPaused;   // лобби: до старта И после конца партии

                        if (lobbyLike)
                            Audio.Service.StartMenuMusic();   // лобби: тема меню — в т.ч. после проигрыша
                        var menu = new MenuWindow(pauseMode: paused, fullscreen: _fullscreen) { Owner = this };
                        menu.ShowDialog();

                        Audio.Service.StopMenuMusic();   // меню закрылось — тема уходит в любом случае

                        // FIX PAUSE: снятие паузы в сети — во всех исходах, кроме «Выход»
                        // (при Close() сессия умрёт, гостю пауза уже не нужна)
                        if (wasNetPause && !menu.ExitRequested)
                            BroadcastPause(0);

                        if (menu.DialogResult == true)
                        {
                            if (menu.Resumed)
                            {
                                if (paused)
                                {
                                    // «Продолжить» из паузы: снимаем паузу — раньше этого не было
                                    _game.TogglePause();
                                    _viewport?.Proxy?.FollowHead(0, snap: true);
                                    StatusText.Text = "Идёт игра!";
                                }
                                else
                                {
                                    // «Продолжить» до старта: ничего не пересоздаём
                                    StatusText.Text = "Space — старт";
                                }
                            }
                            else
                            {
                                // выбрали режим (Hunt/Mission) — работает и из паузы, и из лобби:
                                // применяем опции, готовим партию, но НЕ запускаем — старт по Space
                                _finished = false;
                                _game.ApplyOptions(menu.Options);
                                GameConfig.Difficulty.Current = menu.Options.Difficulty;
                                _missionName = menu.Options.MissionName;

                                if (menu.Options.Mode == GameMode.Mission)
                                    _game.StartMission(menu.Options.MissionResumeLevel,
                                        menu.Options.MissionResumeScore,
                                        autoStart: false,
                                        playerName: menu.Options.MissionName);
                                else
                                    _game.Reset();
                                SnapCameraAfterReset();          // ← и здесь тоже: вместо прямого FollowHead
                                _viewport?.Proxy!.SetViewMode(menu.Options.CockpitView ? 1 : 0);
                                SetFullscreen(menu.Options.Fullscreen);
                                StatusText.Text = "Space — старт";
                            }
                        }
                        else if (menu.ExitRequested)              // только явный «Выход»
                        {
                            Audio.Service.StopMusic();
                            Audio.Service.StopFlight();
                            Close();
                        }
                        else
                        {
                            StatusText.Text = paused ? "Пауза — SPACE чтобы продолжить" : "Space — старт";
                        }
                    }
                    break;
                case Key.F:
                    if (e.IsRepeat) break;
                    _markersOn = !_markersOn;
                    StatusText.Text = _markersOn ? "Маркеры: ВКЛ" : "Маркеры: ВЫКЛ";
                    break;
                case Key.G:
                    if (e.IsRepeat) break;
                    SetFullscreen(!_fullscreen);
                    StatusText.Text = _fullscreen
                        ? "Полный экран: ВКЛ — G чтобы выйти"
                        : "Полный экран: ВЫКЛ";
                    break;
                case Key.LeftCtrl:
                case Key.RightCtrl:
                    _game.Fire();     // тап — один выстрел, удержание — очередь
                                      // с частотой FireCooldown: повторные события
                                      // гасятся кулдауном внутри Fire()
                    break;


                //////// Диагностика ботов
                case Key.Q:
                    _viewport?.PickHole();
                    e.Handled = true;
                    break;
                case Key.D2:
                case Key.NumPad2:
                    _game.ToggleBotTailHide();
                    e.Handled = true;
                    break;
                case Key.D3:
                case Key.NumPad3:
                    _game.ClearSegmentOffsets();
                    e.Handled = true;
                    break;
                case Key.D4:
                case Key.NumPad4:
                    _game.DumpSegmentAspects();
                    e.Handled = true;
                    break;
                case Key.D5:
                    _game.UpdateViewerOnly();   // внутри: _aisContext()->UpdateCurrentViewer();
                    e.Handled = true;
                    break;
                case Key.D6:
                case Key.NumPad6:
                    _game.ToggleBotNecks();
                    e.Handled = true;
                    break;
                case Key.D7:
                    _game.ToggleBotLayer(0);
                    e.Handled = true;
                    break;
                case Key.D8:
                    _game.ToggleBotLayer(1);
                    e.Handled = true;
                    break;
                case Key.D9:
                    _game.ToggleBotLayer(2);
                    e.Handled = true;
                    break;

            }
        }

        private void SnakeView_PreviewKeyUp(object sender, KeyEventArgs e)
        {
            // ── обычная игра: гасим удержания игрока — иначе скорость поворота
            //    включённая в StartTurn, никогда не остановится
            if (NetSession.Role != NetRole.Guest && !_netGuest)
            {
                if (_game == null) return;
                switch (e.Key)
                {
                    case Key.A: case Key.Left: _game.ReleaseTurn(1); break;
                    case Key.D: case Key.Right: _game.ReleaseTurn(2); break;
                    case Key.W: case Key.Up: _game.ReleaseTurn(3); break;
                    case Key.S: case Key.Down: _game.ReleaseTurn(4); break;
                }
                return;
            }

            // ── NET ── гость: отпуска клавиш уходят пакетами на хост
            switch (e.Key)
            {
                case Key.A: case Key.Left: if (_netL) { _netL = false; NetSession.Client?.SendInput(InputCode.ReleaseFlag | InputCode.Left); } break;
                case Key.D: case Key.Right: if (_netR) { _netR = false; NetSession.Client?.SendInput(InputCode.ReleaseFlag | InputCode.Right); } break;
                case Key.W: case Key.Up: if (_netU) { _netU = false; NetSession.Client?.SendInput(InputCode.ReleaseFlag | InputCode.Up); } break;
                case Key.S: case Key.Down: if (_netD) { _netD = false; NetSession.Client?.SendInput(InputCode.ReleaseFlag | InputCode.Down); } break;
            }
        }

        //Считает реальное время кадра и передаёт его в игру.
        //Внутри Frame идёт разбор на фиксированные логические тики(20 Гц)
        //плюс рендер каждый кадр.

        //Ограничитель dt > 0.5 защищает от «прыжка во времени»
        //после сна системы или сворачивания окна: без него аккумулятор логики
        //получил бы полминуты сразу и змейка мгновенно врезалась бы в стену.

        //HUD обновляется не каждый кадр, а раз в ~30 мс — проекция 50 кристаллов
        //в пиксели дешевле частоты кадров не требует.

        private void OnFrame(object? sender, EventArgs e)
        {
            _onFrameWatch.Restart();

            // ── NET ── гость: кадр рисует тень, локальной логики нет
            if (_netGuest || NetSession.Role == NetRole.Guest || _shadow != null)
            {
                // FIX: TickRender обязан идти каждый кадр и у гостя —
                // Apply только кладёт данные в буферы, вся расстановка
                // сегментов, кораблей и камеры живёт в TickRender.
                // FIX 2: try/catch — если свой бот умер или хост сделал Reset,
                // FollowHead по несуществующему слоту не должен уносить процесс
                try
                {
                    _shadow?.TickRender();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine("[Shadow] ошибка TickRender: " + ex);
                }

                // FIX INPUT-KEEPALIVE v2: каждые 50 мс шлём ПОЛНОЕ состояние всех 4 клавиш —
                // и нажатые, и отпущенные. Потерянный UP-пакет самовосстанавливается
                // следующим keepalive через 50 мс (было 250 мс + ожидание нового нажатия).
                // Расход: 4 × 20 Гц × 2 байта = 160 байт/сек — шум на фоне снапшота.
                // Именно это убирает «залипание руля»: гость в сети, но один ReleaseFlag
                // терялся — и бот крутился вечно, потому что UP не дублировался.
                if ((DateTime.UtcNow - _lastNetKeyRefresh).TotalMilliseconds >= 50)
                {
                    _lastNetKeyRefresh = DateTime.UtcNow;
                    var c = NetSession.Client;
                    if (c != null)
                    {
                        // Битовая OR двух byte даёт int. В const-выражении компилятор
                        // применяет narrowing к byte — но в тернарнике с runtime-условием
                        // (_netL) common type становится int, SendInput(byte) не принимает.
                        // Явный каст в byte возвращает нужный тип.
                        const byte RelLeft = (byte)(InputCode.ReleaseFlag | InputCode.Left);
                        const byte RelRight = (byte)(InputCode.ReleaseFlag | InputCode.Right);
                        const byte RelUp = (byte)(InputCode.ReleaseFlag | InputCode.Up);
                        const byte RelDown = (byte)(InputCode.ReleaseFlag | InputCode.Down);

                        c.SendInput(_netL ? InputCode.Left : RelLeft);
                        c.SendInput(_netR ? InputCode.Right : RelRight);
                        c.SendInput(_netU ? InputCode.Up : RelUp);
                        c.SendInput(_netD ? InputCode.Down : RelDown);
                    }
                }


                // ПУНКТ 2: HUD гостя — данные из снапшота, тот же тик ~30 мс, что у хоста
                if ((DateTime.UtcNow - _lastHudUpdate).TotalMilliseconds >= 30 && _shadow != null)
                {
                    _lastHudUpdate = DateTime.UtcNow;

                    ScoreText.Text = _shadow.MyScore.ToString();
                    ProgressText.Text = $"Заряды: {_shadow.MyAmmo}" + (_shadow.MyShield ? " · ЩИТ" : "") + (_shadow.MyBoost ? " · БУСТ" : "");
                    var t = TimeSpan.FromSeconds(_shadow.HostTimeSec);
                    TimeText.Text = $"{t.Minutes:00}:{t.Seconds:00}";

                    if (_shadow.MyDead)
                        StatusText.Text = "Ты уничтожен — ждём рестарт хоста";
                    else
                        StatusText.Text = "Сеть: игра идёт";

                    // FIX CROSSHAIR: перекрестье оверлея — только в кабине, с зарядами, живым
                    bool cockpitNow = _viewport?.Proxy != null && _viewport.Proxy.IsCockpitView();
                    _hud?.ShowCrosshair(cockpitNow && !_shadow.MyDead);

                    // FIX CROSSHAIR: прицел гостя — как у хоста: кабина + заряды + жив
                    double ax = 0, ay = 0, az = 0;
                    bool wantCross = cockpitNow && _shadow.MyAmmo > 0 && !_shadow.MyDead
                                     && _shadow.TryGetAimPoint(out ax, out ay, out az);
                    if (wantCross && !_crosshairOn)
                    {
                        _crosshairOn = true;
                        _viewport!.Proxy!.SetCrosshair(true, ax, ay, az,
                            GameConfig.Weapon.ProjectileRadius * 2.5);
                    }
                    else if (wantCross)
                    {
                        _viewport!.Proxy!.MoveCrosshair(ax, ay, az);
                    }
                    else if (_crosshairOn)
                    {
                        _crosshairOn = false;
                        _viewport?.Proxy?.SetCrosshair(false, 0, 0, 0, 1.0);
                    }

                    // FIX ATTACK: подсветка направления атаки. Геометрия — как у хоста:
                    // точка выстрела проецируется на экран, 0° — верх, по часовой.
                    // Стрелок за камерой — дуга снизу
                    if (_shadow.MyUnderAttack)
                    {
                        _shadow.MyUnderAttack = false;
                        if (_viewport?.Proxy != null)
                        {
                            double w = ViewportHost.ActualWidth;
                            double h = ViewportHost.ActualHeight;
                            double cx = w / 2, cy = h / 2;
                            int sx = 0, sy = 0; bool inFront = false;
                            bool ok = _viewport.Proxy.ProjectToScreen(
                                _shadow.AttackFromX, _shadow.AttackFromY, _shadow.AttackFromZ,
                                ref sx, ref sy, ref inFront);
                            if (ok && inFront)
                            {
                                double syTop = h - sy;
                                double angle = Math.Atan2(sx - cx, cy - syTop) * 180.0 / Math.PI;
                                _hud?.ShowAttackFlash(angle, cx, cy);
                            }
                            else
                            {
                                _hud?.ShowAttackFlash(180.0, cx, cy);
                            }
                        }
                    }

                    // дельта health → вспышки: упало — красная; восстановилось под щитом — синяя
                    int hp = _shadow.MyHealth;
                    if (hp < _lastNetHealth) { _hud?.ShowRedFlash(); }
                    else if (hp > _lastNetHealth && _shadow.MyShield) { _hud?.ShowBlueFlash(); }
                    if (hp != _lastNetHealth)
                    {
                        _lastNetHealth = hp;
                        _hud?.UpdateHealth(hp, GameConfig.Health.MaxHits);
                    }
                }

                var swRedraw = System.Diagnostics.Stopwatch.StartNew();
                _viewport?.Proxy?.Redraw();
                try { _viewport?.Proxy?.LogCullStats(); } catch { }
                swRedraw.Stop();
                _redrawEma = _redrawEma <= 0 ? swRedraw.Elapsed.TotalMilliseconds
                                             : _redrawEma * 0.9 + swRedraw.Elapsed.TotalMilliseconds * 0.1;

                _onFrameWatch.Stop();
                return;
            }

            if (_game == null) return;

            _game.SuppressCamera = CameraFree;   // рендер узнаёт режим камеры до кадра

            // FIX RENDER-SPLIT: Frame() теперь только логика (15 Hz), поэтому Render
            // нужно звать явно из OnFrame (60 Hz). Раньше Render был внутри Frame —
            // и корабль/камера обновлялись 15 раз/сек, отсюда «рывки при повороте».
            _game.FrameRender();            

            // Прицельное кольцо: точка мира, куда прилетит снаряд.
            // Кольцо видно только с зарядами — пустой ствол не рисует цель.
            if (_viewport?.Proxy != null && _game.Ammo > 0 && _game.IsRunning && !_game.IsPaused)
            {
                Point3D aim = ComputeAim();
                _game.SetAimPoint(aim);

                if (!_crosshairOn)
                {
                    _crosshairOn = true;
                    _viewport.Proxy.SetCrosshair(true, aim.X, aim.Y, aim.Z,
                        GameConfig.Weapon.ProjectileRadius * 2.5);
                }
                else
                    _viewport.Proxy.MoveCrosshair(aim.X, aim.Y, aim.Z);
            }
            else if (_crosshairOn)
            {
                _crosshairOn = false;
                _viewport?.Proxy?.SetCrosshair(false, 0, 0, 0, 1.0);
            }

            // HUD — как раньше, раз в ~30 мс
            if ((DateTime.UtcNow - _lastHudUpdate).TotalMilliseconds >= 30)
            {
                _lastHudUpdate = DateTime.UtcNow;
                UpdateHudVisuals(); // содержимое бывшего OnRenderFrame после _game.Render()

                var t = TimeSpan.FromSeconds(_game.PlayTime);
                TimeText.Text = $"{t.Minutes:00}:{t.Seconds:00}";
            }

            _onFrameWatch.Stop();
            _onFrameSum += _onFrameWatch.Elapsed.TotalMilliseconds;
            if (++_onFrameCount >= 60)
            {
                System.Diagnostics.Trace.WriteLine(
                    $"OnFrame: {_onFrameSum / _onFrameCount:F2} мс | " +
                    $"треугольников/кристалл: {_viewport?.Proxy?.CrystalTriangleCount ?? -1} | " +
                    $"объектов на сцене: {_viewport?.Proxy?.InteractiveObjectCount ?? -1}");
                _onFrameSum = 0;
                _onFrameCount = 0;
            }
        }

        //UpdateHudVisuals — содержимое оверлея:
        //в режиме обзора прицел скрыт, маркеры пустые;

        //в кабине для каждого кристалла вызывается
        //Proxy.ProjectToScreen(x, y, z, ...) — проекция 3D-точки в пиксели вьюпорта.
        //Точка показывается, только если она перед камерой (inFront) и внутри
        //прямоугольника экрана.Координата sy приходят из OCCT с origin
        //в нижнем углу, поэтому в WPF её переворачивают: ys.Add(h - sy).
        private void UpdateHudVisuals()
        {
            if (_hud == null) return;

            // Заряды: обновляем вместе с HUD-тиком (30 мс), без отдельного таймера
            ProgressText.Text = _game?.Mode == GameMode.Mission
                ? $"Кристаллы: {_game.MissionLeft}/{_game.MissionTotal} · Заряды: {_game.Ammo}"
                : $"Кристаллы: {_game?.Crystals.Count} · Заряды: {_game?.Ammo}";

            bool cockpit = _viewport?.Proxy != null && _viewport.Proxy.IsCockpitView();
            _hud.ShowCrosshair(cockpit);

            if (!_markersOn)   // маркеры выключены — очищаем и выходим
            {
                _hud.UpdateCrystalMarkers(new List<double?>(), new List<double>());
                return;
            }

            var crystals = _game?.Crystals;
            var xs = new List<double?>();
            var ys = new List<double>();

            double w = ViewportHost.ActualWidth;
            double h = ViewportHost.ActualHeight;

            foreach (var c in crystals!)
            {
                int sx = 0, sy = 0;
                bool inFront = false;
                bool ok = _viewport!.Proxy!.ProjectToScreen(c.X, c.Y, c.Z, ref sx, ref sy, ref inFront);

                if (ok && inFront && sx >= 0 && sx <= w && sy >= 0 && sy <= h)
                {
                    xs.Add(sx);
                    ys.Add(h - sy);   // из нижней системы координат в верхнюю
                }
                else
                {
                    xs.Add(null);
                    ys.Add(0);
                }
            }

            _hud.UpdateCrystalMarkers(xs, ys);
        }

        private void OnFiredAtPlayer(Point3D from)
        {
            if (_hud == null || _viewport?.Proxy == null) return;

            int sx = 0, sy = 0;
            bool inFront = false;
            double w = ViewportHost.ActualWidth;
            double h = ViewportHost.ActualHeight;

            bool ok = _viewport.Proxy.ProjectToScreen(from.X, from.Y, from.Z, ref sx, ref sy, ref inFront);
            double cx = w / 2, cy = h / 2;

            if (ok && inFront)
            {
                // y в верхнюю систему — как в UpdateHudVisuals
                double syTop = h - sy;

                // Стрелок в переднем полупространстве — дуга в его сторону.
                // 0 — угроза сверху экрана, растёт по часовой.
                // За краем экрана тоже показываем: полувышедший стрелок —
                // полезная информация, в отличие от маркеров кристаллов
                double angle = Math.Atan2(sx - cx, cy - syTop) * 180.0 / Math.PI;
                _hud.ShowAttackFlash(angle, cx, cy);
            }
            else
            {
                // Стрелок за камерой — дуга снизу: «угроза сзади»
                _hud.ShowAttackFlash(180.0, cx, cy);
            }
        }

        //Полноэкранный режим
        private void SetFullscreen(bool on)
        {
            if (_fullscreen == on) return;
            _fullscreen = on;

            if (on)
            {
                WindowStyle = WindowStyle.None;         //1. Убрали рамку
                ResizeMode = ResizeMode.NoResize;       //2. Не перетаскиваем
                WindowState = WindowState.Maximized;    //3. Развернули
            }
            else
            {
                WindowState = WindowState.Normal;
                WindowStyle = WindowStyle.SingleBorderWindow;
                ResizeMode = ResizeMode.CanResize;
            }
            // HUD переставит себя сам
        }

        //UpdateHudPlacement — геометрическая привязка оверлея:
        //ViewportHost.PointToScreen переводит верхний левый угол хоста
        //в экранные координаты, оверлей(отдельное безрамочное окно)
        //ставится точно поверх.Вызывается при LocationChanged и SizeChanged.
        private void UpdateHudPlacement()
        {
            if (_hud == null) return;
            var p = ViewportHost.PointToScreen(new Point(0, 0));
            _hud.Left = p.X;
            _hud.Top = p.Y;
            _hud.Width = ViewportHost.ActualWidth;
            _hud.Height = ViewportHost.ActualHeight;
            _hud.PlaceCrosshair(ViewportHost.ActualWidth / 2, ViewportHost.ActualHeight / 2);
        }

        private void Viewport_WinMouseDown(object sender, WF.MouseEventArgs e)
        {
            if (_viewport?.Proxy == null) return;

            // MouseWheel в WinForms уходит только контролу в фокусе
            _viewport.Focus();

            if (!CameraFree) return;        // игра идёт — мышь на камеру не влияет

            int vy = _viewport.Height - e.Y;   // OCCT: ось Y снизу вверх

            if (e.Button == WF.MouseButtons.Left)
            {
                _panning = true;
                _winLastPos = new Point(e.X, e.Y);   // чтобы первый Pan не дёргался
            }
            else if (e.Button == WF.MouseButtons.Right)
            {
                _rotating = true;
                _viewport.Proxy.StartHeadOrbit(e.X, vy);
            }
        }

        private void Viewport_WinMouseMove(object sender, WF.MouseEventArgs e)
        {
            if (_viewport?.Proxy == null) return;
            if (!_panning && !_rotating) return;
            if (!CameraFree) { _panning = _rotating = false; return; }   // стартовали прямо во время действия

            int vy = _viewport.Height - e.Y;

            if (_panning && e.Button == WF.MouseButtons.Left)
            {
                // Пан: смещение в координатах OCCT — по Y знак переворачивается
                _viewport.Proxy.Pan(e.X - (int)_winLastPos.X, (int)_winLastPos.Y - e.Y);
            }
            else if (_rotating && e.Button == WF.MouseButtons.Right)
            {
                _viewport.Proxy.Rotate(e.X, vy);
            }
            else return;

            _winLastPos = new Point(e.X, e.Y);
        }

        private void Viewport_WinMouseUp(object sender, WF.MouseEventArgs e)
        {
            _panning = false;
            _rotating = false;
            // SuppressCamera больше не трогаем — им управляет CameraFree в OnFrame
        }

        private void Viewport_WinMouseWheel(object sender, WF.MouseEventArgs e)
        {
            if (_viewport?.Proxy == null) return;
            if (!CameraFree) return;
            double factor = Math.Pow(1.25, e.Delta / 120.0);
            _viewport.Proxy.ZoomBy(factor);
        }

        private void SnakeView_Unloaded(object sender, RoutedEventArgs e)
        {
            CompositionTarget.Rendering -= OnFrame;

            // FIX FREEZE: таймер тиков останавливаем вместе с окном
            _logicTimer?.Stop();
            _logicTimer = null;
            _snapSendTimer?.Dispose();

            // ── NET ── снятие подписок
            if (NetSession.Client != null)
            {
                if (_netGuest)
                {
                    NetSession.Client.SnapshotReceived -= OnSnapshotReceived;
                    NetSession.Client.RoomClosed -= OnRoomClosed;
                    NetSession.Client.ShipConfigReceived -= OnShipConfig;   // FIX SHIP
                    NetSession.Client.OptionsReceived -= OnNetOptions;
                }
                if (!_netGuest)
                {
                    NetSession.Client.InputReceived -= OnNetInput;
                    NetSession.Client.RoomClosed -= OnRoomClosed;
                    NetSession.Client.GuestAdded -= OnGuestAdded;
                }
                NetSession.Client.PauseChanged -= OnHostPauseChanged;
            }
            _hud?.Close();
            _hud = null;
        }

        // Снап камеры ПОСЛЕ первого кадра: Reset оставляет деталям корабля placement
        // конца прошлой партии, FollowHead до рендера читает этот «завал».
        // Background-приоритет выполняется после callbacks рендера текущего кадра —
        // к этому моменту Frame() уже выставил корабль ровно.
        private void SnapCameraAfterReset()
        {
            Dispatcher.BeginInvoke(new Action(() =>
                _viewport?.Proxy?.FollowHead(0, snap: true)),
                DispatcherPriority.Background);
        }

        // Точка прицела: голова + интерполированный курс × дистанция.
        // Берём текущую позицию корабля из игры — снаряд летит «в прицел»,
        // который виден игроку.
        private Point3D ComputeAim()
        {
            if (_game == null) return new Point3D(0, 0, 0);
            var f = _game.Forward;
            double d = GameConfig.Weapon.AimDistance;               
            return new Point3D(
                _game.Head.X + f.X * d,
                _game.Head.Y + f.Y * d,
                _game.Head.Z + f.Z * d);
        }

        //// ── NET ── гостевая сцена: сетка/арена, тень слушает снапшоты и рисует мир хоста
        //private void SetupGuestScene()GameConfig.Weapon.AimDistance;
        //{
        //    double arena = 120.0;
        //    double grid = 2.5;
        //    _viewport!.InitializeGameScene(arena, grid);

        //    _shadow = new SnakeGameShadow(_viewport.Proxy!, NetSession.MySeat, new SnakeGameShadow.Tuning
        //    {
        //        SegmentRadius = GameConfig.SegmentRadius,
        //        CrystalRadius = GameConfig.FoodRadius,
        //        SuperRadius = GameConfig.SuperCrystalRadius,
        //        ShellRadius = 2.0,
        //        PickupSize = 1.0,
        //        ProjectileSize = GameConfig.Weapon.ProjectileSize
        //    });

        //    if (NetSession.Client != null)
        //    {
        //        NetSession.Client.SnapshotReceived += OnSnapshotReceived;
        //        NetSession.Client.RoomClosed += OnRoomClosed;
        //    }

        //    StatusText.Text = "Сеть: ждём игру хоста";
        //    PreviewKeyDown += SnakeView_PreviewKeyDown;
        //}

        // ── NET ── приём снапшотов: коалесценция + честное время прихода
        private bool _applyPending;
        private byte[]? _pendingData;
        private long _pendingArrival;

        private void OnSnapshotReceived(LiteNetLib.Utils.NetDataReader reader)
        {
            // FIX: reader живёт только внутри колбэка, снимаем копию сразу.
            // Время прихода фиксируем ЗДЕСЬ, а не в Apply на диспетчере
            byte[] copy = reader.GetRemainingBytes();
            long arrivalMs = Environment.TickCount64;            

            // FIX v5: датчик доставки — если между пакетами пауза больше 200 мс,
            // печатаем её. Так увидим, релей это или коалесценция на нашей стороне
            long nowMs = Environment.TickCount64;
            long gap = _lastRecvMs == 0 ? 0 : nowMs - _lastRecvMs;
            _lastRecvMs = nowMs;
            if (gap > 200)
                System.Diagnostics.Trace.WriteLine($"[Net←] пауза доставки {gap} мс");

            // FIX: если Apply ещё в очереди диспетчера — заменяем данные последним
            // снапшотом вместо того, чтобы копить очередь и применять всё подряд
            if (_applyPending)
            {
                _pendingData = copy;
                _pendingArrival = arrivalMs;
                return;
            }

            _applyPending = true;
            _pendingData = copy;
            _pendingArrival = arrivalMs;

            var copyBytes = copy;
            var copyArrival = arrivalMs;

            // FIX GUEST-PRIO: было Send — выше рендера. Apply прерывал OnFrame,
            // рендер получал управление только в окнах между снапшотами →
            // кадров/с=18–28 при TickRender=1 мс. Background даёт рендеру
            // приоритет, Apply вставляется в паузы. Коалесценция (_pendingData)
            // уже есть — если Apply не успел, следующий снапшот заменит данные.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                var swApply = System.Diagnostics.Stopwatch.StartNew();
                try { _shadow?.Apply(copyBytes, copyArrival); }
                catch (Exception ex) { System.Diagnostics.Trace.WriteLine("[Shadow] Apply: " + ex); }
                swApply.Stop();
                if (swApply.ElapsedMilliseconds > 10)
                    System.Diagnostics.Trace.WriteLine($"[Apply] {swApply.ElapsedMilliseconds} мс");
                _applyPending = false;
            }));
        }

        // ── NET ── хост принял ввод гостя → команда его боту
        private void OnNetInput(int seat, byte code)
        {
            if (code == InputCode.TapModeOn) { _game?.SetGuestTapMode(seat, true); return; }
            if (code == InputCode.TapModeOff) { _game?.SetGuestTapMode(seat, false); return; }

            if (_game == null || seat <= 0) return;
            int botIdx = seat - 1;
            if (botIdx >= _game.Bots.Count) return;
            var bot = _game.Bots[botIdx];

            // FIX: раньше здесь стоял ранний выход при !bot.IsAlive — из-за него
            // отпуск зажатой клавиши мог потеряться. У GuestTurnUp своя защита,
            // отпуск обрабатываем даже для умирающего бота
            if (bot == null) return;

            if (code == InputCode.Fire) { bot.NetFireWanted = true; return; }

            // FIX: отпуск (ReleaseFlag | направление) — снимаем флаг и отдаём
            // чистое направление в GuestTurnUp: там таблица _guestKeys, гашение
            // NetYawRate/NetPitchRate и тап-логика уже готовы
            if ((code & InputCode.ReleaseFlag) != 0)
            {
                byte dir = (byte)(code & ~InputCode.ReleaseFlag);
                if (dir != 0) _game.GuestTurnUp(seat, dir);
                return;
            }

            // FIX: нажатие — в GuestTurnDown: он ставит NetYawRate/NetPitchRate,
            // и бот доворачивает на каждом тике, ровно как локальный игрок.
            // Прежний bot.NetTurn = code давал только тап 90°
            _game.GuestTurnDown(seat, code);
        }

        // FIX SHIP: хост раздал корабли: сид → индекс пресета. Гость грузит модели
        // в блоки ботов и регистрирует их на сцене
        private void OnShipConfig(Dictionary<int, int> ships)
        {
            // FIX SHIPCFG-IDEMPOTENT: конфиг не менялся — выходим,
            // [AddShipPart] и redraw не выполняются
            if (_lastShipsApplied != null && _lastShipsApplied.Count == ships.Count)
            {
                bool same = true;
                foreach (var kv in ships)
                    if (!_lastShipsApplied.TryGetValue(kv.Key, out var v) || v != kv.Value)
                    { same = false; break; }
                if (same) return;
            }
            _lastShipsApplied = new Dictionary<int, int>(ships);

            _seatShips.Clear();
            foreach (var kv in ships) _seatShips[kv.Key] = kv.Value;
            System.Diagnostics.Trace.WriteLine(
                $"[Net] SHIPCFG получен: мест={ships.Count}, " +
                $"мой сид {NetSession.MySeat} → корабль " +
                (ships.TryGetValue(NetSession.MySeat, out var my) ? my.ToString() : "?"));

            try { _game?.ApplyNetShips(ships); }
            catch (Exception ex) { System.Diagnostics.Trace.WriteLine("[Net] SHIPCFG: " + ex.Message); }
        }

        // FIX SHIP: хост собирает корабли по местам: сид 0 — свой выбор,
        // сиды 1.. — присланные гостями в HELLO
        private void SendNetShipConfig()
        {
            if (NetSession.Client == null) return;
            int count = 1 + NetSession.Client.GuestCount;
            var w = new LiteNetLib.Utils.NetDataWriter();
            w.Put(NetTags.SHIPCFG);
            w.Put((byte)count);
            w.Put((byte)0);
            w.Put((byte)GameConfig.Ship.Selected);          // корабль хоста
            for (int seat = 1; seat < count; seat++)
            {
                w.Put((byte)seat);
                w.Put(NetSession.Client.GuestShipIndex(seat));
            }
            NetSession.Client.Broadcast(w, DeliveryMethod.ReliableOrdered);
            System.Diagnostics.Trace.WriteLine("[Net→] SHIPCFG разослан");
        }

        // OPTS: настройки партии от хоста → строим гостевую сцену один раз
        private void OnNetOptions(LiteNetLib.Utils.NetDataReader r)   // ← LiteNetLib.Utils!
        {
            try
            {
                var opt = new GameOptions
                {
                    Mode = (GameMode)r.GetByte(),
                    ArenaSize = r.GetFloat(),
                    GridStep = r.GetFloat(),
                    Speed = r.GetFloat(),
                    CrystalCount = r.GetUShort(),
                    MinesCount = r.GetUShort(),
                    BotCount = r.GetByte(),
                    WallsOn = r.GetByte() == 1,
                    Difficulty = (GameDifficulty)r.GetByte(),
                    Fullscreen = false   // локальная настройка гостя, не хоста
                };

                // страховка от мусора/битых значений
                if (opt.ArenaSize < 60 || opt.ArenaSize > 400) opt.ArenaSize = 120.0;
                if (opt.GridStep < 1.0 || opt.GridStep > 10.0) opt.GridStep = 2.5;
                if (opt.Speed <= 0) opt.Speed = 1.0;

                // FIX OPTS-IDEMPOTENT: пакет идёт раз в секунду — набор полей,
                // совпадающий с уже применённым, пропускаем, сцену не трогаем
                if (_lastOpts != null &&
                    _lastOpts.Mode == opt.Mode &&
                    _lastOpts.ArenaSize == opt.ArenaSize &&
                    _lastOpts.GridStep == opt.GridStep &&
                    _lastOpts.Speed == opt.Speed &&
                    _lastOpts.CrystalCount == opt.CrystalCount &&
                    _lastOpts.MinesCount == opt.MinesCount &&
                    _lastOpts.BotCount == opt.BotCount &&
                    _lastOpts.WallsOn == opt.WallsOn &&
                    _lastOpts.Difficulty == opt.Difficulty)
                    return;
                _lastOpts = opt;

                System.Diagnostics.Trace.WriteLine(
                    $"[Net] OPTS: режим={opt.Mode}, арена={opt.ArenaSize}, сетка={opt.GridStep}");

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_netGuest && _shadow == null)
                        BuildScene(opt, netGuest: true);
                    else if (_netGuest)
                    {
                        // сцена уже стоит (фолбэк): геометрию арены на лету не пересобрать,
                        // но скорость/режим применить можем — и видно в трейсе, что пакет доехал
                        _game?.ApplyOptions(opt);
                        System.Diagnostics.Trace.WriteLine(
                            "[Net] OPTS: сцена уже построена фолбэком — применил скорость/режим, арена до рестарта");
                    }
                }));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine("[Net] OPTS: " + ex.Message);
            }
        }

        // FIX SHIP: карта «место → вариант» для старта сетевой игры
        private Dictionary<int, int> CollectSeatShips()
        {
            var d = new Dictionary<int, int> { [0] = GameConfig.Ship.Selected };
            if (NetSession.Client != null)
                for (int s = 1; s <= NetSession.Client.GuestCount; s++)
                    d[s] = NetSession.Client.GuestShipIndex(s);
            return d;
        }

        // OPTS: разослать гостям настройки партии. ReliableOrdered —
        // гость обязан получить их до первого снапшота
        private void SendNetOptions(GameOptions opt)
        {
            if (NetSession.Client == null) return;
            var w = new LiteNetLib.Utils.NetDataWriter();
            w.Put(NetTags.OPTS);
            w.Put((byte)opt.Mode);
            w.Put((float)opt.ArenaSize);
            w.Put((float)opt.GridStep);
            w.Put((float)opt.Speed);
            w.Put((ushort)opt.CrystalCount);
            w.Put((ushort)opt.MinesCount);
            w.Put((byte)opt.BotCount);
            w.Put((byte)(opt.WallsOn ? 1 : 0));
            w.Put((byte)opt.Difficulty);
            NetSession.Client.Broadcast(w, DeliveryMethod.ReliableOrdered);
            System.Diagnostics.Trace.WriteLine("[Net→] OPTS разосланы");
        }

        // ── NET ── хост закрыл комнату — гость выходит
        private void OnRoomClosed()
        {
            _netGuest = false;
            NetSession.Role = NetRole.None;
            NetSession.MySeat = -1;
            NetSession.ResetRelay();   // FIX DISCOVER: при смене сети следующий коннект переищет релей
            _netL = _netR = _netU = _netD = false;

            _hud?.ShowCrosshair(false);   // FIX CROSSHAIR: перекрестье гасим до MessageBox

            Dispatcher.BeginInvoke(new Action(() =>
            {
                MessageBox.Show("Хост закрыл игру", "Сеть");
                Close();
            }));
        }       

        // FIX PAUSE: хост поставил/снял паузу
        private void BroadcastPause(byte state)
        {
            var w = new LiteNetLib.Utils.NetDataWriter();
            w.Put(NetTags.PAUSE);
            w.Put(state);
            // ReliableOrdered: пауза — редкое событие, потерять её нельзя
            // (гость замер бы на alpha=1,50 без всякого объяснения)
            NetSession.Client?.Broadcast(w, DeliveryMethod.ReliableOrdered);
        }

        // FIX PAUSE: хост поставил/снял паузу
        private void OnHostPauseChanged(bool paused)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _shadow?.SetPaused(paused);
                StatusText.Text = paused ? "ПАУЗА: хост в меню" : "";
            });
        }
    }
}