// ═══════════════════════════════════════════════════════════════════
// БЛОК 1. ВВОДНЫЙ КОММЕНТАРИЙ: конвейер одного кадра
// ═══════════════════════════════════════════════════════════════════
//Краткий «подкапотный» конвейер за один кадр
//WPF DispatcherTimer даёт dt (например, 16.6 мс).

//SnakeGame.Frame(dt):
//применяет удерживаемые повороты (Родригес) — плавно;
//добавляет dt в аккумулятор логики; если набралось 0.05 с — один или несколько Update() (шаг змейки, коллизии, счёт, рост);
//Render(): считает alpha(0..1) от последнего логического тика, интерполирует позиции и ориентации, отправляет их в прокси.

//SnakeSceneProxy:
//MoveHead / MoveSegment строят gp_Trsf(перенос + поворот по базису fwd/up/right)
//и меняют только матрицу уже созданных AIS_Shape;
//UpdateCrystalOrientations синхронно крутит все кристаллы на _spinAngle;
//FollowHead смещает камеру (с lerp или без, в зависимости от режима);
//Redraw() — OCCT перерисовывает сцену через OpenGl_GraphicDriver
//прямо в HWND WPF-контейнера.

//Итого: логика «думает» рывками по 50 мс, рендер сглаживает это в 60 FPS,
//а весь тяжёлый CAD-аппарат OCCT просыпается только один раз при загрузке
//моделей — дальше работают лишь дешёвые матрицы.

using Snake3D.Net;
using Snake3DViewer;
using System.Diagnostics;
using static Snake3D.GameConfig;

namespace Snake3D
{
    // ═══════════════════════════════════════════════════════════════════
    // БЛОК 2. МАТЕМАТИКА: точка и вектор в 3D
    // ═══════════════════════════════════════════════════════════════════
    public struct Point3D
    {
        public double X, Y, Z;
        public Point3D(double x, double y, double z) { X = x; Y = y; Z = z; }
        public static Point3D operator +(Point3D p, Vector3D v)
            => new Point3D(p.X + v.X, p.Y + v.Y, p.Z + v.Z);
    }

    public struct Vector3D
    {
        public double X, Y, Z;
        public Vector3D(double x, double y, double z) { X = x; Y = y; Z = z; }

        public static Vector3D operator *(Vector3D v, double s)
            => new Vector3D(v.X * s, v.Y * s, v.Z * s);
        public static Vector3D operator *(double s, Vector3D v)
            => new Vector3D(v.X * s, v.Y * s, v.Z * s);
        public static Vector3D operator +(Vector3D a, Vector3D b)
            => new Vector3D(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vector3D operator -(Vector3D a, Vector3D b)
            => new Vector3D(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

        public static double DotProduct(Vector3D a, Vector3D b)
            => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        public static Vector3D CrossProduct(Vector3D a, Vector3D b)
            => new Vector3D(
                a.Y * b.Z - a.Z * b.Y,
                a.Z * b.X - a.X * b.Z,
                a.X * b.Y - a.Y * b.X);

        public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);

        public Vector3D Normalized()
        {
            double len = Length;
            if (len < 1e-10) return new Vector3D(0, 0, 0);
            return new Vector3D(X / len, Y / len, Z / len);
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // БЛОК 3. SNAKEGAME: игровая логика
    // ═══════════════════════════════════════════════════════════════════
    public class SnakeGame
    {
        // ── 3.1 Ядро: прокси, тело змейки, корабль ──
        private readonly SnakeSceneProxy _proxy;
        private List<Point3D> _segments;

        private readonly bool _shipLoaded;
        private double _elapsed;            //Время пульса двигателя

        private readonly double _segmentRadius;
        private readonly double _step = GameConfig.StepLength;
        private readonly double _foodRadius;
        private double _arenaSize;
        private readonly Random _rand = new Random();

        // ── 3.2 Состояние партии ──
        public int Score { get; private set; }
        public bool IsGameOver { get; private set; }
        public bool IsRunning { get; private set; }
        public bool IsPaused { get; private set; }

        // Пока пользователь крутит камеру мышью, автослёжку отключаем:
        // FollowHead() в каждом кадре перезаписывает eye/center/up
        // и поворот камеры не видно.
        public bool SuppressCamera { get; set; }

        //Новое меню
        private GameMode _mode;
        private int _missionTotal;
        private double _playTime;

        public GameMode Mode => _mode;
        public int MissionTotal => _missionTotal;
        public int MissionLeft => _crystals.Count + _superCrystals.Count;
        public double PlayTime => _playTime;

        //private const double BaseLogicInterval = 0.05;
        public double SpeedMultiplier { get; set; } = 1.0;
        public double LogicInterval =>
               _step / (GameConfig.BaseStepsPerSecond *
                            Math.Max(0.25, SpeedMultiplier * (_boostActive ? GameConfig.Boost.SpeedMultiplier : 1.0)));

        // ── 3.3 Объекты арены: кристаллы и мины ──

        private int _shieldCount, _boostCount, _labCount;

        //кристаллы
        private readonly List<Point3D> _crystals = new();
        public IReadOnlyList<Point3D> Crystals => _crystals;

        //мины
        private readonly List<Point3D> _mines = new();
        public const int MineScore = 50;
        public IReadOnlyList<Point3D> Mines => _mines;

        private int _mineCount = GameConfig.DefaultMineCount;
        private int _crystalCount = GameConfig.DefaultCrystalCount;

        // Размазываем спавн по кадрам
        // Отложенный спавн мин: минируем просадку кадра.
        // CheckCollisions только ставит счётчик, а реальный спавн
        // идёт по одному объекту за кадр, в пределах временного бюджета.
        private int _pendingMineSpawns;
        private const double MineSpawnBudgetMs = 1.0;   // мс на кадр, подбирается по трейсу

        //Очередь для отъеденных сегментов
        private struct PendingBite
        {
            public BotSnake Attacker;   // null — атакующий игрок
            public BotSnake Victim;     // null — жертва игрок
            public int HitIndex;
        }
        private readonly List<PendingBite> _pendingBites = new();

        public void QueueBite(BotSnake attacker, BotSnake victim, int hitIndex)
        {
            if (attacker == null || !attacker.IsAlive) return;
            if (victim == null || !victim.IsAlive) return;
            _pendingBites.Add(new PendingBite { Attacker = attacker, Victim = victim, HitIndex = hitIndex });
        }

        public void QueueBiteOnPlayer(BotSnake attacker, int hitIndex)
        {
            if (attacker == null || !attacker.IsAlive || IsGameOver) return;
            _pendingBites.Add(new PendingBite { Attacker = attacker, Victim = null, HitIndex = hitIndex });
        }

        // ── 3.4 Супер-кристаллы ──
        // Супер-кристаллы: три штуки, всплывают после 10 съеденных обычных,
        // живут минуту, затем возвращаются в пул обычных
        public const int SuperCrystalScore = 20;
        private const int SuperBatchCount = 3;
        private const int SuperTriggerCount = 10;
        private const double SuperDuration = 60.0;

        private readonly List<Point3D> _superCrystals = new();
        public IReadOnlyList<Point3D> SuperCrystals => _superCrystals;        

        private bool _superActive;      // окно супер-кристаллов открыто
        private double _superTimer;     // сколько осталось до конца окна
        private int _eatenSinceSuper;   // счётчик съеденных обычных (идёт только при закрытом окне)
        private int _crystalsSinceSuper = 0;   // кристаллы до следующего супер-спавна

        // ── 3.5 Щит ──
        // Щит
        // Отдельный счётчик: сознательно не связан с _eatenSinceSuper —
        // у того своя логика окна супер-кристаллов, смешивать нельзя.
        private int _crystalsSinceShield;
        private bool _shieldOnField;
        private double _shieldLifeTimer;    // сколько щиту осталось ждать на арене
        private bool _protectionActive;     // защита от мин активна
        private double _protectionTimer;    // сколько защиты осталось
        private readonly List<Point3D> _shields = new();
        public IReadOnlyList<Point3D> Shields => _shields;
        public bool ProtectionActive => _protectionActive;

        //--- 3.5.1 ---
        //Ускорение, повторяет щит
        private int _crystalsSinceBoost;
        private bool _boostOnField;
        private double _boostLifeTimer;    // сколько бусту осталось ждать на арене
        private bool _boostActive;         // ускорение активно
        private double _boostTimer;        // сколько ускорения осталось

        private readonly List<Point3D> _boosts = new();
        public IReadOnlyList<Point3D> Boosts => _boosts;
        public bool BoostActive => _boostActive;
        public double BoostRemaining => _boostActive ? _boostTimer : 0.0;

        //--- 3.5.2 ---
        //Оружие: пикап, магазин, снаряды.
        //Цикл: собрано GameConfig.Weapon.TriggerCount кристаллов →
        //на арене появляется пикап (живёт GameConfig.Weapon.LifeTime секунд).
        //Поднял — в магазин падает ShotsPerPickup снарядов, заряды КОПЯТ.
        //Не поднял — пикап исчез, счётчик кристаллов заново.
        private int _crystalsSinceWeapon;
        private bool _weaponOnField;
        private double _weaponLifeTimer;
        private int _ammo;                       // накопленные снаряды (копятся между пикапами)
        private double _fireCooldown;            // пауза между выстрелами
        private int _lastGunIndex;               // чередование стволов L/R

        private readonly List<Point3D> _weaponPickups = new();
        public IReadOnlyList<Point3D> WeaponPickups => _weaponPickups;
        public bool WeaponOnField => _weaponOnField;
        public int Ammo => _ammo;

        // Снаряды в полёте: параллельный список к прокси. Порядок совпадает:
        // RemoveProjectileAt(i) в прокси стирает i-й и сдвигает хвост — RemoveAt(i)
        // в C# сдвигает точно так же, индексы не разъезжаются.
        private sealed class Projectile
        {
            public Point3D Pos;
            public Vector3D Dir;
            public double Life;
            public int Owner;
        }
        private readonly List<Projectile> _projectiles = new();
        public int ProjectileCount => _projectiles.Count;
        public Point3D GetProjectilePos(int i) => _projectiles[i].Pos;   //класс Projectile приватный, снаружи его не увидеть
                                                                         //— отдаём позиции методами
        public Vector3D GetProjectileDir(int i) => _projectiles[i].Dir;  

        // Точка прицела: её ставит View из HudOverlay (мышь/центр экрана).
        // До первого вызова — точка впереди по курсу.
        private Point3D _aimPoint;
        public void SetAimPoint(Point3D p) => _aimPoint = p;

        // Точка входа для View: ComputeAim в SnakeView читает их каждый кадр,
        // чтобы поставить кольцо прицела впереди корабля по курсу
        public Point3D Head => _segments.Count > 0 ? _segments[0] : default;
        public Vector3D Forward => _forward;
        public Vector3D Up => _up;          // нужна гостю для PlaceShip

        //Лабиринт - перезарядка
        private bool _labOpen;
        private Point3D _labEntry;                                  // точка входа — пишет SpawnLabyrinth
        private Vector3D _labAxis;                                  // направление коридора — пишет SpawnLabyrinth
        private double[] _refillCooldown = new double[64];          // [0] игрок, [1..] боты
        private bool _crosshairUnlocked;                            // прицел появляется после первого refill

        public bool LabOpen => _labOpen;
        public Point3D LabAxisStart => _labEntry;
        public Vector3D LabAxisDir => _labAxis;

        private double _superGuaranteeTimer = SuperItems.GuaranteeSeconds;

        // ── 3.6 Ориентация и повороты ──
        private Vector3D _forward;   // куда летим
        private Vector3D _up;        // где верх

        private int _pendingTurn = 0;  // 0=нет, 1=лево, 2=право, 3=вверх, 4=вниз

        //Плавный поворот
        private const double TurnSpeedRadPerSecond = 0.75 * Math.PI; //90 градусов в секунду
        private double _yawRate = 0.0;
        private double _pitchRate = 0.0;

        public bool TapTurnEnabled = false;

        // Если клавишу удерживают дольше этого времени — включается плавный поворот.
        // Быстрый тап (< порога) даёт дискретный поворот на 90° при отпускании.
        private static readonly TimeSpan HoldThreshold = TimeSpan.FromMilliseconds(200);

        private DateTime? _leftPressTime;
        private DateTime? _rightPressTime;
        private DateTime? _upPressTime;
        private DateTime? _downPressTime;
        private bool _smoothActive;

        // ── 3.7 Интерполяция (fixed timestep + alpha) ──
        private readonly List<Point3D> _prevPositions = new();
        private readonly List<Point3D> _nextPositions = new();
        private Vector3D _prevForward, _nextForward;
        private Vector3D _prevUp, _nextUp;
        private DateTime _lastLogicTick = DateTime.UtcNow;
        private DateTime _lastUpdateAt = DateTime.UtcNow;
        private double _logicAccumulator = 0;
        private double _realLogicPeriod = 0.0667;
        private long _lastTickSw = Stopwatch.GetTimestamp();
        private double _gapMin = double.MaxValue;   
        private double _gapMax = 0;

        // ── NET ── синхронизация снапшота с логическим тиком: гость интерполирует,
        // доверяя метке тика, поэтому снапшот обязан описывать состояние РОВНО
        // после этого тика — иначе содержимое плавает относительно метки ±50 мс
        // и гость дёргается на каждом стыке
        private int _logicTickCounter;
        public int LogicTick => _logicTickCounter;          // монотонный, НЕ сбрасывать в Reset

        private bool _snapshotReady;
        public bool SnapshotReady { get => _snapshotReady; set => _snapshotReady = value; }

        // ── 3.8 Режим «без стен» и подсветка границы ──
        //Режим «без стен» (клавиша T)
        public bool WallsOff { get; private set; }
        // Радиус зоны предупреждения: 15 единиц = 4 
        private double WarnRadius => 5.0 * _cellSize;
        private double _cellSize;   // ДОЛЖЕН совпадать с шагом CreateGrid

        // Активные подсветки: (ось, сторона, i, j).
        // Diff-множество: прокси вызываем только для различий.
        //private readonly HashSet<(int axis, int side, int i, int j)> _highlightCells = new();
        // Активные подсветки: ключ → текущий уровень яркости 0..1
        private readonly Dictionary<(int axis, int side, int i, int j), double> _highlightCells = new();

        // Фаза «дыхания»: полная синусоида за 0,4 секунды
        private double _pulsePhase;

        // ── 3.9 События (внешний мир: UI и звук) ──
        public event EventHandler<int>? ScoreChanged;
        public event EventHandler? GameOver;

        public event EventHandler? Victory;

        //Звуки
        public event Action? CrystalEaten;
        public event Action? MineHit;
        public event Action? SuperSpawned;

        public event Action? ShieldSpawned;
        public event Action? ShieldTaken;
        public event Action? ShieldExpired;   // щит пропал не собранным
        public event Action? ShieldWoreOff;   // защита от мин закончилась

        public event Action? BoostSpawned;
        public event Action? BoostTaken;
        public event Action? BoostExpired;   // буст пропал не собранным
        public event Action? BoostWoreOff;   // ускорение закончилось

        public event Action? WeaponSpawned;
        public event Action? WeaponTaken;      // пикап подобран, снаряды в магазине
        public event Action? WeaponExpired;    // пикап пропал не поднятым
        public event Action? ShotFired;        // выстрел (звук, вспышка)
        public event Action? ShotBlocked;      // нажал выстрел при пустом магазине
        public event Action? MineDestroyed;    // мину сбили
        public Action<Point3D>? FiredAtPlayer;   // бот выстрелил в игрока : позиция дула

        public event Action PortalSpawned;
        public event Action PortalEntered;
        public Action? OnLogicTick;

        // ── 3.10 Замеры производительности ──
        //Для замера производительности
        private readonly System.Diagnostics.Stopwatch _renderWatch = new();
        private readonly System.Diagnostics.Stopwatch _frameWatch = new();
        private double _frameMsSum;
        private int _frameCount;        
        private readonly System.Diagnostics.Stopwatch _watch = new();
        private readonly System.Diagnostics.Stopwatch _headWatch = new();
        private double _logicMsSum;
        private double _tCrystals;
        private double _tSegments;
        private double _tCamera;
        private double _tRedraw;
        private double _dtSum;
        private double _tHead;

        private readonly System.Diagnostics.Stopwatch _ph = new();
        private double _msBrain, _msCollide, _msProj, _msSpawn, _msSpawnCount;
        private int _phTicks;
        private DateTime _phLast = DateTime.UtcNow;

        // ── 3.11 Боты ──
        private readonly List<BotSnake> _bots = new();
        private readonly double[][] _botColors;   // цвет корабля каждого бота, фикс на сессию
        public IReadOnlyList<BotSnake> Bots => _bots;
        private int _botAiCursor = 0;

        public event Action<BotSnake, string>? BotDied;   // любая смерть бота (звук/эффекты)
        public event Action<BotSnake>? BotDestroyed;      // сбит снарядом игрока
        private int[] _botVariant = new int[GameConfig.Bot.Count];

        // Изоляция слоёв ботов для поиска пропадающих кусков корабля
        private bool _botsSegmentsOn = true;   // слой 0: сегменты ботов
        private bool _botsShipsOn = true;   // слой 1: корабли ботов
        private bool _botsHalosOn = true;   // слой 2: ореолы ботов
        private DateTime _lastNearLog = DateTime.MinValue;   // [Near]-лога

        // ── NET ── состояние клавиш гостей: время нажатия каждой оси,
        // чтобы на отпускании отличить тап от удержания (как у игрока)
        private class GuestKeys { public DateTime? L, R, U, D; 
                                  public DateTime? LSeen, RSeen, USeen, DSeen; }

        private readonly Dictionary<int, GuestKeys> _guestKeys = new();
        // Личный режим тапа каждого гостя: seat → вкл/выкл.
        // Нет записи — берём дефолт хоста TapTurnEnabled
        private readonly Dictionary<int, bool> _guestTapMode = new();

        public void SetGuestTapMode(int seat, bool on) => _guestTapMode[seat] = on;

        //Лабиринт
        public bool LabyrinthOpen => _labOpen;
        public Point3D LabEntry => _labEntry;
        public Vector3D LabAxis => _labAxis;
        private List<Point3D> _labPtsC = new List<Point3D>();
        public IReadOnlyList<Point3D> LabPath => _labPtsC;

        // Портал перехода: появляется после сбора всех кристаллов миссии.
        // Пока активен — победа не стреляет, ждём входа игрока
        // Портал перехода: свой лабиринт со своей геометрией. Поля _lab* не
        // трогаем — их использует оружейный лабиринт и маршруты ботов в депо        
        private bool _portalActive;
        private Point3D _portalEntry;
        private Vector3D _portalAxis;
        private readonly List<Point3D> _portalPts = new();

        public bool PortalActive => _portalActive;

        // ── Здоровье игрока ──
        private int _health;
        private double _hitInvuln;                 // окно неуязвимости после попадания

        public int Health => _health;
        public int HealthMax => GameConfig.Health.MaxHits;

        public event Action<int>? HealthChanged;   // новое значение после попадания
        public event Action? PlayerHit;            // звук/вспышка урона
        public event Action? HitBlocked;           // щит поглотил снаряд

        public double ArenaSize => _arenaSize;
        public IReadOnlyList<Point3D> PlayerSegments => _segments;
        private string _playerName = "Игрок";

        // После победы: следующая миссия или финал кампании.
        // Вызывается из обработчика закрытия баннера победы
        public bool CampaignDone { get; private set; }

       
        // ═══════════════════════════════════════════════════════════════════
        // БЛОК 4. ЖИЗНЕННЫЙ ЦИКЛ: конструктор, старт, пауза, опции, Reset
        // ═══════════════════════════════════════════════════════════════════
        public SnakeGame(SnakeSceneProxy proxy, double arenaSize, double gridStep,
                                            double segmentRadius, double foodRadius)
        {
            _proxy = proxy;
            _arenaSize = double.IsFinite(arenaSize) && arenaSize >= 60 ? arenaSize : 120.0;
            _cellSize = double.IsFinite(gridStep) && gridStep >= 1.0 ? gridStep : 2.5;
            _segmentRadius = segmentRadius;
            _foodRadius = foodRadius;
            _segments = new List<Point3D>();

            string modelsDir = @"models\";

            var ship = GameConfig.Ship.Cur;   // выбранный вариант — тот, что задали в кастомайзере

            // Загрузка модели головы — один раз, до первого Reset()
            bool ok = _proxy.LoadHeadModel(ship.Paths[0], 0.75 * segmentRadius);
            if (!ok)
            {
                // Файл не прочитался — AddSegment сам откатится на fallback-капсулу,
                // но полезно знать об этом сразу
                System.Diagnostics.Trace.WriteLine("Не удалось загрузить модель головы, будет fallback-капсула");
            }

            // Загрузка моделей хвоста, кристалла и мины — один раз, до первого Reset()

            bool tailOk = _proxy.LoadStepModel(System.IO.Path.Combine(modelsDir, "Tail.stp"), 1, segmentRadius * 1.5);
            bool crystalOk = _proxy.LoadStepModel(System.IO.Path.Combine(modelsDir, "Crystall.stp"), 2, foodRadius * 2.0);
            bool mineOk = _proxy.LoadStepModel(System.IO.Path.Combine(modelsDir, "Mine.stp"), 4, foodRadius * 1.5);
            
            // Супер-кристалл: та же модель Crystall.stp, id 8, крупнее обычного
            bool superOk = _proxy.LoadStepModel(System.IO.Path.Combine(modelsDir, "Crystall.stp"), 8, foodRadius * 3.5);
            System.Diagnostics.Trace.WriteLine($"Супер-кристалл: {superOk}");

            // Щит
            bool shieldOk = _proxy.LoadStepModel(GameConfig.Shield.Path, GameConfig.Shield.ModelId, GameConfig.Shield.Size);

            //Ускорение
            bool boostOk = _proxy.LoadStepModel(GameConfig.Boost.Path, GameConfig.Boost.ModelId, GameConfig.Boost.Size);

            System.Diagnostics.Trace.WriteLine($"Модели: tail={tailOk} crystal={crystalOk} mine={mineOk} shield={shieldOk} boost={boostOk}");

            // Корабль: корпус, кабина, двигатель — id 5, 6, 7.
            // Габариты: корпус ≈ длина старой головы (3 × радиус сегмента),
            // кабина и двигатель — доли от неё, коэффициенты в GameConfig.Ship.Scales.
            bool shipOk = true;            

            for (int i = 0; i < ship.Paths.Length; i++)
            {
                int id = GameConfig.Ship.HullId + i;
                shipOk &= _proxy.LoadShipPart(ship.Paths[i], id, ship.Scale);
                System.Diagnostics.Trace.WriteLine($"Часть {id}: {shipOk}");
            }
            _shipLoaded = shipOk;

            // Центрирование сборки — только ПОСЛЕ загрузки всех частей:
            // метод считает bbox по уже существующим моделям
            bool centerOk = _proxy.CenterShipAssembly(GameConfig.Ship.HullId, ship.Paths.Length);
            _shipLoaded = shipOk && centerOk;

            if (_shipLoaded)
            {
                for (int i = 0; i < ship.Paths.Length; i++)
                {
                    int id = GameConfig.Ship.HullId + i;
                    var f = ship.Fit[i];
                    _proxy.SetPartPlacement(id, f[0], f[1], f[2], f[3], f[4], f[5]);
                    var c = ship.Color[i];
                    _proxy.SetPartColor(id, c[0], c[1], c[2], ship.Material[i]);
                }
            }

            // Пушки: id 11 (левая) и 12 (правая). Одна или две — решает массив
            // GunPaths: одна пушка = массив длины 1, две = длины 2.
            // У каждой — свои подгонка, цвет и офсет дула.
            bool gunsOk = true;
            for (int i = 0; i < ship.GunPaths.Length; i++)
            {
                int id = GameConfig.Weapon.GunIdBase + i;
                gunsOk &= _proxy.LoadShipPart(ship.GunPaths[i], id, ship.GunScale);
                var f = ship.GunFit[i];
                _proxy.SetPartPlacement(id, f[0], f[1], f[2], f[3], f[4], f[5]);
                _proxy.AddShipPart(id);
                var c = ship.GunColor[i];
                _proxy.SetPartColor(id, c[0], c[1], c[2], ship.GunMaterial[i]);
                var m = ship.MuzzleOffset[i];
                _proxy.SetMuzzleOffset(id, m[0], m[1], m[2]);
            }
            System.Diagnostics.Trace.WriteLine($"Пушки: {gunsOk}");

            // Снаряд: модель, если файл есть; иначе прокси рисует fallback-болт
            bool projOk = _proxy.LoadStepModel(
                System.IO.Path.Combine(modelsDir, "Projectile.stp"),
                GameConfig.Weapon.ProjectileModelId,
                GameConfig.Weapon.ProjectileVisualScale);
            System.Diagnostics.Trace.WriteLine($"[Weapon] Projectile: {projOk}");

            // Пикап оружия: модель, если файл есть; иначе fallback-сфера
            bool pickupOk = _proxy.LoadStepModel(
                System.IO.Path.Combine(modelsDir, "WeaponPickup.stp"),
                GameConfig.Weapon.PickupModelId,
                GameConfig.Weapon.FallbackRadius * 2);
            System.Diagnostics.Trace.WriteLine($"[Weapon] Pickup: {pickupOk}");

            // Перемешиваем палитру и берём первые Count — цвета разные без повторов
            // Палитра ботов: фиксированное зерно — порядок одинаков у хоста и гостя,
            // иначе цвета ботов разъедутся между машинами
            var rng = new Random(20260101);
            var palette = GameConfig.Bot.Colors.OrderBy(_ => rng.Next()).ToList();           
            _botColors = new double[GameConfig.Bot.Count][];
            for (int i = 0; i < GameConfig.Bot.Count; i++)
                _botColors[i] = palette[i % palette.Count];

            LoadBotShips();
        }

        // Корабли ботов: дефолт — Variants[0]. Сетевые варианты перезагружает
        // PrepareNetShips (хост) / ApplyNetShips (гость) до регистрации на сцене
        private void LoadBotShips()
        {
            for (int b = 0; b < GameConfig.Bot.Count; b++)
                LoadBotShipVariant(b, 0);
        }

        // FIX SHIP: загрузить в блок бота botIdx корабль пресета variantIdx.
        // Модели лежат в _models по уникальным id блока (ShipModelIdBase + botIdx*10):
        // перезагрузка слотов меняет корабль целиком, натив не трогаем
        private void LoadBotShipVariant(int botIdx, int variantIdx)
        {
            _botVariant[botIdx] = Math.Clamp(variantIdx, 0, GameConfig.Ship.Variants.Length - 1);
            var variants = GameConfig.Ship.Variants;
            var ship = variants[Math.Clamp(variantIdx, 0, variants.Length - 1)];
            int baseId = GameConfig.Bot.ShipModelIdBase + botIdx * GameConfig.Bot.ShipIdStride;

            for (int i = 0; i < ship.Paths.Length; i++)
            {
                bool ok = _proxy.LoadShipPart(ship.Paths[i], baseId + i, ship.Scale);
                var f = ship.Fit[i];
                _proxy.SetPartPlacement(baseId + i, f[0], f[1], f[2], f[3], f[4], f[5]);
                System.Diagnostics.Trace.WriteLine($"[Bot {botIdx}] часть {i}: {ok}, вариант {variantIdx}");
            }
            _proxy.CenterShipAssembly(baseId, ship.Paths.Length);

            for (int g = 0; g < ship.GunPaths.Length; g++)
            {
                int id = baseId + ship.Paths.Length + g;
                _proxy.LoadShipPart(ship.GunPaths[g], id, ship.GunScale);
                var f = ship.GunFit[g];
                _proxy.SetPartPlacement(id, f[0], f[1], f[2], f[3], f[4], f[5]);
                var m = ship.MuzzleOffset[g];
                _proxy.SetMuzzleOffset(id, m[0], m[1], m[2]);
            }
        }

        // FIX SHIP: seat → вариант. seat 0 — хост (не бот), seat n → бот n-1.
        // Места без гостя остаются на дефолте. Вызывать ДО Reset()
        public void PrepareNetShips(IReadOnlyDictionary<int, int> seatShips)
        {
            for (int b = 0; b < GameConfig.Bot.Count; b++)
            {
                int seat = b + 1;
                int variant = seatShips.TryGetValue(seat, out int v) ? v : 0;
                LoadBotShipVariant(b, variant);
            }
        }

        public void BuildSceneForGuest()
        {
            _proxy.ClearScene();

            _proxy.CreateWalls(_arenaSize);
            _proxy.CreateGrid(_arenaSize, _cellSize);
            _proxy.SetHighlightGrid(_arenaSize, _cellSize);

            // Корабль игрока: регистрация частей из кэша моделей — как в Reset,
            // иначе PlaceShip из тени ставит корабль в пустоту.
            // Плеерские части показывают КОРАБЛЬ ХОСТА (Selected уже перетёрт
            // в Loaded — так и задумано)
            if (_shipLoaded)
            {
                var ship = GameConfig.Ship.Cur;
                for (int i = 0; i < ship.Paths.Length; i++)
                {
                    int id = GameConfig.Ship.HullId + i;
                    _proxy.AddShipPart(id);
                    var c = ship.Color[i];
                    _proxy.SetPartColor(id, c[0], c[1], c[2], ship.Material[i]);
                }

                for (int i = 0; i < ship.GunPaths.Length; i++)
                {
                    int id = GameConfig.Weapon.GunIdBase + i;
                    _proxy.AddShipPart(id);
                    var c = ship.GunColor[i];
                    _proxy.SetPartColor(id, c[0], c[1], c[2], ship.GunMaterial[i]);
                }
            }

            // FIX SHIP: RegisterBotShipsForGuest() удалён — корабли ботов гостю
            // регистрирует ApplyNetShips после прихода SHIPCFG. До него на арене
            // только плеерские части: ничего не двигается, снапшотов ещё нет

            _proxy.Redraw();
        }

        // FIX SHIP: регистрация одного блока бота на сцене — из уже загруженных моделей.
        // Вызывается после LoadBotShipVariant, когда SHIPCFG раздал варианты.
        // Заменяет прежний RegisterBotShipsForGuest: раньше гость регистрировал
        // все блоки сразу с дефолтным Shuttle_0, теперь — по одному, после SHIPCFG
        public void RegisterBotShipOnScene(int b)
        {
            var ship = GameConfig.Ship.Variants[_botVariant[b]];
            int baseId = GameConfig.Bot.ShipModelIdBase + b * GameConfig.Bot.ShipIdStride;

            // FIX GHOST: снять старые части блока ПЕРЕД добавлением — иначе
            // AddShipPart orphan'ит прежние AIS_Shape: корабль задваивается
            for (int i = 0; i < GameConfig.Bot.ShipIdStride; i++)
                _proxy.RemoveShipPart(baseId + i);

            for (int i = 0; i < ship.Paths.Length; i++)
            {
                int id = baseId + i;
                _proxy.AddShipPart(id);
                var c = i == 0 ? _botColors[b] : ship.Color[i];   // корпус — цвет бота
                _proxy.SetPartColor(id, c[0], c[1], c[2], ship.Material[i]);
            }

            for (int g = 0; g < ship.GunPaths.Length; g++)
            {
                int id = baseId + ship.Paths.Length + g;
                _proxy.AddShipPart(id);
                var c = ship.GunColor[g];
                _proxy.SetPartColor(id, c[0], c[1], c[2], ship.GunMaterial[g]);
            }
        }

        // FIX SHIP: гость получил SHIPCFG — загрузить варианты в блоки и показать ВСЕ
        // блоки: сиды из SHIPCFG — свои корабли, остальные — дефолт (AI-боты).
        // seat 0 — хост: его рисуют плеерские части, в bot-блоки не попадает
        public void ApplyNetShips(IReadOnlyDictionary<int, int> seatShips)
        {
            for (int b = 0; b < GameConfig.Bot.Count; b++)
            {
                int seat = b + 1;
                int variant = seatShips.TryGetValue(seat, out int v) ? v : 0;
                LoadBotShipVariant(b, variant);
                RegisterBotShipOnScene(b);
            }
            _proxy.Redraw();
            System.Diagnostics.Trace.WriteLine($"[Net] корабли применены: {seatShips.Count} мест из {GameConfig.Bot.Count}");
        }

        public void Start()
        {
            IsRunning = true;
            IsGameOver = false;
        }

        public void TogglePause()
        {
            if (IsGameOver || !IsRunning) return;
            IsPaused = !IsPaused;

            if (IsPaused)
            {
                // на паузе сбрасываем зажатые клавиши,
                // чтобы после снятия змейка не сорвалась в плавный поворот
                StopTurning();
                _leftPressTime = null;
                _rightPressTime = null;
                _upPressTime = null;
                _downPressTime = null;
            }
            else
            {
                // чтобы после паузы не было скачка интерполяции
                _lastLogicTick = DateTime.UtcNow;
            }
        }

        public void ToggleWalls()
        {
            SetWalls(WallsOff);
            if (!WallsOff)
                foreach (var c in _highlightCells.Keys)
                    _proxy.SetHighlightLevel(c.axis, c.side, c.i, c.j, 0.0);
            _highlightCells.Clear();
        }

        // Единственная точка применения опций меню
        // Вызывается ДО Reset: Reset спавнит объекты уже с учётом значений —
        // «спавнить, а потом прятать» не нужно нигде.
        public void ApplyOptions(GameOptions o)
        {
            if (o.Mode != GameMode.Mission)
                GameConfig.Mission.Level = 1;   // агрессия миссий не тащится в охоту

            GameConfig.Difficulty.Current = o.Difficulty;

            System.Diagnostics.Trace.WriteLine(
                        $"[Options] арена={o.ArenaSize} сетка={o.GridStep} скорость={o.Speed} " +
                        $"кристаллы={o.CrystalCount} мины={o.MinesCount} стены={o.WallsOn} режим={o.Mode}");
            _mode = o.Mode;
            TapTurnEnabled = o.TapControl;
            SpeedMultiplier = o.Speed;
            SetWalls(o.WallsOn);

            _crystalCount = Math.Clamp(o.CrystalCount, 1, GameConfig.MaxCrystalCount);
            if (_mode == GameMode.Mission)
            {
                _mineCount = 0;                       // миссия стартует без мин
                _missionTotal = _crystalCount;
            }
            else
            {
                _mineCount = Math.Clamp(o.MinesCount, 0, GameConfig.MaxMineCount);
                _missionTotal = 0;
            }
        }

        public void SetWalls(bool on)
        {
            bool newOff = !on;
            if (WallsOff == newOff) return;   //повторный вызов — пустой
            WallsOff = newOff;
            _proxy.SetWallsVisible(on);
        }

        public void Reset()
        {
            _playTime = 0;
            IsRunning = false;
            IsPaused = false;
            IsGameOver = false;
            _proxy.ClearScene();

            // Арена: стены + сетка пересоздаются после каждой чистки.
            // Шаг сетки = _cellSize (задан конструктором из опций меню),
            // никаких локальных «5.0» — единый источник истины.
            _proxy.CreateWalls(_arenaSize);
            _proxy.CreateGrid(_arenaSize, _cellSize);
            _proxy.SetHighlightGrid(_arenaSize, _cellSize);

            // Если режим «без стен» был включён до рестарта —
            // CreateWalls отобразил стены заново, прячем обратно
            if (WallsOff) _proxy.SetWallsVisible(false);

            // Корабль: ClearScene стёр части со сцены — пересоздаём их из кэша моделей.
            // до AddSegment(0) — заглушка головы ставится только если
            // _shipParts непуста, иначе прокси откатится на старую голову.
            if (_shipLoaded)
            {
                var ship = GameConfig.Ship.Cur;
                for (int i = 0; i < ship.Paths.Length; i++)
                {
                    int id = GameConfig.Ship.HullId + i;
                    _proxy.AddShipPart(id);
                    var c = ship.Color[i];
                    _proxy.SetPartColor(id, c[0], c[1], c[2], ship.Material[i]);
                }

                // пушки — регистрируем заново: ClearScene их стёр
                for (int i = 0; i < ship.GunPaths.Length; i++)
                {
                    int id = GameConfig.Weapon.GunIdBase + i;
                    _proxy.AddShipPart(id);
                    var c = ship.GunColor[i];
                    _proxy.SetPartColor(id, c[0], c[1], c[2], ship.GunMaterial[i]);
                }
            }

            _segments.Clear();

            _proxy.SetTailColor(GameConfig.Ship.TailColor[0], GameConfig.Ship.TailColor[1], GameConfig.Ship.TailColor[2]);
            for (int i = 0; i < 5; i++)
            {
                Point3D p = new Point3D(0, -i * _step, 0);
                _segments.Add(p);
                _proxy.AddSegment(p.X, p.Y, p.Z, _segmentRadius, i);
            }
            if (_shipLoaded)
                _proxy.HideSegment(1);

            _forward = new Vector3D(0, 1, 0);   // летим вперёд по Y
            _up = new Vector3D(0, 0, 1);   // Z — верх
            _pendingTurn = 0;
            _yawRate = 0.0;
            _pitchRate = 0.0;
            _smoothActive = false;
            _leftPressTime = null;
            _rightPressTime = null;
            _upPressTime = null;
            _downPressTime = null;

            _prevPositions.Clear();
            foreach (var s in _segments) _prevPositions.Add(s);
            _nextPositions.Clear();
            foreach (var s in _segments) _nextPositions.Add(s);
            _prevForward = _forward; _nextForward = _forward;
            _prevUp = _up; _nextUp = _up;
            _lastLogicTick = DateTime.UtcNow;
            _elapsed = 0;

            // Кристаллы и мины: раскладка по счётчикам из меню.
            // Списки чистим и заполняем заново — рестарт с нулём старых объектов.
            _crystals.Clear();
            _superCrystals.Clear();
            _superActive = false;
            _superTimer = 0.0;
            _eatenSinceSuper = 0;
            EnsureCrystals();

            _mines.Clear();
            _pendingMineSpawns = 0;
            EnsureMines();

            _shields.Clear();
            _shieldOnField = false;
            _crystalsSinceShield = 0;
            _protectionActive = false;
            _shieldLifeTimer = 0.0;      // таймеры в ноль вместе с флагами:
            _protectionTimer = 0.0;      // без них значения остаются от прошлой партии
            _proxy.SetShipShield(false, 0.0);

            _health = GameConfig.Health.MaxHits;
            _hitInvuln = 0.0;
            HealthChanged?.Invoke(_health);

            // Портал предыдущей партии не переживает пересборку мира
            _portalActive = false;
            _proxy.BeginPortal(0);

            _boosts.Clear();
            _boostOnField = false;
            _crystalsSinceBoost = 0;
            _boostActive = false;
            _boostTimer = 0.0;
            _proxy.RemoveBoost();
            _proxy.SetShipBoost(false, 0.0);

            // Оружие: пикапы и магазин — чистый лист
            _weaponPickups.Clear();
            _proxy.RemoveWeapon();
            _weaponOnField = false;
            _crystalsSinceWeapon = 0;
            _weaponLifeTimer = 0.0;

            _projectiles.Clear();
            _proxy.ClearProjectiles();
            _ammo = 0;
            _fireCooldown = 0.0;
            _lastGunIndex = 0;
            _aimPoint = new Point3D(0, GameConfig.Weapon.AimDistance, 0);   // вперёд по Y, как _forward после Reset

            _logicAccumulator = 0;
            _lastTickSw = Stopwatch.GetTimestamp();

            SpawnBots();
            Score = 0;
            ScoreChanged?.Invoke(this, Score);
            _proxy.Redraw();
        }

        // ═══════════════════════════════════════════════════════════════
        // МИССИИ: старт уровня и переход после победы
        // ═══════════════════════════════════════════════════════════════

        // autoStart: false — из меню (партия ждёт Space), true — из NextMission,
        // где продолжение начинается сразу. playerName — из окна миссий
        public void StartMission(int level, int startScore = 0,
                                 bool autoStart = true, string playerName = "")
        {
            GameConfig.Mission.Level = Math.Min(level, GameConfig.Mission.MaxLevel);
            _mode = GameMode.Mission;
            if (!string.IsNullOrWhiteSpace(playerName))
                _playerName = playerName;

            // Конфиг миссии: арена, стартовые кристаллы и мины.
            // Reset() пересоберёт стены, сетку, кристаллы и ботов под эти числа
            _arenaSize = GameConfig.Mission.ArenaFor(GameConfig.Mission.Level);
            _crystalCount = GameConfig.Mission.CrystalsFor(GameConfig.Mission.Level);
            _mineCount = GameConfig.Mission.MinesFor(GameConfig.Mission.Level);

            // Счёт кампании переживает переход: Reset обнуляет — возвращаем
            int savedScore = Score;
            Reset();
            Score = startScore;
            ScoreChanged?.Invoke(this, Score);
            SaveProgress();

            IsRunning = autoStart;
        }

        // Прогресс: записать положение игрока. Зовётся на старте миссии,
        // на победе и на поражении
        public void SaveProgress()
        {
            if (_mode != GameMode.Mission) return;
            MissionSaveStore.Save(_playerName, GameConfig.Mission.Level, Score);
        }

        // После победы: следующая миссия или финал кампании.
        // Вызывается из обработчика закрытия баннера победы
        public void NextMission()
        {
            if (GameConfig.Mission.Level >= GameConfig.Mission.MaxLevel)
            {
                CampaignDone = true;
                // Финальный экран или меню
                ShowFinalScreen();
                return;
            }
            StartMission(GameConfig.Mission.Level + 1, Score, autoStart: true);
        }

        private void ShowFinalScreen()
        {
            // Показать финальный экран или меню
            // Здесь можно добавить логику показа финального экрана
        }

        // ═══════════════════════════════════════════════════════════════════
        // БЛОК 5. ВВОД: удержания клавиш, тап-повороты
        // ═══════════════════════════════════════════════════════════════════

        // Вызывается из View при КАЖДОМ KeyDown (в том числе при автоповторе WPF).
        // Время нажатия ставим только один раз — иначе автоповтор сбросит таймер
        // и плавный поворот никогда не включится.
        public void StartTurn(int dir) // 1=лево, 2=право, 3=вверх, 4=вниз
        {
            DateTime now = DateTime.UtcNow;
            switch (dir)
            {
                case 1: if (_leftPressTime == null) _leftPressTime = now; break;
                case 2: if (_rightPressTime == null) _rightPressTime = now; break;
                case 3: if (_upPressTime == null) _upPressTime = now; break;
                case 4: if (_downPressTime == null) _downPressTime = now; break;
            }
            
            if (!TapTurnEnabled)
            {
                // плавный режим: реагируем сразу, без порога удержания
                _smoothActive = true;
                ApplyHeldDirections();
            }
            else if (_smoothActive)
            {
                ApplyHeldDirections();
            }
        }
        
        // Вызывается из View при KeyUp.
        public void ReleaseTurn(int dir)
        {
            //!!!!СНАЧАЛА очищаем время нажатия отпущенной клавиши
            switch (dir)
            {
                case 1: _leftPressTime = null; break;
                case 2: _rightPressTime = null; break;
                case 3: _upPressTime = null; break;
                case 4: _downPressTime = null; break;
            }

            if (_smoothActive)
            {
                ApplyHeldDirections();
                if (_yawRate == 0 && _pitchRate == 0) StopTurning();
            }
            else if (TapTurnEnabled)
            {
                _pendingTurn = dir;
            }

        }

        public void StopTurning()
        {
            _yawRate = 0.0;
            _pitchRate = 0.0;
            _smoothActive = false;
        }

        private static bool IsTap(DateTime? press, DateTime now)
                    => press.HasValue && (now - press.Value) < HoldThreshold;

        // ── NET ── гость нажал клавишу: включаем плавную скорость поворота
        public void GuestTurnDown(int seat, byte code)
        {
            if (seat < 1 || seat > _bots.Count) return;
            var bot = _bots[seat - 1];
            if (bot == null) return;
            if (!_guestKeys.TryGetValue(seat, out var k)) _guestKeys[seat] = k = new GuestKeys();

            DateTime now = DateTime.UtcNow;
            switch (code)
            {
                case InputCode.Left: if (k.L == null) k.L = now; k.LSeen = now; break;
                case InputCode.Right: if (k.R == null) k.R = now; k.RSeen = now; break;
                case InputCode.Up: if (k.U == null) k.U = now; k.USeen = now; break;
                case InputCode.Down: if (k.D == null) k.D = now; k.DSeen = now; break;
            }

            // FIX INPUT: бот мёртв — ввод копится в k, применится после респауна
            if (!bot.IsAlive) return;
            bot.NetControlled = true;

            // FIX INPUT: знаки — зеркало ApplyHeldDirections игрока (лево = +yaw).
            // Прежние −/+ инвертировали руление гостя. Противоположные клавиши
            // одновременно — гасят друг друга, как у игрока
            if (k.L != null && k.R != null) bot.NetYawRate = 0;
            else if (k.L != null) bot.NetYawRate = +TurnSpeedRadPerSecond;
            else if (k.R != null) bot.NetYawRate = -TurnSpeedRadPerSecond;
            else bot.NetYawRate = 0;

            if (k.U != null && k.D != null) bot.NetPitchRate = 0;
            else if (k.U != null) bot.NetPitchRate = +TurnSpeedRadPerSecond;
            else if (k.D != null) bot.NetPitchRate = -TurnSpeedRadPerSecond;
            else bot.NetPitchRate = 0;
        }

        // ── NET ── гость отпустил клавишу: гасим скорость, короткий тап — 90°
        public void GuestTurnUp(int seat, byte code)
        {
            if (seat < 1 || seat > _bots.Count) return;
            var bot = _bots[seat - 1];
            if (bot == null) return;
            if (!_guestKeys.TryGetValue(seat, out var k)) return;

            DateTime now = DateTime.UtcNow;
            bool tapOn = _guestTapMode.TryGetValue(seat, out bool t) ? t : TapTurnEnabled;
            switch (code)
            {
                case InputCode.Left:
                    if (tapOn && IsTap(k.L, now) && bot.IsAlive) bot.NetTurn = 1;
                    k.L = null; break;
                case InputCode.Right:
                    if (tapOn && IsTap(k.R, now) && bot.IsAlive) bot.NetTurn = 2;
                    k.R = null; break;
                case InputCode.Up:
                    if (tapOn && IsTap(k.U, now) && bot.IsAlive) bot.NetTurn = 3;
                    k.U = null; break;
                case InputCode.Down:
                    if (tapOn && IsTap(k.D, now) && bot.IsAlive) bot.NetTurn = 4;
                    k.D = null; break;
            }

            // FIX INPUT: пересчёт по ОСТАВШИМСЯ клавишам — прежняя проверка
            // «обе null → 0» замораживала скорость, оставленную другой клавишей:
            // R отпущена, L зажата — корабль крутился в сторону R
            if (k.L != null && k.R != null) bot.NetYawRate = 0;
            else if (k.L != null) bot.NetYawRate = +TurnSpeedRadPerSecond;
            else if (k.R != null) bot.NetYawRate = -TurnSpeedRadPerSecond;
            else bot.NetYawRate = 0;

            if (k.U != null && k.D != null) bot.NetPitchRate = 0;
            else if (k.U != null) bot.NetPitchRate = +TurnSpeedRadPerSecond;
            else if (k.D != null) bot.NetPitchRate = -TurnSpeedRadPerSecond;
            else bot.NetPitchRate = 0;
        }

        // FIX STUCK-KEYS: 50-мс keepalive в норме дублирует и PRESS, и RELEASE —
        // отпущенная клавиша доходит максимум за 50 мс. Эта страховка работает
        // только на случай полного молчания гостя (обрыв, краш процесса):
        // если ни одного PRESS от гостя не приходило > 400 мс — считаем, что все
        // его клавиши протухли, иначе бот-игрок крутится в одну сторону вечно.
        private void SweepStuckGuestKeys()
        {
            var now = DateTime.UtcNow;
            const double STUCK_MS = 400;

            foreach (var kv in _guestKeys)
            {
                int seat = kv.Key;
                if (seat < 1 || seat > _bots.Count) continue;
                var bot = _bots[seat - 1];
                var k = kv.Value;

                // Самое свежее подтверждение по любой из 4 клавиш.
                // Если PRESS есть — Seen есть. Если гость отпустил клавишу,
                // keepalive всё равно шлёт RELEASE каждые 50 мс — но Seen
                // не обновляется (обновляется только на PRESS).
                DateTime? latest = null;
                if (k.LSeen.HasValue && (latest == null || k.LSeen > latest)) latest = k.LSeen;
                if (k.RSeen.HasValue && (latest == null || k.RSeen > latest)) latest = k.RSeen;
                if (k.USeen.HasValue && (latest == null || k.USeen > latest)) latest = k.USeen;
                if (k.DSeen.HasValue && (latest == null || k.DSeen > latest)) latest = k.DSeen;

                if (!latest.HasValue) continue;   // гость ещё ничего не жал — не наша забота
                if ((now - latest.Value).TotalMilliseconds <= STUCK_MS) continue;

                // Гость молчит > 400 мс. Сбрасываем всё.
                bool anyPressed = k.L != null || k.R != null || k.U != null || k.D != null;
                if (!anyPressed) continue;

                k.L = k.R = k.U = k.D = null;
                if (bot.IsAlive)
                {
                    bot.NetYawRate = 0;
                    bot.NetPitchRate = 0;
                    System.Diagnostics.Trace.WriteLine(
                        $"[Input] место {seat}: гость молчит {STUCK_MS} мс — руль сброшен");
                }
            }
        }

        // ═══════════════════════════════════════════════════════════════════
        // БЛОК 6. КОНВЕЙЕР ТИКА: ApplyTurn → Advance → CheckCollisions → Update → Frame
        // ═══════════════════════════════════════════════════════════════════

        // Шаг 1 конвейера: применить накопленный поворот
        private void ApplyTurn()
        {
            switch (_pendingTurn)
            {
                case 1: RotateYaw(1); break;    // лево
                case 2: RotateYaw(-1); break;   // право
                case 3: RotatePitch(1); break;  // вверх
                case 4: RotatePitch(-1); break; // вниз
            }
            _pendingTurn = 0;
        }

        // Шаг 2 конвейера: шаг вперёд 
        // Возвращает null, если голова вылетела за арену
        // (TriggerGameOver уже вызван). Через oldTail отдаёт
        // позицию хвоста до сдвига — она нужна для роста.
        private bool Advance(out Point3D newHead, out Point3D oldTail)
        {
            newHead = default;
            oldTail = default;

            // было _direction, теперь _forward
            newHead = _segments[0] + _forward * _step;

            double half = _arenaSize / 1.7;

            //границы куба по всем осям
            if (Math.Abs(newHead.X) > half ||
                Math.Abs(newHead.Y) > half ||
                Math.Abs(newHead.Z) > half)
            {
                TriggerGameOver();
                return false;
            }

            // запоминаем хвост до сдвига
            oldTail = _segments[_segments.Count - 1];

            //сдвиг тела
            for (int i = _segments.Count - 1; i > 0; i--)
            {
                _segments[i] = _segments[i - 1];
            }
            _segments[0] = newHead;

            return true;
        }

        // Шаг 3 конвейера: кристаллы, мины, рост, самопересечение
        // Возвращает true, если игра закончена (TriggerGameOver вызван).
        private bool CheckCollisions(Point3D newHead, Point3D oldTail)
        {
            // Сумма радиусов: голова космолета + кристалл
            double combinedRadius = _segmentRadius + _foodRadius;

            // Допуск «почти коснулся»: если расстояние меньше суммы радиусов + небольшой запас
            // Запас нужен, чтобы компенсировать «пропуск» кадра (космолет пролетел между кадрами)
            double tolerance = 0.8;

            bool ateFood = false;

            for (int i = 0; i < _crystals.Count; i++)
            {
                if (Distance(newHead, _crystals[i]) <= combinedRadius + tolerance)
                {
                    _proxy.RemoveCrystalAt(i);
                    _crystals.RemoveAt(i);
                    ateFood = true;

                    if (_mode == GameMode.FreeHunt)
                    {
                        EnsureCrystals();           // охота: поле кристаллов пополняется, как раньше
                        QueueMineSpawns(1);         // охота: каждый съеденный кристалл добавляет одну мину
                    }                      
                    else
                        QueueMineSpawns(GameConfig.MinesPerCristal);  // миссия: расплата минами
                    
                    // Отсчёт до спавна супер-кристаллов: идёт только пока окно закрыто
                    if (!_superActive)
                    {
                        _eatenSinceSuper++;
                        if (_eatenSinceSuper >= SuperTriggerCount)
                            TrySpawnSuperCrystals();
                    }

                    Score += 10;
                    ScoreChanged?.Invoke(this, Score);
                    CrystalEaten?.Invoke();

                    //// Щит: во время активной защиты счёт заморожен —
                    //// отсчёт возобновится после её окончания («счёт по истечении»)
                    //if (!_protectionActive)
                    //{
                    //    _crystalsSinceShield++;
                    //    if (_crystalsSinceShield >= GameConfig.Shield.TriggerCount)
                    //        SpawnShield();
                    //}

                    ////пока буст активен, отсчёт не идёт.
                    //if (!_boostActive)
                    //{
                    //    _crystalsSinceBoost++;
                    //    if (_crystalsSinceBoost >= GameConfig.Boost.TriggerCount)
                    //        SpawnBoost();
                    //}

                    //_crystalsSinceWeapon++;
                    //System.Diagnostics.Trace.WriteLine($"weapon counter: {_crystalsSinceWeapon}");
                    //if (_crystalsSinceWeapon >= GameConfig.Weapon.TriggerCount)
                    //    SpawnWeapon();

                    if (_mode == GameMode.Mission && _crystals.Count == 0 && _superCrystals.Count == 0)
                    {
                        //TriggerVictory();
                        OpenPortal();
                        return true;
                    }

                    // Единый счётчик суперов: щит / буст / лабиринт решает TrySpawnSuper
                    _crystalsSinceWeapon++;
                    TrySpawnSuper();
                    break;
                }
            }

            // Супер-кристаллы: коллизии те же, что у обычного, награда 20
            for (int i = 0; i < _superCrystals.Count; i++)
            {
                if (Distance(newHead, _superCrystals[i]) <= _segmentRadius + GameConfig.SuperCrystalRadius + tolerance)
                {
                    Score += SuperCrystalScore;
                    ScoreChanged?.Invoke(this, Score);
                    
                    CrystalEaten?.Invoke();

                    _proxy.RemoveSuperCrystalAt(i);
                    _superCrystals.RemoveAt(i);

                    if (_mode == GameMode.FreeHunt)
                        EnsureCrystals();   // съеденный супер заменяется обычным
                    else if (_crystals.Count == 0 && _superCrystals.Count == 0)
                    {
                        TriggerVictory();
                        return true;
                    }

                    //// Щит: супер считается наравне с обычным — тот же freeze во время защиты
                    //if (!_protectionActive)
                    //{
                    //    _crystalsSinceShield++;
                    //    if (_crystalsSinceShield >= GameConfig.Shield.TriggerCount)
                    //        SpawnShield();
                    //}

                    //if (!_boostActive)
                    //{
                    //    _crystalsSinceBoost++;
                    //    if (_crystalsSinceBoost >= GameConfig.Boost.TriggerCount)
                    //        SpawnBoost();
                    //}

                    //_crystalsSinceWeapon++;
                    //if (_crystalsSinceWeapon >= GameConfig.Weapon.TriggerCount)
                    //    SpawnWeapon();

                    _crystalsSinceWeapon++;
                    TrySpawnSuper();
                    break;
                }
            }

            for (int i = 0; i < _shields.Count; i++)
            {
                if (Distance(newHead, _shields[i]) <= _segmentRadius + GameConfig.Shield.FallbackRadius + tolerance)
                {
                    _proxy.RemoveShield();
                    _shields.RemoveAt(i);
                    _shieldOnField = false;
                    _shieldCount--;
                    KickSuperGuarantee();

                    _protectionActive = true;
                    _protectionTimer = GameConfig.Shield.ProtectionTime;
                    _proxy.SetShipShield(true, GameConfig.Shield.ShipHaloRadius);

                    ShieldTaken?.Invoke();
                    break;
                }
            }

            for (int i = 0; i < _boosts.Count; i++)
            {
                if (Distance(newHead, _boosts[i]) <= _segmentRadius + GameConfig.Boost.FallbackRadius + tolerance)
                {
                    _proxy.RemoveBoost();
                    _boosts.RemoveAt(i);
                    _boostOnField = false;
                    _boostCount--;
                    KickSuperGuarantee();

                    _boostActive = true;
                    _boostTimer = GameConfig.Boost.BoostTime;
                    _proxy.SetShipBoost(true, GameConfig.Boost.ShipHaloRadius);

                    BoostTaken?.Invoke();
                    break;
                }
            }

            for (int i = 0; i < _weaponPickups.Count; i++)
            {
                if (Distance(newHead, _weaponPickups[i]) <= _segmentRadius + GameConfig.Weapon.FallbackRadius + tolerance)
                {
                    _proxy.RemoveWeapon();
                    _weaponPickups.RemoveAt(i);
                    _weaponOnField = false;

                    _ammo += GameConfig.Weapon.ShotsPerPickup;   // копим: поверх остатка
                    WeaponTaken?.Invoke();
                    break;
                }
            }

            for (int i = 0; i < _mines.Count; i++)
            {
                if (Distance(newHead, _mines[i]) <= combinedRadius + tolerance)
                {
                    if (_protectionActive)
                    {
                        // Щит гасит мину: без штрафа, мина уничтожена
                        _proxy.RemoveMineAt(i);
                        _mines.RemoveAt(i);
                        EnsureMines();
                        break;
                    }

                    Score -= MineScore;
                    ScoreChanged?.Invoke(this, Score);

                    MineHit?.Invoke();
                    _proxy.RemoveMineAt(i);
                    _mines.RemoveAt(i);

                    if (Score < 0)
                    {
                        TriggerGameOver();
                        return true;
                    }

                    EnsureMines(); //восстанавливаем мины
                    break;
                }
            }

            // Портал: победа засчитывается только за полный пролёт туннеля.
            // objectId — тот же, что в оружейном CheckLabyrinthPass для игрока
            if (_portalActive && _proxy.CheckPortalPass(0, newHead.X, newHead.Y, newHead.Z))
            {
                TriggerMissionTransition();
                return true;
            }

            //рост
            if (ateFood)
            {
                _segments.Add(oldTail);
                _proxy.AddSegment(oldTail.X, oldTail.Y, oldTail.Z, _segmentRadius, _segments.Count - 1);
            }

            //пропуск первых 4 сегментов (было 2)
            if (_segments.Count > 5)
            {
                double crashRadius = _step * 0.6;
                for (int i = 4; i < _segments.Count; i++)
                {
                    if (Distance(newHead, _segments[i]) < crashRadius)
                    {
                        TriggerGameOver();
                        return true;
                    }
                }

                foreach (var bot in _bots)
                {
                    if (!bot.IsAlive) continue;

                    // Корпус бота крупнее сегментной сферы: головной слот — это
                    // корабль, его габарит не покрывается crashRadius. Без этой
                    // проверки игрок пролетает сквозь ботский корпус и его части
                    // перекрывают бота (или наоборот) — «пропадающие куски»
                    if (Distance(newHead, bot.Segments[0]) < _segmentRadius + GameConfig.HullRadius)
                    {
                        // Столкновение с ботским кораблём = столкновение с защищённой
                        // зоной: прежнее поведение — смерть игрока
                        TriggerGameOver();
                        return true;
                    }

                    int hit = FindContactIndex(bot.Segments, newHead, crashRadius);
                    if (hit < 0) continue;

                    System.Diagnostics.Trace.WriteLine(
                        $"[BiteCheck] бот={bot.Id} hit={hit} segs={bot.Segments.Count} " +
                        $"shield={bot.ShieldActive} boost={bot.BoostActive}");

                    if (IsBiteIndex(bot.Segments.Count, hit))
                    {
                        // Укус бота: обрабатываем позже, через очередь
                        _pendingBites.Add(new PendingBite { Attacker = null, Victim = bot, HitIndex = hit });
                    }
                    else if (hit < GameConfig.Bot.ProtectedSegments ||
                             bot.Segments.Count > GameConfig.Bot.MinKeepSegments)
                    {
                        // Защищённая зона или середина тела — прежняя смерть
                        TriggerGameOver();
                        return true;
                    }
                    break;
                }
            }

            return false;
        }

        // Отложенные укусы: жертва за кадр могла умереть или укоротиться —
        // всё перепроверяем перед отрезанием
        private void ProcessDeferredBites()
        {
            if (_pendingBites.Count == 0) return;

            foreach (var b in _pendingBites)
            {
                if (IsGameOver) continue;
                if (b.Attacker != null && !b.Attacker.IsAlive) continue;
                if (b.Victim != null && !b.Victim.IsAlive) continue;

                int count = b.Victim == null ? _segments.Count : b.Victim.Segments.Count;
                int hit = b.HitIndex;
                if (hit >= count) continue;
                if (!IsBiteIndex(count, hit)) continue;

                int cut = count - hit;    // откусываем от hit до самого кончика

                // Правила укуса: за один раз можно откусить не больше BiteZoneLength;
                // после укуса жертва должна остаться не короче MinKeepSegments.
                // Нарушил — умирает АТАКУЮЩИЙ (жадный укус наказывает кусающего),
                // жертва не тронута
                if (cut > GameConfig.Bot.BiteZoneLength ||
                    count - cut < GameConfig.Bot.MinKeepSegments)
                {
                    if (b.Attacker == null)
                    {
                        // Атакующий — игрок
                        TriggerGameOver();
                        return;   // игра кончена — очередь больше не разбираем
                    }
                    else
                    {
                        // Атакующий — бот: умирает тем же путём, что от снаряда
                        // (имя метода смерти бота подставь своё — как у снарядного попадания)
                        KillBot(b.Attacker, "жадный укус");
                    }
                    continue;
                }

                int points = cut * GameConfig.Bot.BiteScorePerSegment;

                // 1. Позиции откусываемых сегментов
                var taken = new List<Point3D>(cut);
                for (int k = 0; k < cut; k++)
                    taken.Add(b.Victim == null ? _segments[hit + k] : b.Victim.Segments[hit + k]);

                // 2. Отрезать у жертвы
                if (b.Victim == null)
                {
                    CutPlayerTail(hit);
                    Score -= points;
                }
                else
                {
                    b.Victim.CutTail(hit);          // метод из прошлого ответа
                    b.Victim.Score -= points;
                }

                // 3. Прицепить к хвосту атакующего
                if (b.Attacker == null)
                {
                    // Хвост игрока удлиняется на месте: дубль последнего сегмента
                    for (int k = 0; k < cut; k++)
                    {
                        Point3D tail = _segments[_segments.Count - 1];
                        _segments.Add(tail);
                        _proxy.AddSegment(tail.X, tail.Y, tail.Z, _segmentRadius, _segments.Count - 1);
                    }
                    Score += points;
                }
                else
                {
                    // Хвост атакующего удлиняется на месте: дублируем последний
                    // сегмент, позиции жертвы не перетаскиваем — иначе хвост
                    // атакующего визуально растянется до места гибели жертвы
                    for (int k = 0; k < cut; k++)
                    {
                        Point3D tail = b.Attacker.Segments[b.Attacker.Segments.Count - 1];
                        b.Attacker.Segments.Add(tail);
                        _proxy.AddSegment(tail.X, tail.Y, tail.Z, b.Attacker.SegmentRadius,
                                          b.Attacker.GlobalId(b.Attacker.Segments.Count - 1));
                    }
                    // новые сегменты должны быть цвета атакующего
                    _proxy.SetBotColor(b.Attacker.Id,
                        b.Attacker.TailColor[0], b.Attacker.TailColor[1], b.Attacker.TailColor[2]);
                    b.Attacker.Score += points;
                }
                if (b.Victim == null || b.Attacker == null)
                    ScoreChanged?.Invoke(this, Score);
            }
            _pendingBites.Clear();
        }

        public void Update()
        {
            if (!IsRunning || IsGameOver || IsPaused) return;
            if (_segments.Count == 0) { TriggerGameOver(); return; }

            // состояние ДО тика — для интерполяции
            _prevPositions.Clear();
            foreach (var s in _segments) _prevPositions.Add(s);            

            UpdateSmoothTurn();

            // Конвейер тика: поворот → шаг → проверки
            ApplyTurn();
            if (!Advance(out Point3D newHead, out Point3D oldTail))
                return;                                            // проигрыш уже оформлен в Advance
            if (CheckCollisions(newHead, oldTail)) return;         // проигрыш уже оформлен

            // FIX AI-STAGGER: 15 ботов одновременно в Decide = пик Update 5-15 мс.
            // Разносим: 5 ботов за тик (ротация _botAiCursor). Каждый бот «думает»
            // раз в 3 тика = 5 раз/сек. Позиции всё равно обновляются каждый тик
            // через Advance — плавность не страдает, только реакция чуть мягче.
            // При 15 ботах — пик Update падает в 3 раза: 5-15 → 2-5 мс.
            {
                const int kBotsPerTick = 15;
                int total = _bots.Count;
                if (total <= kBotsPerTick)
                {
                    // Мало ботов — все думают каждый тик, как раньше
                    UpdateBots(LogicInterval);
                }
                else
                {
                    int processed = 0;
                    for (int i = 0; i < total && processed < kBotsPerTick; i++)
                    {
                        int idx = (_botAiCursor + i) % total;
                        var bot = _bots[idx];
                        if (!bot.IsAlive) continue;
                        bot.Tick(this);
                        processed++;
                    }
                    _botAiCursor = (_botAiCursor + processed) % total;
                }
            }

            // Подсветка границы — раз на логический тик (20 Гц), не на кадр
            if ((_logicTickCounter & 1) == 0)
                UpdateBoundaryHighlights(newHead);

            // состояние ПОСЛЕ тика
            _nextPositions.Clear();
            foreach (var s in _segments) _nextPositions.Add(s);

            //нормализация, чтобы модель не дергалась
            double fl = Math.Sqrt(_forward.X * _forward.X + _forward.Y * _forward.Y + _forward.Z * _forward.Z);
            if (fl > 1e-9) _forward = new Vector3D(_forward.X / fl, _forward.Y / fl, _forward.Z / fl);

            double ud = _up.X * _forward.X + _up.Y * _forward.Y + _up.Z * _forward.Z;
            _up = new Vector3D(_up.X - ud * _forward.X, _up.Y - ud * _forward.Y, _up.Z - ud * _forward.Z);
            double ul = Math.Sqrt(_up.X * _up.X + _up.Y * _up.Y + _up.Z * _up.Z);
            if (ul > 1e-9) _up = new Vector3D(_up.X / ul, _up.Y / ul, _up.Z / ul);

            _nextForward = _forward;
            _nextUp = _up;
            _lastLogicTick = DateTime.UtcNow;

            //FIX: тик выполнен — снапшот с меткой ЭТОГО тика будет консистентен
            _logicTickCounter++;
            _snapshotReady = true;

            if (_logicTickCounter == 1)
                System.Diagnostics.Trace.WriteLine($"[Logic] LogicInterval={LogicInterval * 1000:F1} мс");
        }

        //Это классический паттерн game loop с fixed timestep:

        // Вызывается КАЖДЫЙ КАДР (~60 Гц) из OnFrame. dt — время кадра рендера.
        // Тики (15 Гц) выдаёт аккумулятор: сколько набежало — столько и тиков.
        public void FrameLogic(double dt)
        {
            if (!IsRunning || IsGameOver || IsPaused)
            {
                _logicAccumulator = 0;              // не копить «долг тиков» в паузе/смерти
                return;
            }

            _logicAccumulator += dt;
            if (_logicAccumulator > LogicInterval * 4)
                _logicAccumulator = LogicInterval;  // предохранитель после сна

            while (_logicAccumulator >= LogicInterval)
            {
                _logicAccumulator -= LogicInterval;
                _phTicks++;

                _playTime += LogicInterval;         // игровое время — по тикам, не по кадрам

                _prevForward = _forward;
                _prevUp = _up;

                // Поворот — на тик, синхронно с позициями: prev/next обновляются
                // тогда же, когда _prevPositions/_nextPositions, и по той же альфе.
                if (_yawRate != 0 || _pitchRate != 0)
                {
                    if (_yawRate != 0) RotateYawContinuos(_yawRate * LogicInterval);
                    if (_pitchRate != 0) RotatePitchContinuos(_pitchRate * LogicInterval);
                }

                SweepStuckGuestKeys();
                _ph.Restart(); Update(); _ph.Stop(); _msBrain += _ph.Elapsed.TotalMilliseconds;
                OnLogicTick?.Invoke();   // ← хост отправляет снапшот после каждого тика

                //_nextForward = _forward;
                //_nextUp = _up;

                long nowTick = Stopwatch.GetTimestamp();
                double gapSincePrev = (nowTick - _lastTickSw) / (double)Stopwatch.Frequency;
                if (gapSincePrev > 0.01 && gapSincePrev < 0.5)
                    _realLogicPeriod = _realLogicPeriod * 0.8 + gapSincePrev * 0.2; // EMA
                _lastTickSw = nowTick;

                if (gapSincePrev > _gapMax) _gapMax = gapSincePrev;
                if (gapSincePrev < _gapMin) _gapMin = gapSincePrev;

                // Всё, что раньше шло по dt кадра, — теперь по LogicInterval на тик.
                // Иначе при 60 вызовах/с эти системы шли бы в 4 раза быстрее.
                TickSuperCrystals(LogicInterval);
                TickShield(LogicInterval);
                TickHealth(LogicInterval);
                TickBoost(LogicInterval);
                TickWeapon(LogicInterval);
                TickSuperGuarantee(LogicInterval);
                _ph.Restart(); TickProjectiles(LogicInterval); _ph.Stop(); _msProj += _ph.Elapsed.TotalMilliseconds;
                _ph.Restart(); ProcessDeferredMineSpawns(); _ph.Stop(); _msSpawn += _ph.Elapsed.TotalMilliseconds;
                _ph.Restart(); ProcessDeferredBites(); _ph.Stop();

                _pulsePhase += LogicInterval * (2.0 * Math.PI / 0.4);
            }

            // Диагностика [Near] — раз в секунду (сканирование внутри порога не запускается)
            if ((DateTime.UtcNow - _lastNearLog).TotalSeconds > 1.0)
            {
                double minD = double.MaxValue;
                int nearBot = -1, nearId = -1;
                foreach (var bot in _bots)
                {
                    if (!bot.IsAlive) continue;
                    for (int i = 2; i < bot.Next.Count; i++)
                    {
                        double d = Distance(bot.Next[i], _segments[0]);
                        if (d < minD) { minD = d; nearBot = bot.Id; nearId = i; }
                    }
                    double dShip = Distance(bot.Segments[0], _segments[0]);
                    if (dShip < minD) { minD = dShip; nearBot = bot.Id; nearId = -1; }
                }

                if (minD < 30.0)
                {
                    _lastNearLog = DateTime.UtcNow;
                    if (nearId < 0)
                        System.Diagnostics.Trace.WriteLine(
                            $"[Near] бот {nearBot} КОРАБЛЬ в {minD:F1} от кабины");
                    else
                        System.Diagnostics.Trace.WriteLine(
                            $"[Near] бот {nearBot} сегмент {nearId} в {minD:F1} от кабины");
                }
            }

            // Сводка логики — раз в секунду. Трейс «Лог FPS: 12» больше не нужен:
            // FPS рендера и так печатает FrameRender, а скорость тиков — здесь.
            if ((DateTime.UtcNow - _phLast).TotalSeconds >= 1.0)
            {
                _phLast = DateTime.UtcNow;
                System.Diagnostics.Trace.WriteLine(
                    $"[Tick] мозг: {_msBrain:F2} | коллизии: {_msCollide:F2} | " +
                    $"снаряды: {_msProj:F2} | спавн: {_msSpawn:F2} ({(int)_msSpawnCount} мин) | тиков: {_phTicks}" +
                    $" | период: {(_phTicks > 0 ? 1000.0 / _phTicks : 0):F1} мс" +
                    $" | зазор: {(_gapMin == double.MaxValue ? 0 : _gapMin * 1000):F0}–{_gapMax * 1000:F0} мс");
                _msBrain = _msCollide = _msProj = _msSpawn = _msSpawnCount = 0;
                _phTicks = 0;

                _gapMin = double.MaxValue;   // ← ДОБАВИТЬ: окно измерения — следующая секунда
                _gapMax = 0;                 // ← ДОБАВИТЬ
            }
        }

        // ТОЛЬКО РЕНДЕР. Вызывается из OnFrame (~60 Гц).
        private double _tRenderSum;
        private int _renderFrames;
        private DateTime _renderSec = DateTime.UtcNow;
        private DateTime _lastRenderAt = DateTime.UtcNow;   // ← новое поле

        public void FrameRender()
        {
            // FIX SPIN-60HZ: вращение кристаллов на 60 Hz, не на 12.
            // Раньше UpdateSpin(dt) был в FrameLogic — _spinAngle менялся 12 раз/сек,
            // UpdateCrystalOrientations в Render использовал ту же _spinAngle 5 кадров
            // подряд. 140 кристаллов + ореолы вращались рывками 12 Hz — визуально
            // "весь экран дёргается" в любом режиме.
            //
            // Реальный dt между кадрами рендера. Предохранитель 0.1 — после сна.
            DateTime now = DateTime.UtcNow;
            double dtRender = (now - _lastRenderAt).TotalSeconds;
            _lastRenderAt = now;
            if (dtRender > 0.1) dtRender = 0.1;
            if (dtRender < 0.0001) dtRender = 0.0001;

            _proxy.UpdateSpin(dtRender);   // ← вращение на 60 Hz
            _elapsed += dtRender;

            _renderWatch.Restart();
            Render();
            _renderWatch.Stop();
            double tRender = _renderWatch.Elapsed.TotalMilliseconds;

            _tRenderSum += tRender;
            _renderFrames++;

            if ((DateTime.UtcNow - _renderSec).TotalSeconds >= 1.0)
            {
                double sec = (DateTime.UtcNow - _renderSec).TotalSeconds;
                double rAvg = _tRenderSum / _renderFrames;
                System.Diagnostics.Trace.WriteLine(
                    $"Ренд: {rAvg:F2} мс | FPS: {_renderFrames / sec:F1}");
                _tRenderSum = 0;
                _renderFrames = 0;
                _renderSec = DateTime.UtcNow;
            }
        }

        // ═══════════════════════════════════════════════════════════════════
        // БЛОК 7. РЕНДЕР: интерполяция и отправка в прокси
        // ═══════════════════════════════════════════════════════════════════

        //Каждая позиция сегмента вычисляется как lerp(prev, next, alpha).
        //То есть визуально змейка «плывёт» между логическими позициями,
        //а не прыгает раз в 50 мс.Аналогично интерполируются _forward и _up,
        //с последующей ортогонализацией, чтобы базис не «съезжал» из-за
        //смешивания двух состояний.
        //Здесь же вызываются _proxy.SetOrientation(...) и _proxy.UpdateCrystalOrientations()
        //— OCCT получает актуальные оси полёта.

        //плавно тянет visuals от прошлого тика к новому
        public void Render()
        {
            if (_segments.Count == 0) return;

            // Прошло с тика / РЕАЛЬНЫЙ средний период. При стабильных 60 FPS
            // EMA ≈ LogicInterval, а при просадках FPS (кадры 20-25 мс) зазор между
            // тиками растёт — альфа дотянет до 1.0 ровно к следующему тику,
            // без ступора на клампе.
            double sinceUpdate = (Stopwatch.GetTimestamp() - _lastTickSw) / (double)Stopwatch.Frequency;
            double alpha = sinceUpdate / _realLogicPeriod;
            if (alpha > 1.0) alpha = 1.0;
            if (alpha < 0.0) alpha = 0.0;

            double fx = _prevForward.X + (_nextForward.X - _prevForward.X) * alpha;
            double fy = _prevForward.Y + (_nextForward.Y - _prevForward.Y) * alpha;
            double fz = _prevForward.Z + (_nextForward.Z - _prevForward.Z) * alpha;
            double ux = _prevUp.X + (_nextUp.X - _prevUp.X) * alpha;
            double uy = _prevUp.Y + (_nextUp.Y - _prevUp.Y) * alpha;
            double uz = _prevUp.Z + (_nextUp.Z - _prevUp.Z) * alpha;

            // 1. Нормализуем forward
            double flen = Math.Sqrt(fx * fx + fy * fy + fz * fz);
            if (flen > 1e-9) { fx /= flen; fy /= flen; fz /= flen; }

            // 2. Ортогонализуем up: убираем компоненту вдоль forward
            double dot = ux * fx + uy * fy + uz * fz;
            ux -= dot * fx; uy -= dot * fy; uz -= dot * fz;

            // 3. Нормализуем up
            double ulen = Math.Sqrt(ux * ux + uy * uy + uz * uz);
            if (ulen > 1e-9) { ux /= ulen; uy /= ulen; uz /= ulen; }

            //_watch.Restart();
            //if (!SuppressCamera)
            //    _proxy.FollowHead(0);
            //_watch.Stop();
            //_tCamera += _watch.Elapsed.TotalMilliseconds;

            _watch.Restart();
            _proxy.SetOrientation(fx, fy, fz, ux, uy, uz);
            _proxy.UpdateCrystalOrientations();
            _watch.Stop();
            _tCrystals += _watch.Elapsed.TotalMilliseconds;

            _watch.Restart();
            for (int i = 0; i < _nextPositions.Count; i++)
            {
                Point3D prev = i < _prevPositions.Count ? _prevPositions[i] : _nextPositions[i];
                Point3D next = _nextPositions[i];

                double x = prev.X + (next.X - prev.X) * alpha;
                double y = prev.Y + (next.Y - prev.Y) * alpha;
                double z = prev.Z + (next.Z - prev.Z) * alpha;

                if (i == 0)
                {
                    _headWatch.Restart();
                    if (_shipLoaded)
                        _proxy.PlaceShip(x, y, z, fx, fy, fz, ux, uy, uz, _elapsed);
                    else
                        _proxy.MoveHead(0, x, y, z);
                    _headWatch.Stop();
                    _tHead += _headWatch.Elapsed.TotalMilliseconds;
                }
                else
                {                    
                    _proxy.MoveSegment(i, x, y, z);
                }
            }
            _watch.Stop();
            _tSegments += _watch.Elapsed.TotalMilliseconds;

            foreach (var bot in _bots)
                bot.Render(alpha);

            _watch.Restart();
            if (!SuppressCamera)            // свободная камера: не трогаем eye/center/up
                _proxy.FollowHead(0);       // камера — ПОСЛЕ перемещения всех объектов
            _watch.Stop();
            _tCamera += _watch.Elapsed.TotalMilliseconds;

            _watch.Restart();
            _proxy.Redraw();
            _watch.Stop();
            _tRedraw += _watch.Elapsed.TotalMilliseconds;
        }

        // ═══════════════════════════════════════════════════════════════════
        // БЛОК 8. ПОВОРОТЫ: тап/удержание
        // ═══════════════════════════════════════════════════════════════════
        private void UpdateSmoothTurn()
        {
            if (!TapTurnEnabled) return; // в плавном режиме всё решают StartTurn/ReleaseTurn
            if (_smoothActive) return;

            // Дискретный режим: как раньше — ждём порог удержания
            DateTime now = DateTime.UtcNow;
            if (_leftPressTime.HasValue && now - _leftPressTime.Value > HoldThreshold ||
                _rightPressTime.HasValue && now - _rightPressTime.Value > HoldThreshold ||
                _upPressTime.HasValue && now - _upPressTime.Value > HoldThreshold ||
                _downPressTime.HasValue && now - _downPressTime.Value > HoldThreshold)
            {
                _smoothActive = true;
                ApplyHeldDirections();
            }
        }

        private void ApplyHeldDirections()
        {
            bool up = _upPressTime.HasValue, down = _downPressTime.HasValue;
            bool left = _leftPressTime.HasValue, right = _rightPressTime.HasValue;

            if (up && down) _pitchRate = 0;
            else if (up) _pitchRate = TurnSpeedRadPerSecond;
            else if (down) _pitchRate = -TurnSpeedRadPerSecond;
            else _pitchRate = 0;

            if (left && right) _yawRate = 0;
            else if (left) _yawRate = TurnSpeedRadPerSecond;
            else if (right) _yawRate = -TurnSpeedRadPerSecond;
            else _yawRate = 0;
        }

        // ═══════════════════════════════════════════════════════════════════
        // БЛОК 9. ПОДСВЕТКА ГРАНИЦЫ (режим «без стен»)
        // ═══════════════════════════════════════════════════════════════════
        // Подсветка границы в режиме «без стен».
        // Для каждой из 6 плоскостей: дистанция головы до плоскости,
        // точка удара курса и пятно подсветки, растущее по мере приближения.
        private void UpdateBoundaryHighlights(Point3D head)
        {
            var wanted = new Dictionary<(int axis, int side, int i, int j), double>();

            if (WallsOff)
            {
                double half = _arenaSize / 2.0;
                int n = (int)Math.Round(_arenaSize / _cellSize); // ячеек на сторону

                for (int axis = 0; axis < 3; axis++)
                {
                    double coord = axis == 0 ? head.X : axis == 1 ? head.Y : head.Z;
                    double f = axis == 0 ? _forward.X : axis == 1 ? _forward.Y : _forward.Z;

                    double d = half - Math.Abs(coord);   // дистанция до плоскости
                    if (d > WarnRadius) continue;

                    int side = coord >= 0 ? 1 : -1;

                    // Точка удара: продолжаем курс до пересечения с плоскостью.
                    // t = d / |f_оси| — луч из головы вдоль forward до плоскости.
                    // Если к плоскости не летим — берём проекцию головы на неё.
                    bool flyingTo = f * side > 1e-6;
                    double t = flyingTo ? d / Math.Abs(f) : 0.0;
                    double ix = head.X + _forward.X * t;
                    double iy = head.Y + _forward.Y * t;
                    double iz = head.Z + _forward.Z * t;

                    // Пятно: на входе в зону — 0.75 клетки (горит одна ячейка),
                    // у самой границы — весь WarnRadius. Максимум гарантирует,
                    // что хотя бы ближайшая ячейка загорится сразу.
                    double r = Math.Max(_cellSize * 0.75, WarnRadius - d);

                    for (int i = 0; i < n; i++)
                    {
                        for (int j = 0; j < n; j++)
                        {
                            double u = -half + (i + 0.5) * _cellSize;
                            double v = -half + (j + 0.5) * _cellSize;

                            double du, dv;
                            if (axis == 0) { du = iy - u; dv = iz - v; }
                            else if (axis == 1) { du = ix - u; dv = iz - v; }
                            else { du = ix - u; dv = iy - v; }

                            double dist = Math.Sqrt(du * du + dv * dv);
                            if (dist > r) continue;

                            // Пространственный градиент: 1.0 в точке удара, 0.0 на краю пятна
                            double level = 1.0 - dist / r;

                            // Временной градиент: пульс 0.78..1.0 — пятно «дышит» даже в покое
                            double pulse = 0.6 + 0.4 * (0.5 + 0.5 * Math.Sin(_pulsePhase)); // размах 0.6..1.0

                            wanted[(axis, side, i, j)] = level * pulse;
                        }
                    }
                }
            }

            // Гасим пропавшие, обновляем заметно изменившиеся
            foreach (var c in _highlightCells)
                if (!wanted.ContainsKey(c.Key))
                    _proxy.SetHighlightLevel(c.Key.axis, c.Key.side, c.Key.i, c.Key.j, 0.0);

            foreach (var kv in wanted)
            {
                if (!_highlightCells.TryGetValue(kv.Key, out double prev) ||
                    Math.Abs(prev - kv.Value) > 0.05)
                    _proxy.SetHighlightLevel(kv.Key.axis, kv.Key.side, kv.Key.i, kv.Key.j, kv.Value);
            }

            _highlightCells.Clear();
            foreach (var kv in wanted) _highlightCells[kv.Key] = kv.Value;

            _proxy.CommitHighlights();   // одна перерисовка на весь тик
        }

        // ═══════════════════════════════════════════════════════════════════
        // БЛОК 10. СПАВН И ТАЙМЕРЫ ОБЪЕКТОВ
        // ═══════════════════════════════════════════════════════════════════

        //Поиск свободного места(FindFreeSpot)
        //Случайная точка с проверкой: не на змейке, не на кристалле,
        //не на мине.До 200 попыток; если не нашли — ставим куда угодно
        //(иначе игра зависнет, если арена забита объектами).
        private Point3D FindCenterSpot()
        {
            double r = ArenaSize * 0.3;   // радиус центральной зоны — крути по вкусу
            for (int attempt = 0; attempt < 25; attempt++)
            {
                var p = new Point3D(
                    (_rand.NextDouble() * 2 - 1) * r,
                    (_rand.NextDouble() * 2 - 1) * r,
                    (_rand.NextDouble() * 2 - 1) * r);
                if (IsFree(p, full: true)) return p;   // та же проверка, что внутри FindFreeSpot
            }
            return FindFreeSpot();   // не нашли за 40 попыток — как обычно
        }

        private Point3D FindFreeSpot()
        {
            const double margin = 1.5;
            for (int attempt = 0; attempt < 25; attempt++)
            {
                var p = RandomPoint(margin);
                if (IsFree(p, full: true)) return p;
            }
            for (int attempt = 0; attempt < 25; attempt++)
            {
                var p = RandomPoint(margin);
                if (IsFree(p, full: false)) return p;
            }
            return RandomPoint(margin);   // астрономически маловероятно после второго прохода
        }

        private Point3D RandomPoint(double margin) => new Point3D(
        _rand.NextDouble() * (_arenaSize - 2 * margin) - (_arenaSize / 2 - margin),
        _rand.NextDouble() * (_arenaSize - 2 * margin) - (_arenaSize / 2 - margin),
        _rand.NextDouble() * (_arenaSize - 2 * margin) - (_arenaSize / 2 - margin));

        private static double DistanceSq(Point3D a, Point3D b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            return dx * dx + dy * dy + dz * dz;
        }

        private bool IsFree(Point3D p, bool full)
        {
            double segR = _segmentRadius + _foodRadius + 2.0;
            double segR2 = segR * segR;
            foreach (var s in _segments)
                if (DistanceSq(p, s) < segR2) return false;
            foreach (var bot in _bots)
            {
                if (!bot.IsAlive) continue;
                foreach (var s in bot.Segments)
                    if (DistanceSq(p, s) < segR2) return false;
            }

            double wpR = GameConfig.Weapon.FallbackRadius * 2 + 2.0;
            double wpR2 = wpR * wpR;
            foreach (var s in _weaponPickups)
                if (DistanceSq(p, s) < wpR2) return false;

            double shR = GameConfig.Shield.FallbackRadius * 2 + 2.0;
            double shR2 = shR * shR;
            foreach (var s in _shields)
                if (DistanceSq(p, s) < shR2) return false;

            if (!full) return true;

            double crR = _foodRadius * 2 + 2.0;
            double crR2 = crR * crR;
            foreach (var c in _crystals)
                if (DistanceSq(p, c) < crR2) return false;
            double suR = GameConfig.SuperCrystalRadius * 2 + 2.0;
            double suR2 = suR * suR;
            foreach (var s in _superCrystals)
                if (DistanceSq(p, s) < suR2) return false;
            foreach (var m in _mines)
                if (DistanceSq(p, m) < crR2) return false;

            return true;
        }
        
        private void EnsureCrystals()
        {
            // Сумма обычных и супер не должна превышать норму поля —
            // иначе во время окна кристаллы начнут размножаться
            while (_crystals.Count + _superCrystals.Count < _crystalCount)
            {
                Point3D p = FindFreeSpot();
                _crystals.Add(p);
                _proxy.AddCrystalAt(_crystals.Count - 1, p.X, p.Y, p.Z, _foodRadius);
            }
        }

        private void EnsureMines()
        {
            while (_mines.Count < _mineCount)
            {
                Point3D p = FindFreeSpot();
                _mines.Add(p);
                _proxy.AddMineAt(_mines.Count - 1, p.X, p.Y, p.Z, _foodRadius);
            }
        }

        // Поставить мины «в очередь»: реальное создание геометрии размажется по кадрам
        private void QueueMineSpawns(int count)
        {
            // не выходим за потолок арены с учётом уже запланированных
            int room = GameConfig.MaxMineCount - _mines.Count - _pendingMineSpawns;
            if (room <= 0) return;
            if (count > room) count = room;
            _pendingMineSpawns += count;
        }

        private void SpawnOneMine()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Point3D p = FindFreeSpot();
            double tSearch = sw.Elapsed.TotalMilliseconds;
            _mines.Add(p);
            _proxy.AddMineAt(_mines.Count - 1, p.X, p.Y, p.Z, _foodRadius);
            sw.Stop();
            System.Diagnostics.Trace.WriteLine(
                                         $"[MineSpawn] поиск {tSearch:F3} | всего {sw.Elapsed.TotalMilliseconds:F3} мс");
        }

        // Вызывается из Frame раз в кадр, только пока партия активна
        private void ProcessDeferredMineSpawns()
        {
            if (_pendingMineSpawns <= 0) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int spawned = 0;   // ← сколько реально заспавнили за этот кадр

            // Потолок мин един для обоих режимов: и стартовый набор миссии,
            // и «+3 за кристалл» упираются в глобальный MaxMineCount.
            // Рост поля при этом не ограничен — только глобальный потолок
            int mineCap = GameConfig.MaxMineCount;

            do
            {
                if (_mines.Count + _pendingMineSpawns >= mineCap)
                {
                    _pendingMineSpawns = 0;
                    break;
                }

                SpawnOneMine();
                _pendingMineSpawns--;
                spawned++;

                // FIX MINE-SPAWN-RATE: 1 мина за Update. SpawnOneMine = 1.2–2.6 мс,
                // бюджет 1.0 мс не всегда отсекает второй вызов (если первый успел < 1 мс,
                // sw.Elapsed ещё < 1.0 → while заходит на вторую итерацию). Явный лимит.
                // Остальные мины — следующими Update'ами (12 Hz), 1-2 мины/сек в среднем.
                if (spawned >= 1) break;
            }
            while (_pendingMineSpawns > 0 && sw.Elapsed.TotalMilliseconds < MineSpawnBudgetMs);

            _msSpawnCount += spawned;
        }

        private void TrySpawnSuper()
        {
            if (_crystalsSinceWeapon < GameConfig.Weapon.TriggerCount) return;
            if (!PickAndSpawnSuper()) return;   // слоты заняты — счётчик копим дальше
            _crystalsSinceWeapon = 0;
        }

        // Выбор типа и спавн. true — что-то заспавнено.
        private bool PickAndSpawnSuper()
        {
            var options = new List<int>();
            if (_shieldCount < SuperItems.MaxShields && !_shieldOnField && !_protectionActive) options.Add(0);
            if (_boostCount < SuperItems.MaxBoosts && !_boostOnField && !_boostActive) options.Add(1);
            if (_labCount < SuperItems.MaxLabyrinths && !_labOpen) options.Add(2);
            if (options.Count == 0) return false;

            int pick = options[_rand.Next(options.Count)];
            if (pick == 0) SpawnShield();
            else if (pick == 1) SpawnBoost();
            else SpawnLabyrinth();
            return true;
        }

        // Гарантированный супер вне счётчика кристаллов: лабиринт приходит
        // по ритму, а не по везению. Лимит «не больше 2 на поле» соблюдаем
        private void TickSuperGuarantee(double dt)
        {
            if (IsGameOver || !IsRunning) return;
            _superGuaranteeTimer -= dt;
            if (_superGuaranteeTimer > 0) return;
            _superGuaranteeTimer = SuperItems.GuaranteeSeconds;

            int onField = (_shieldOnField ? 1 : 0) + (_boostOnField ? 1 : 0) + (_labOpen ? 1 : 0);
            if (onField >= 2) return;   // и так норма — пересидим цикл
            PickAndSpawnSuper();
        }

        // Ускорить появление второго супера: как только один предмет ушёл
        // с поля, следующий ждать не 40 сек, а до 8
        private void KickSuperGuarantee()
        {
            _superGuaranteeTimer = Math.Min(_superGuaranteeTimer, 8.0);
        }

        // Спавн супер-кристаллов: три обычных случайных заменяются крупными фиолетовыми.
        // Сумма кристаллов на поле не меняется — счёт не дёргается.
        private void TrySpawnSuperCrystals()
        {
            if (_superActive) return;
            if (_crystals.Count < SuperBatchCount) return;   // заменять нечего — ждём следующего съеденного

            // Три случайных разных индекса; удаляем по убыванию, чтобы не сдвинуть невыданные
            var picked = new List<int>();
            while (picked.Count < SuperBatchCount)
            {
                int k = _rand.Next(_crystals.Count);
                if (!picked.Contains(k)) picked.Add(k);
            }
            picked.Sort((a, b) => b.CompareTo(a));

            foreach (int idx in picked)
            {
                Point3D p = _crystals[idx];
                _crystals.RemoveAt(idx);
                _proxy.RemoveCrystalAt(idx);
                _superCrystals.Add(p);
                _proxy.AddSuperCrystalAt(p.X, p.Y, p.Z, _foodRadius);
            }

            _superActive = true;
            _superTimer = SuperDuration;
            _eatenSinceSuper = 0;   // новый отсчёт начнётся только после конца минуты

            SuperSpawned?.Invoke();
        }

        private void SpawnShield()
        {
            // Кап: больше двух щитов одновременно нельзя — ждём освобождения слота.
            // Счётчик кристаллов НЕ сбрасываем: спавн случится, как только место освободится
            if (_shieldCount >= SuperItems.MaxShields) return;

            if (_shieldOnField || _protectionActive) return;   // второй щит не нужен

            Point3D p = FindFreeSpot();
            _shields.Add(p);
            _proxy.AddShieldAt(p.X, p.Y, p.Z, GameConfig.Shield.FallbackRadius);
            _shieldOnField = true;
            _shieldLifeTimer = GameConfig.Shield.LifeTime;
            _crystalsSinceShield = 0;   // счёт к следующему щиту — после его судьбы
            _shieldCount++;
            ShieldSpawned?.Invoke();
        }
        
        private void SpawnBoost()
        {
            if (_boostCount >= SuperItems.MaxBoosts) return;

            if (_boostOnField || _boostActive) return;   // второй буст не нужен

            Point3D p = FindFreeSpot();
            _boosts.Add(p);
            _proxy.AddBoostAt(p.X, p.Y, p.Z, GameConfig.Boost.FallbackRadius);
            _boostOnField = true;
            _boostLifeTimer = GameConfig.Boost.LifeTime;
            _crystalsSinceBoost = 0;
            _boostCount++;
            BoostSpawned?.Invoke();
        }

        private void SpawnLabyrinth()
        {
            if (_portalActive) return;
            if (_labOpen || _labCount >= SuperItems.MaxLabyrinths) return;

            Point3D p = FindCenterSpot();
            var pts = new List<Point3D>();
            var dirs = new List<Vector3D>();
            BuildLabPath(p, pts, dirs);        // ← гладкий путь из исправленного BuildLabPath
            _labPtsC = pts;                    // маршруты ботов в депо — по точкам пути

            _labEntry = p; _labAxis = dirs[0].Normalized();
            _labOpen = true;
            _labCount++;

            // Кольца — по точкам и касательным пути: каждый тор получает своё
            // направление, коридор повторяет плавный изгиб. Гладкость обеспечена
            // самим BuildLabPath: доворот на каждое кольцо вместо ступеньки
            _proxy.BeginLabyrinth(Labyrinth.RingCount);
            for (int i = 0; i < pts.Count; i++)
                _proxy.AddLabRing(i, pts[i].X, pts[i].Y, pts[i].Z,
                    dirs[i].X, dirs[i].Y, dirs[i].Z);
            _proxy.FinishLabyrinth();

            _weaponLifeTimer = GameConfig.Weapon.LifeTime;
            WeaponSpawned?.Invoke();
        }

        // Портал перехода на следующий уровень. Геометрия — та же функция,
        // что у оружейного лабиринта, но другая палитра: оружейный — зелёный,
        // переходный — золотой (видно издалека, путать нельзя)
        // Портал перехода на следующий уровень: тот же BuildLabPath, но
        // палитра золотая — оружейный зелёный, спутать невозможно
        private void SpawnVictoryPortal()
        {
            if (_portalActive) return;
            _proxy.ClosePortal();

            // Портал занимает место оружейного лабиринта: гасим коридор оружия
            // и с маршрутов ботов — depо больше не существует
            if (_labOpen)
            {
                _labOpen = false;
                _weaponLifeTimer = 0;
                _labPtsC?.Clear();          // маршруты ботов в депо — тоже мертвы
                _proxy.CloseLabyrinth();    // кольца с экрана, стейт детектора в ноль
            }

            Point3D p = FindCenterSpot();
            var pts = new List<Point3D>();
            var dirs = new List<Vector3D>();
            BuildLabPath(p, pts, dirs);

            // Маршруты ботов (depо) НЕ заполняем: в портал идут только игроки
            _portalPts.Clear();
            _portalPts.AddRange(pts);
            _portalEntry = p;
            _portalAxis = dirs[0].Normalized();
            _portalActive = true;

            _proxy.BeginPortal(pts.Count);
            for (int i = 0; i < pts.Count; i++)
                _proxy.AddPortalRing(i, pts[i].X, pts[i].Y, pts[i].Z,
                    dirs[i].X, dirs[i].Y, dirs[i].Z);
            _proxy.FinishPortal();

            System.Diagnostics.Trace.WriteLine("[Mission] портал перехода открыт");
            PortalSpawned?.Invoke();
        }

        // Все кристаллы собраны: не конец, а открытие выхода.
        // Партия продолжается — мины и боты никуда не деваются
        private void OpenPortal()
        {
            if (_portalActive) return;
            SpawnVictoryPortal();
        }

        // Голова внутри объёма портала. Координаты и радиус подставим
        // из оружейного лабиринта — там они уже вычисляются
        private bool PortalContains(Point3D head)
        {
            // ЗАГЛУШКА до прихода геометрии: центр портала и радиус
            const double radius = 5.0;
            // return Distance(head, _portalCenter) <= radius;
            return false;
        }

        // Игрок вошёл в портал: оформление победы — прежнее TriggerVictory,
        // но с пометкой «переход», чтобы баннер показал правильный текст
        private void TriggerMissionTransition()
        {
            _portalActive = false;
            TriggerVictory();   // Victory-событие и баннер — как раньше
        }

        // Таймер окна: выжившие супер-кристаллы возвращаются в пул обычных.
        // Вызывается из Frame — на паузе и после проигрыша минута замирает.
        private void TickSuperCrystals(double dt)
        {
            if (!_superActive) return;

            _superTimer -= dt;
            if (_superTimer > 0) return;

            for (int i = 0; i < _superCrystals.Count; i++)
            {
                Point3D p = _superCrystals[i];
                _proxy.RemoveSuperCrystalAt(i);
                _crystals.Add(p);
                _proxy.AddCrystalAt(_crystals.Count - 1, p.X, p.Y, p.Z, _foodRadius);
            }
            _superCrystals.Clear();
            _superActive = false;
        }
        private void TickShield(double dt)
        {
            if (_shieldOnField)
            {
                _shieldLifeTimer -= dt;
                if (_shieldLifeTimer <= 0)
                {
                    _proxy.RemoveShield();
                    _shields.Clear();
                    _shieldOnField = false;
                    _shieldCount--;
                    _crystalsSinceShield = 0;   // не взяли — отсчёт заново
                    KickSuperGuarantee();
                    ShieldExpired?.Invoke();
                }
            }

            if (_protectionActive)
            {
                _protectionTimer -= dt;
                if (_protectionTimer <= 0)
                {
                    _protectionActive = false;
                    _proxy.SetShipShield(false, 0.0);
                    _crystalsSinceShield = 0;   // «счёт по истечении» — с нуля
                    ShieldWoreOff?.Invoke();
                }
            }
        }

        private void TickBoost(double dt)
        {
            if (_boostOnField)
            {
                _boostLifeTimer -= dt;
                if (_boostLifeTimer <= 0)
                {
                    _proxy.RemoveBoost();
                    _boosts.Clear();
                    _boostOnField = false;
                    _boostCount--;
                    _crystalsSinceBoost = 0;   // не взяли — отсчёт заново
                    KickSuperGuarantee();
                    BoostExpired?.Invoke();
                }
            }

            if (_boostActive)
            {
                _boostTimer -= dt;
                if (_boostTimer <= 0)
                {
                    _boostActive = false;
                    _proxy.SetShipBoost(false, 0.0);
                    _crystalsSinceBoost = 0;
                    BoostWoreOff?.Invoke();
                }
            }
        }

        // Окно неуязвимости тикает каждый кадр, независимо от пауз логики
        private void TickHealth(double dt)
        {
            if (_hitInvuln > 0)
                _hitInvuln -= dt;
        }

        //ОРУЖИЕ
        private void SpawnWeapon()
        {
            if (_weaponOnField) return;   // второй пикап не нужен — активный ещё на поле

            // ── Откат: прежняя сфера, без изменений ──
            Point3D old = FindFreeSpot();
            _weaponPickups.Add(old);
            _proxy.AddWeaponAt(old.X, old.Y, old.Z, GameConfig.Weapon.FallbackRadius);
            _weaponOnField = true;
            _weaponLifeTimer = GameConfig.Weapon.LifeTime;   // 30 секунд на поднятие
            _crystalsSinceWeapon = 0;
            WeaponSpawned?.Invoke();
            System.Diagnostics.Trace.WriteLine("[Weapon] пикап заспавнен");
        }

        private void ApplyRefill(int id)
        {
            if (id == 0)
            {
                double oldHp = _health;
                _health = GameConfig.Health.MaxHits;        // полный заряд — из конфига, не магическим числом
                _ammo = GameConfig.Labyrinth.SpawnAmmo;
                _crosshairUnlocked = true;                  // прицел открыт
                _proxy.SetCrosshair(true, Head.X, Head.Y, Head.Z, GameConfig.Weapon.FallbackRadius);
                HealthChanged?.Invoke(_health);             
                System.Diagnostics.Trace.WriteLine(
                    $"[Refill] игрок hp={oldHp:F0}->{_health} ammo={_ammo}");
            }
            else
            {
                var bot = Bots[id - 1];
                bot.Health = Math.Min(GameConfig.Bot.MaxHealth, bot.Health + 1);
                bot.Ammo = GameConfig.Labyrinth.SpawnAmmo;
                System.Diagnostics.Trace.WriteLine($"[Refill] бот {bot.Id} ammo={bot.Ammo}");
            }
            _refillCooldown[id] = GameConfig.Labyrinth.PassCooldown;
        }

        private void TickWeapon(double dt)
        {
            // Кулдауны тикают всегда, при любом режиме — иначе стрельба блокируется
            if (_fireCooldown > 0)
                _fireCooldown -= dt;

            // кулдауны тикают всегда
            for (int i = 0; i < _refillCooldown.Length; i++)
                if (_refillCooldown[i] > 0) _refillCooldown[i] -= dt;

            if (_labOpen)
            {
                _weaponLifeTimer -= dt;
                if (_weaponLifeTimer <= 0)
                {
                    _proxy.CloseLabyrinth();
                    _labOpen = false;
                    _labCount--;              
                    _crystalsSinceWeapon = 0;
                    WeaponExpired?.Invoke();
                }
                else
                {
                    // игрок
                    if (_refillCooldown[0] <= 0 &&
                        _proxy.CheckLabyrinthPass(0, Head.X, Head.Y, Head.Z))
                        ApplyRefill(0);

                    // боты — тот же детектор
                    for (int b = 0; b < Bots.Count; b++)
                    {
                        int id = b + 1;
                        if (!Bots[b].IsAlive || _refillCooldown[id] > 0) continue;
                        Point3D h = Bots[b].Segments[0];
                        if (_proxy.CheckLabyrinthPass(id, h.X, h.Y, h.Z))
                        {
                            ApplyRefill(id);
                            System.Diagnostics.Trace.WriteLine(
                            $"[Refill] бот {b} ammo={Bots[b].Ammo} cd={_refillCooldown[id]:F1}");
                        }
                    }
                }
            }

            if (Labyrinth.UseLabyrinth) return;   // старый пикап не тикаем

            if (_weaponOnField)
            {
                _weaponLifeTimer -= dt;
                if (_weaponLifeTimer <= 0)
                {
                    _proxy.RemoveWeapon();
                    _weaponPickups.Clear();
                    _weaponOnField = false;
                   
                    WeaponExpired?.Invoke();
                }
            }
           
        }

        private void BuildLabPath(Point3D entry, List<Point3D> pts, List<Vector3D> dirs)
        {
            Vector3D dir = new Vector3D(-entry.X, -entry.Y, -entry.Z).Normalized();
            Point3D pos = entry;
            double half = ArenaSize / 2.0;
            // Половинный угол на КАЖДОЕ кольцо вместо полного раз в два:
            // суммарная кривизна та же, но траектория гладкая и торы стыкуются
            double maxBend = Labyrinth.BendRad * 0.5;

            for (int i = 0; i < Labyrinth.RingCount; i++)
            {
                pts.Add(pos);
                dirs.Add(dir);

                // Гладкий изгиб: каждый шаг — небольшой доворот. Рыскание и
                // тангаж независимы, каждая ось с шансом ~1/3 не меняется
                if (i > 0)
                {
                    double yaw = _rand.Next(3) == 0 ? 0 : (_rand.NextDouble() * 2 - 1) * maxBend;
                    double pitch = _rand.Next(3) == 0 ? 0 : (_rand.NextDouble() * 2 - 1) * maxBend;

                    Vector3D helper = Math.Abs(dir.Y) < 0.9 ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0);
                    Vector3D up = (helper - dir * Vector3D.DotProduct(dir, helper)).Normalized();
                    Vector3D right = Vector3D.CrossProduct(dir, up).Normalized();

                    dir = RotateVector(dir, up, yaw);
                    dir = RotateVector(dir, right, pitch).Normalized();
                }

                Point3D next = pos + dir * Labyrinth.Spacing;

                // Границы: не ступенька «развернуться к центру», а мягкий
                // доворот курса — шпилька из колец исключена
                if (Math.Abs(next.X) > half * 0.8 ||
                    Math.Abs(next.Y) > half * 0.8 ||
                    Math.Abs(next.Z) > half * 0.8)
                {
                    Vector3D toCenter = new Vector3D(-pos.X, -pos.Y, -pos.Z).Normalized();
                    dir = (dir + toCenter * 0.7).Normalized();   // смесь курса и курса на центр
                    next = pos + dir * Labyrinth.Spacing;
                }

                pos = next;
            }
        }

        // Боты
        private void SpawnBots()
        {
            _bots.Clear();

            for (int i = 0; i < GameConfig.Bot.Count; i++)
            {
                int seat = i + 1;

                // FIX BOT-NAME: если на seat=i+1 есть гость — берём его имя из HELLO
                // (NetworkClient.GuestName). Нет гостя — fallback: Names[i % Length]
                // (защита от Names.Length < Count). Names пусто — "Bot N".
                string? guestName = NetSession.Client?.GuestName(seat);
                string name;
                if (!string.IsNullOrWhiteSpace(guestName))
                    name = guestName!;
                else if (GameConfig.Bot.Names.Length > 0)
                    name = GameConfig.Bot.Names[i % GameConfig.Bot.Names.Length];
                else
                    name = $"Bot {i + 1}";

                var bot = new BotSnake(i, name, _proxy,
                    _segmentRadius, _foodRadius, _step, _arenaSize, GameConfig.Bot.BaseLength);
                bot.ShipColor = _botColors[i];
                _bots.Add(bot);
            }

            for (int b = 0; b < _bots.Count; b++)
                RegisterBotShipOnScene(b);

            foreach (var bot in _bots)
                RespawnBot(bot);
        }

        private void RespawnBot(BotSnake bot)
        {
            // Точка подальше от игрока: до 100 попыток, иначе — что нашли
            Point3D p = FindFreeSpot();
            for (int attempt = 0; attempt < 100; attempt++)
            {
                if (Distance(p, Head) >= GameConfig.Bot.MinSpawnDistance) break;
                p = FindFreeSpot();
            }

            // Носом к центру арены: боты сразу летят «в игру», а не в стену
            Vector3D dir = new Vector3D(-p.X, -p.Y, -p.Z);
            if (dir.Length < 1e-9) dir = new Vector3D(0, 1, 0);
            bot.Spawn(p, dir.Normalized());

            // FIX INPUT: место занято гостем — вернуть управление после респауна.
            // BotSnake.Spawn сбрасывает NetControlled в false «до первого ввода»,
            // но гость жив и просто ничего не нажимал: иначе бот падает под ИИ
            int seat = bot.Id + 1;
            bot.NetControlled = _guestKeys.ContainsKey(seat);
            bot.NetTurn = 0;
            bot.NetFireWanted = false;
            bot.NetYawRate = 0;
            bot.NetPitchRate = 0;
        }

        private void UpdateBots(double dt)
        {
            foreach (var bot in _bots)
            {
                if (!bot.IsAlive)
                {
                    bot.RespawnTimer -= dt;
                    if (bot.RespawnTimer <= 0) RespawnBot(bot);
                    continue;
                }
                bot.Tick(this);
            }
        }

        // Смерть бота: из тика или из снаряда — путь один, чтобы не рассинхронить
        public void KillBot(BotSnake bot, string reason)
        {
            if (!bot.IsAlive) return;
            bot.IsAlive = false;
            bot.RespawnTimer = GameConfig.Bot.RespawnDelay;
            bot.HideInProxy();
            BotDied?.Invoke(bot, reason);
        }

        // Бот съел кристалл: убираем его так же, как это делает игрок
        public void OnBotAteCrystal(BotSnake bot, int index)
        {
            if (index < 0 || index >= _crystals.Count) return;
            _proxy.RemoveCrystalAt(index);
            _crystals.RemoveAt(index);
            EnsureCrystals();

            bot.Score += 10;

            // Супер-кристаллы: боты тоже кормят минуту гигантов
            if (!_superActive)
            {
                _eatenSinceSuper++;
                if (_eatenSinceSuper >= SuperTriggerCount)
                    TrySpawnSuperCrystals();
            }

            // Единый счётчик суперов — общий со счётчиком игрока
            _crystalsSinceWeapon++;
            TrySpawnSuper();
        }

        // Миссия: бот съел кристалл — на поле появляется РОВНО ОДИН новый.
        // Внимание: EnsureCrystals() доливает поле до _crystalCount — в миссии
        // каждый съеденный ботом кристалл откатывал бы прогресс игрока обратно
        // к стартовой сотне, и миссию было бы не пройти. Поэтому цель занижается
        // на один вызов: поле сохраняет текущий размер, обмен строго 1:1
        public void OnBotAteCrystalInMission(int index)
        {
            if (index < 0 || index >= _crystals.Count) return;
            _proxy.RemoveCrystalAt(index);
            _crystals.RemoveAt(index);

            // Временная цель: текущее поле + один кристалл. _crystalCount в
            // миссии дальше нигде не читается (StartMission перезапишет его
            // перед следующим уровнем), так что занижение безопасно
            _crystalCount = _crystals.Count + 1;
            EnsureCrystals();
        }

        public void OnBotAteSuperCrystal(int index, BotSnake bot)
        {
            if (index < 0 || index >= _superCrystals.Count) return;
            _proxy.RemoveSuperCrystalAt(index);
            _superCrystals.RemoveAt(index);
            bot.Score += 50;    
            if (_mode == GameMode.FreeHunt)
                EnsureCrystals();
        }

        public void OnBotTookShield(BotSnake bot, int index)
        {
            if (index < 0 || index >= _shields.Count) return;
            _proxy.RemoveShield();
            _shields.RemoveAt(index);
            _shieldOnField = false;
            _shieldCount--;
            KickSuperGuarantee();

            bot.ShieldActive = true;
            _proxy.SetBotShipShield(bot.Id, true, GameConfig.Shield.ShipHaloRadius);
            bot.ShieldTimer = GameConfig.Shield.ProtectionTime;
            ShieldTaken?.Invoke();
        }

        public void OnBotTookBoost(BotSnake bot, int index)
        {
            if (index < 0 || index >= _boosts.Count) return;
            _proxy.RemoveBoost();
            _boosts.RemoveAt(index);
            _boostOnField = false;
            _boostCount--;
            KickSuperGuarantee();

            bot.BoostActive = true;
            _proxy.SetBotShipBoost(bot.Id, true, GameConfig.Boost.ShipHaloRadius);
            bot.BoostTimer = GameConfig.Boost.BoostTime;
            BoostTaken?.Invoke();
        }

        // Мина под ботом: щит гасит, иначе — смерть через единый путь
        public void OnBotHitMine(BotSnake bot, int index)
        {
            if (index < 0 || index >= _mines.Count) return;

            if (bot.ShieldActive)
            {
                _proxy.RemoveMineAt(index);
                _mines.RemoveAt(index);
                EnsureMines();
                return;
            }
            KillBot(bot, "мина");
        }

        // ═══════════════════════════════════════════════════════════════════
        // БЛОК 10.5 ОРУЖИЕ: выстрел и полёт снарядов
        // ═══════════════════════════════════════════════════════════════════
        // Выстрел: View ловит клавишу и зовёт Fire(). Дуло считает прокси
        // (кадр корабля × подгонка пушки × офсет — GetMuzzleWorld), стволы
        // чередуются L/R. Направление — из дула в точку прицела: снаряд
        // «прилетает в прицел», который двигает HudOverlay.
        public bool Fire()
        {
            if (!IsRunning || IsGameOver || IsPaused) return false;
            if (_segments.Count == 0) return false;
            if (_ammo <= 0) { ShotBlocked?.Invoke(); return false; }
            if (_fireCooldown > 0) return false;

            Point3D head = _segments[0];
            int gunCount = GameConfig.Weapon.GunIds.Length;
            int gun = GameConfig.Weapon.GunIds[_lastGunIndex % gunCount];
            _lastGunIndex++;

            double wx = 0, wy = 0, wz = 0;
            bool ok = _proxy.GetMuzzleWorld(
                gun, head.X, head.Y, head.Z,
                _forward.X, _forward.Y, _forward.Z,
                _up.X, _up.Y, _up.Z,
                ref wx, ref wy, ref wz);
            if (!ok) return false;   // ствол без офсета — конфиг не заполнен

            Vector3D toAim = new Vector3D(_aimPoint.X - wx, _aimPoint.Y - wy, _aimPoint.Z - wz);
            Vector3D dir = toAim.Length > 1e-9 ? toAim.Normalized() : _forward;

            _projectiles.Add(new Projectile
            {
                Pos = new Point3D(wx, wy, wz),
                Dir = dir,
                Life = GameConfig.Weapon.ProjectileLife,
                Owner = -1
            });
            _proxy.AddProjectileAt(_projectiles.Count - 1,
                wx, wy, wz, dir.X, dir.Y, dir.Z, GameConfig.Weapon.ProjectileSize);

            // FIX ATTACK: репорт выстрела — дуло уже посчитано в (wx,wy,wz)
            NetSnapshot.ReportAttack(0, dir, new Point3D(wx, wy, wz));

            _ammo--;
            _fireCooldown = GameConfig.Weapon.FireCooldown;
            ShotFired?.Invoke();
            return true;
        }

        // Полёт снарядов — КАЖДЫЙ КАДР, а не на логическом тике: скорость высока,
        // 20 Гц дали бы рваный след и «проскакивание» мимо мины. Коллизия — по
        // фактическому положению, тот же допуск «почти коснулся», что у головы.
        private void TickProjectiles(double dt)
        {
            if (_hitInvuln > 0) _hitInvuln -= dt;

            if (_projectiles.Count == 0) return;

            double speed = GameConfig.Weapon.ProjectileSpeed;
            double half = _arenaSize / 2.0;
           
            for (int i = _projectiles.Count - 1; i >= 0; i--)
            {
                Projectile pr = _projectiles[i];
                pr.Pos += pr.Dir * (speed * dt);
                pr.Life -= dt;

                // Стена и конец жизни: снаряд умирает и ОБЯЗАН быть удалён.
                // Раньше удаление сидело внутри if (!dead) — снаряды на стене
                // замирали навсегда и копились в списке
                bool dead = pr.Life <= 0 ||
                            Math.Abs(pr.Pos.X) > half ||
                            Math.Abs(pr.Pos.Y) > half ||
                            Math.Abs(pr.Pos.Z) > half;

                // Мины сбивают ВСЕ снаряды — и игрока, и ботов
                if (!dead)
                {
                    for (int m = _mines.Count - 1; m >= 0; m--)
                    {
                        if (Distance(pr.Pos, _mines[m]) <= GameConfig.Weapon.ProjectileRadius + _foodRadius + 0.8)
                        {
                            _proxy.RemoveMineAt(m);
                            _mines.RemoveAt(m);
                            EnsureMines();
                            MineDestroyed?.Invoke();
                            dead = true;
                            break;
                        }
                    }
                }

                // Чужие цели зависят от владельца снаряда
                if (!dead)
                {
                    if (pr.Owner == -1)
                    {
                        // Снаряд игрока: боты, только уязвимая зона (первые 5 сегментов)
                        foreach (var bot in _bots)
                        {
                            if (!bot.IsAlive) continue;
                            if (HitBotSegment(bot, pr.Pos) < 0) continue;

                            if (bot.ShieldActive)
                            {
                                // Щит бота поглотил снаряд — урона нет
                                dead = true;
                                break;
                            }

                            // Урон, а не мгновенная смерть: три попадания
                            bot.Health -= 1;
                            if (bot.Health <= 0)
                            {
                                KillBot(bot, "сбит снарядом");
                                Score += GameConfig.Bot.KillScore;
                                ScoreChanged?.Invoke(this, Score);
                                BotDestroyed?.Invoke(bot);
                            }
                            dead = true;
                            break;
                        }
                    }
                    else
                    {
                        // Снаряд бота: игрок
                        if (HitPlayerSegment(pr.Pos) >= 0)
                        {
                            System.Diagnostics.Trace.WriteLine("[Proj] снаряд бота достиг игрока");
                            if (_protectionActive)
                            {
                                // Щит поглотил: снаряд тратится впустую, урона нет
                                HitBlocked?.Invoke();
                            }
                            else if (_hitInvuln > 0)
                            {
                                // Окно неуязвимости: снаряд «прошёл мимо», но поглощён
                                // — иначе одно попадание засчиталось бы дважды за кадры
                            }
                            else
                            {
                                _health--;
                                _hitInvuln = GameConfig.Health.InvulnTime;
                                PlayerHit?.Invoke();
                                HealthChanged?.Invoke(_health);

                                if (_health <= 0)
                                {
                                    TriggerGameOver("снаряд: hp=0");
                                }
                            }
                            dead = true;   // снаряд в любом случае потрачен
                        }
                        else
                        {
                            // ...и другие боты: дружественного огня нет,
                            // но подстрелить соперника можно
                            foreach (var bot in _bots)
                            {
                                if (!bot.IsAlive || bot.Id == pr.Owner) continue;
                                if (HitBotSegment(bot, pr.Pos) < 0) continue;

                                if (bot.ShieldActive)
                                {
                                    dead = true;
                                    break;
                                }

                                bot.Health -= 1;
                                if (bot.Health <= 0)
                                    KillBot(bot, "сбит снарядом бота");
                                dead = true;
                                break;
                            }
                        }
                    }
                }

                if (dead)
                {
                    _proxy.RemoveProjectileAt(i);
                    _projectiles.RemoveAt(i);
                }
                else
                {
                    _proxy.MoveProjectile(i, pr.Pos.X, pr.Pos.Y, pr.Pos.Z);
                }
                
            }
        }

        // Выстрел бота: дуло считаем в C# — точка впереди головы по курсу.
        public void SpawnBotProjectile(BotSnake bot, Vector3D dir)
        {
            dir = dir.Normalized();
            Point3D head = bot.Segments[0];

            // up для кадра бота: любой перпендикуляр к курсу — того требует
            // TrsfFromFrame, бот вертикаль (0,0,1) не хранит
            Vector3D helper = Math.Abs(bot.Forward.Y) < 0.9 ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0);
            Vector3D up = (helper - bot.Forward * Vector3D.DotProduct(bot.Forward, helper)).Normalized();

            // Дуло: ствол №1 корабля бота. Если офсет не заполнен — fallback.
            int gunId = GameConfig.Bot.ShipModelIdBase + bot.Id * GameConfig.Bot.ShipIdStride
                      + GameConfig.Ship.Variants[0].Paths.Length;
            double wx = 0, wy = 0, wz = 0;
            bool ok = _proxy.GetMuzzleWorld(gunId,
                head.X, head.Y, head.Z,
                bot.Forward.X, bot.Forward.Y, bot.Forward.Z,
                up.X, up.Y, up.Z,
                ref wx, ref wy, ref wz);

            Point3D muzzle = ok
                ? new Point3D(wx, wy, wz)
                : head + bot.Forward * GameConfig.Bot.MuzzleAhead;

            _projectiles.Add(new Projectile
            {
                Pos = muzzle,
                Dir = dir,
                Life = GameConfig.Weapon.ProjectileLife,
                Owner = bot.Id
            });
            _proxy.AddProjectileAt(_projectiles.Count - 1,
                muzzle.X, muzzle.Y, muzzle.Z, dir.X, dir.Y, dir.Z, GameConfig.Weapon.ProjectileSize);

            // FIX ATTACK: репорт выстрела бота
            NetSnapshot.ReportAttack(0, dir, muzzle);

            ShotFired?.Invoke();
        }

        // Бот подобрал пикап оружия. Счётчик _crystalsSinceWeapon у игрока
        // уже обнулён при спавне пикапа — трогать не нужно.
        public void OnBotTookWeapon(BotSnake bot, int pickupIndex)
        {
            if (pickupIndex < 0 || pickupIndex >= _weaponPickups.Count) return;
            _proxy.RemoveWeapon();
            _weaponPickups.RemoveAt(pickupIndex);
            _weaponOnField = false;
            bot.Ammo += GameConfig.Bot.AmmoPerPickup;
            WeaponTaken?.Invoke();   // звук подбора — общий
        }

        // Попадание по боту: индекс по всему телу. Зона решает,
        // что с ним делать — protected damage или bite
        private int HitBotSegment(BotSnake bot, Point3D p)
        {
            for (int i = 0; i < bot.Segments.Count; i++)
                if (Distance(p, bot.Segments[i]) <=
                    GameConfig.Weapon.ProjectileRadius + _segmentRadius + 0.8)
                    return i;
            return -1;
        }

        private int HitPlayerSegment(Point3D p)
        {
            for (int i = 0; i < _segments.Count; i++)
                if (Distance(p, _segments[i]) <=
                    GameConfig.Weapon.ProjectileRadius + _segmentRadius + 0.8)
                    return i;
            return -1;
        }

        // ═══════════════════════════════════════════════════════════════════
        // БЛОК 11. ФИНАЛ ПАРТИИ И УТИЛИТЫ
        // ═══════════════════════════════════════════════════════════════════
        private void TriggerVictory()
        {
            IsRunning = false;
            Victory?.Invoke(this, EventArgs.Empty);
            ShowVictoryBanner();
        }
        private void ShowVictoryBanner()
        {
            // Показать баннер победы
            // Здесь можно добавить логику показа баннера
        }

        private void TriggerGameOver(string reason = "?")
        {
            System.Diagnostics.Trace.WriteLine(
            $"[GameOver] причина: {reason} hp={_health} score={Score}");
            IsGameOver = true;
            IsRunning = false;
            _portalActive = false;
            _portalPts.Clear();
            _proxy.ClosePortal();    // кольца с экрана — прогресс уровня не переживает
            _pendingMineSpawns = 0;
            GameOver?.Invoke(this, EventArgs.Empty);
            System.Diagnostics.Trace.WriteLine(new System.Diagnostics.StackTrace(true).ToString());
        }        

        public double Distance(Point3D a, Point3D b)
        {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            double dz = a.Z - b.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        // ═══════════════════════════════════════════════════════════════════
        // БЛОК 12. МАТЕМАТИКА ПОВОРОТОВ (Родригес)
        // ═══════════════════════════════════════════════════════════════════

        // Поворот рысканья (вокруг up): лево/право
        private void RotateYaw(double sign)
        {
            _forward = Rotate90(_forward, _up, sign).Normalized();
        }

        // Поворот тангажа (вокруг right): вверх/вниз
        private void RotatePitch(double sign)
        {
            Vector3D right = Vector3D.CrossProduct(_forward, _up).Normalized();
            _forward = Rotate90(_forward, right, sign).Normalized();
            _up = Vector3D.CrossProduct(right, _forward).Normalized();
        }

        // Вращение на ±90° по формуле Родригеса (cos=0, sin=±1)
        private static Vector3D Rotate90(Vector3D v, Vector3D axis, double sign)
        {
            Vector3D cross = Vector3D.CrossProduct(axis, v);
            double dot = Vector3D.DotProduct(axis, v);
            return (cross * sign + axis * dot).Normalized();
        }

        //Плавный поворот
        private void RotateYawContinuos(double angleRad)
        {
            _forward = RotateVector(_forward, _up, angleRad).Normalized();
        }

        private void RotatePitchContinuos(double angleRad)
        {
            var right = Vector3D.CrossProduct(_forward, _up).Normalized();
            _forward = RotateVector(_forward, right, angleRad).Normalized();
            _up = Vector3D.CrossProduct(right, _forward).Normalized();
        }

        //Это векторная форма поворота: v·cosθ + (axis×v)·sinθ + axis(axis·v)(1−cosθ)
        //после раскрытия скобок.В коде просто разделено на «параллельную» и
        //«перпендикулярную» части.
        //Повороты: рысканье(yaw) — вокруг _up(влево/вправо), тангаж(pitch) —
        //вокруг right = forward × up(вверх/вниз). После pitch пересчитывается
        //_up, чтобы он не «отрывался» от курса.
        //Для быстрых дискретных поворотов есть отдельный трюк — Rotate90
        private static Vector3D RotateVector(Vector3D v, Vector3D axis, double theta)
        {
            axis = axis.Normalized();

            double cosT = Math.Cos(theta);
            double sinT = Math.Sin(theta);

            var parallel = axis * Vector3D.DotProduct(axis, v);
            var perpendicular = v - parallel;
            var rotatedPerp = perpendicular * cosT + Vector3D.CrossProduct(axis, perpendicular) * sinT;

            return parallel + rotatedPerp;
        }

        // ═══════════════════════════════════════════════════════════════════
        // БЛОК 13. Хелперы по хвосту
        // ═══════════════════════════════════════════════════════════════════
        // Индекс первого сегмента тела в радиусе касания (или -1)
        public int FindContactIndex(IReadOnlyList<Point3D> body, Point3D p, double r)
        {
            for (int i = 0; i < body.Count; i++)
                if (Distance(p, body[i]) < r) return i;
            return -1;
        }

        // Укус возможен только в последние BiteZoneLength сегментов,
        // не задевая защищённые первые, и только если кусать есть что
        public static bool IsBiteIndex(int count, int hit)
        {
            if (count <= GameConfig.Bot.MinKeepSegments) return false;
            if (hit < GameConfig.Bot.ProtectedSegments) return false;
            return hit >= count - GameConfig.Bot.BiteZoneLength;
        }

        // Откусить игроку хвост с hitIndex до конца. Возвращает число отрезанных.
        // Вызывается только из ProcessDeferredBites — там уже проверено,
        // что hitIndex попадает в bite-зону
        private int CutPlayerTail(int hitIndex)
        {
            int cut = _segments.Count - hitIndex;
            for (int i = hitIndex; i < _segments.Count; i++)
                _proxy.RemoveSegment(i);
            _segments.RemoveRange(hitIndex, cut);
            TrimSnapshot(_prevPositions, hitIndex);
            TrimSnapshot(_nextPositions, hitIndex);
            return cut;
        }

        private static void TrimSnapshot(List<Point3D> snap, int from)
        {
            if (snap.Count > from) snap.RemoveRange(from, snap.Count - from);
        }

        // Расстояние от точки до оси коридора лабиринта (MaxValue, если закрыт)
        public double LabAxisDistance(Point3D p)
        {
            if (!_labOpen) return double.MaxValue;
            Vector3D rel = new Vector3D(p.X - _labEntry.X, p.Y - _labEntry.Y, p.Z - _labEntry.Z);
            double t = Vector3D.DotProduct(rel, _labAxis);
            double span = GameConfig.Labyrinth.Spacing * GameConfig.Labyrinth.RingCount;
            if (t < 0) t = 0;
            if (t > span) t = span;
            Vector3D on = new Vector3D(_labEntry.X + _labAxis.X * t,
                                       _labEntry.Y + _labAxis.Y * t,
                                       _labEntry.Z + _labAxis.Z * t);
            double dx = p.X - on.X, dy = p.Y - on.Y, dz = p.Z - on.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        // ═══════════════════════════════════════════════════════════════════
        // БЛОК 14.1 ДИАГНОСТИКА БОТОВ
        // ═══════════════════════════════════════════════════════════════════
        // Переключение слоя ботов: 0 — сегменты, 1 — корабли, 2 — ореолы.
        // Прокси сам знает, какие id к какому слою относятся.
        public void ToggleBotLayer(int layer)
        {
            switch (layer)
            {
                case 0: _botsSegmentsOn = !_botsSegmentsOn; break;
                case 1: _botsShipsOn = !_botsShipsOn; break;
                case 2: _botsHalosOn = !_botsHalosOn; break;
            }

            _proxy.ShowBotLayer(0, _botsSegmentsOn);
            _proxy.ShowBotLayer(1, _botsShipsOn);
            _proxy.ShowBotLayer(2, _botsHalosOn);

            System.Diagnostics.Trace.WriteLine(
                $"[Слои] сегменты: {(_botsSegmentsOn ? "видимы" : "СКРЫТЫ")} | " +
                $"корабли: {(_botsShipsOn ? "видимы" : "СКРЫТЫ")} | " +
                $"ореолы: {(_botsHalosOn ? "видимы" : "СКРЫТЫ")}");
        }

        private bool _necksHidden = false;

        // Тест: спрятать/показать только шейные сегменты ботов (клавиша 6)
        public void ToggleBotNecks()
        {
            _necksHidden = !_necksHidden;
            if (_necksHidden) _proxy.HideBotNecks();
            else _proxy.ShowBotNecks();
        }

        // Тест: голый форс-апдейт вьюера (клавиша 5)
        public void UpdateViewerOnly()
        {
            _proxy.UpdateViewerOnly();
        }

        // Диагностика: дамп атрибутов сегментов ботов (клавиша 4)
        public void DumpSegmentAspects()
        {
            // ← тот же вызов прокси, что в ToggleBotNecks/UpdateViewerOnly
            _proxy.DumpSegmentAspects();
        }

        public void ClearSegmentOffsets()
        {
            // ← тот же вызов прокси, что в DumpSegmentAspects
            _proxy.ClearSegmentOffsets();
        }

        // Тумблер: скрытие хвостов ботов у кабины (клавиша 8)
        public void ToggleBotTailHide()
        {
            _proxy.ToggleBotTailHide();   // ← имя поля/свойства прокси подставь фактическое:
                                          //   то же, что внутри ToggleBotNecks
        }
        // Диагностика: что стоит под курсором (клавиша 9)
        public void PickHole(int x, int y)
        {
            _proxy.PickHole(x, y);   // имя поля прокси — как в ToggleBotTailHide
        }
    }
}

// ═══════════════════════════════════════════════════════════════════
// БЛОК 14. ПОДВАЛ: заметки по подсветке
// ═══════════════════════════════════════════════════════════════════
//ДЛЯ ПОДСВЕТКИ
//Диагностика коллизии. Причина запаздывания — рассинхрон двух систем координат
//одной и той же арены: стены и сетка построены в координатах ±arenaSize/2,
//а аналитическая проверка границы сравнивала с ±arenaSize.
//Полупрозрачность стен (0.75) визуально маскировала пролет сквозь них,
//поэтому баг выглядел как «задержка», а не «двойная толщина мира».
//Урок: любая аналитическая граница должна вычисляться из того же источника,
//что и геометрия (half = size/2 — единая формула).

//Подсветка. Конвейер за один тик: голова → для каждой плоскости дистанция
//d = half − |coord| → отсечение плоскостей дальше зоны
//предупреждения → луч-пересечение курса с плоскостью (t = d/|f|) → круг радиуса
//max(0.75·cell, R − d) вокруг точки удара → множество ячеек → diff
//с прошлым тиком → точечные SetHighlightCell. Прокси создаёт грань ячейки
//ровно один раз за всю жизнь приложения (кэш в std::map),
//дальше — только включение/выключение видимости. Сдвиг +0.02 от
//плоскости убирает z-fighting с линиями сетки.

//Ключевой компромисс, который стоит зафиксировать: подсветка меняется на
//логических тиках (20 Гц) — на глаз этого достаточно, а diff экономит и OCCT,
//и мусор GC. Если захотите плавного «разгорания» ячеек — это расширение:
//прокси должен принимать уровень (0..1) и менять прозрачность через
//SetTransparency, а diff — включать градиент по значению. Могу расписать
//вторым уровнем сложности, если для пособия нужен вариант «со звёздочкой».
