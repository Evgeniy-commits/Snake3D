using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Snake3D
{
    // Единственный источник констант геометрии игры.
    // значение, используемое больше чем в одном файле,
    // живёт здесь. Локальные копии значений запрещены — только ссылка.
    public static class GameConfig
    {
        public const double DefaultArenaSize = 120.0;
        public const double DefaultGridStep = 5.0;
        public const double SegmentRadius = 0.5;
        public const double FoodRadius = 0.8;
        public const double BaseLogicInterval = 0.05;
        public const int    DefaultCrystalCount = 3;
        public const int    MaxCrystalCount = 1000;
        public const int    DefaultMineCount = 10;
        public const int    MaxMineCount = 1000;
        //public const double BaseCellsPerSecond = 12.5;
        public const double StepLength = 1.0;
        public const double BaseStepsPerSecond = 15.0;
        public const int    MinesPerCristal = 3;
        public const double SuperCrystalRadius = 1.2;
        public const double HullRadius = 1.0;

        public static class Ship
        {
            public const int HullId = 5, CockpitId = 6, EngineId = 7;

            public class Variant
            {
                public string Name = "";
                public string[] Paths = Array.Empty<string>();
                public double Scale = 1.0;
                public double[][] Fit = Array.Empty<double[]>();      // dx,dy,dz, yaw,pitch,roll
                public double[][] Color = Array.Empty<double[]>();    // r,g,b на часть
                public string[] Material = Array.Empty<string>();

                // Пушки: та же схема, что у корпуса — «часть корабля».
                // Одна или две — решает длина GunPaths (1 или 2).
                // Пушки грузятся ПОСЛЕ CenterShipAssembly: центрируется только
                // корпус (HullId..HullId+Paths.Length-1), пушки не попадают
                // в общий bbox сборки.
                public string[] GunPaths = Array.Empty<string>();
                public double GunScale = 1.0;
                public double[][] GunFit = Array.Empty<double[]>();       // dx,dy,dz, yaw,pitch,roll — в системе КОРАБЛЯ
                public double[][] GunColor = Array.Empty<double[]>();     // r,g,b на ствол
                public string[] GunMaterial = Array.Empty<string>();
                public double[][] MuzzleOffset = Array.Empty<double[]>(); // dx,dy,dz — в системе ПУШКИ (точка вылета)
            }

            public static readonly Variant[] Variants =
            {
                new Variant
                {
                    Name = "Шаттл Mодель-0",
                    Paths = new[]
                    {
                        @"models\Shuttle_0\Shuttle_0.stp",
                        @"models\Shuttle_0\Cockpit_0.stp",
                        @"models\Shuttle_0\Engine_0.stp",
                    },
                    Scale = 0.65,
                    Fit = new[]
                    {
                        new double[] { 0, 0, 0, 0, 0, -90 },
                        new double[] { 0, 0, 0, 0, 0, -90 },
                        new double[] { 0, -1.08, 0, 0, 0, -270 },
                    },
                    Color = new[]
                    {
                        new double[] { 0.08, 0.09, 0.11 },
                        new double[] { 0.03, 0.03, 0.04 },
                        new double[] { 1.00, 0.20, 0.15 },
                    },
                    Material = new[] { "STEEL", "SHINY_PLASTIC", "SHINY_PLASTIC" },

                    // Одна пушка под фюзеляжем — пример варианта «один ствол».
                    // Длина всех Gun* массивов должна совпадать с GunPaths (здесь = 1).
                    GunPaths = new[]
                    {
                        @"models\Shuttle_0\Gun_0.stp",
                    },
                    GunScale = 0.65,
                    GunFit = new[]
                    {
                        new double[] { 0, 0, -0.075, 0, 0, -90 },
                    },
                    GunColor = new[]
                    {
                        new double[] { 0.55, 0.55, 0.58 },
                    },
                    GunMaterial = new[] { "CHROME" },
                    MuzzleOffset = new[]
                    {
                        new double[] { 0, 1.00, 0 },
                    },
                },
                
                new Variant
                {
                    Name = "Шаттл Mодель-1",
                    Paths = new[]
                    {
                        @"models\Shuttle_1\Shuttle_1.stp",
                        @"models\Shuttle_1\Cockpit_1.stp",
                        @"models\Shuttle_1\Engine_1.stp",
                    },
                    // У второго набора свои габариты
                    Scale = 0.65,
                    Fit = new[]
                    {
                        new double[] { 0, 0.5, 0, 0, 90, 0 },
                        new double[] { 0, 0.5, 0.005, 0, 90, 0 },      // свои офсеты — подгонка визуально
                        new double[] { 0, 0.5, 0, 0, 90, 0 },
                    },
                    Color = new[]
                    {
                        new double[] { 0.12, 0.14, 0.20 },
                        new double[] { 0.10, 0.60, 0.85 },
                        new double[] { 0.95, 0.75, 0.10 },
                    },
                    Material = new[] { "STEEL", "CHROME", "SHINY_PLASTIC" },

                    // Две пушки по бортам. Подгонка и дуло — стартовые
                    // значения «на глаз», точная подгонка — в космопорте
                    // (SetPartPlacement/SetMuzzleOffset читают эти же массивы).
                    GunPaths = new[]
                    {
                        @"models\Shuttle_1\Gun_0.stp",
                        @"models\Shuttle_1\Gun_1.stp",
                    },
                    GunScale = 0.65,
                    GunFit = new[]
                    {
                        new double[] { -0.65, 0.25, -0.075, 0, 90, 0 },   // левая
                        new double[] { 0.65, 0.25, -0.075, 0, 90, 0 },   // правая
                    },
                    GunColor = new[]
                    {
                        new double[] { 0.35, 0.38, 0.42 },
                        new double[] { 0.35, 0.38, 0.42 },
                    },
                    GunMaterial = new[] { "STEEL", "STEEL" },
                    MuzzleOffset = new[]
                    {
                        new double[] { -0.025, 0.0, -0.95 },   // кончик ствола: вперёд по локальной Y пушки
                        new double[] { 0.025, 0.0, -0.95 },
                    },
                },
            };

            // Выбранный корабль: индекс в Variants. Меню/кастомайзер пишет сюда,
            // весь остальной код читает только через Cur.
            public static int Selected = 0;
            public static Variant Cur => Variants[Selected];

            // Цвет хвоста — общий для всех кораблей, как и было
            public static double[] TailColor = { 0.45, 0.95, 0.45 };
        }

        // Оружие: пикап, магазин, снаряды, дула.
        // Цикл пикапа повторяет щит и буст; снаряды — плазменные заряды,
        // процедурный «болт» в прокси (STEP-модель необязательна).
        public static class Weapon
        {
            // id моделей в _models прокси: 11/12 — стволы, 13 — снаряд, 14 — пикап
            public const int GunIdBase = 11;
            public const int ProjectileModelId = 13;
            public const int WeaponModelId = 14;
            public const int PickupModelId = 15;

            public const int    TriggerCount = 25;             // кристаллов до появления пикапа
            public const double LifeTime = 30.0;            // пикап живёт на поле, сек
            public const int    ShotsPerPickup = 10;            // снарядов за один пикап
            public const double FireCooldown = 0.25;        // пауза между выстрелами, сек
            public const double ProjectileSpeed = 60.0;     
            public const double ProjectileLife = 3.0;       // секунд полёта
            public const double ProjectileSize = 0.5;
            public const double ProjectileRadius = 1.0;     // радиус коллизии снаряда
            public const double FallbackRadius = 1.0;       // радиус fallback-сферы и ореола пикапа
            public const double AimDistance = 30.0;         // дефолтная точка прицела впереди по курсу
            public const double ProjectileVisualScale = 0.5;

            // Стволы текущего корабля: один или два — решает вариант.
            // Property, а не const: число стволов известно только через Cur.
            public static int[] GunIds
            {
                get
                {
                    int n = Ship.Cur.GunPaths.Length;
                    var ids = new int[n];
                    for (int i = 0; i < n; i++) ids[i] = GunIdBase + i;
                    return ids;
                }
            }

            // Цвет снаряда — пишет кастомайзер (как TailColor у хвоста)
            public static double[] ProjectileColor = { 1.00, 0.72, 0.20 };

            // Модели необязательны: без файла прокси строит процедурный
            // болт (ядро + след) и fallback-сферу пикапа
            public const string ProjectileModelPath = @"models\Projectile.stp";
            public const string WeaponModelPath = @"models\WeaponPickup.stp";
        }

        public static class Shield
        {
            public const int    ModelId = 9;                       // id модели щита в _models прокси
            public const string Path = @"models\Shield.stp";
            public const double Size = 2.0;                     // габарит модели щита в единицах арены
            public const double FallbackRadius = 1.2;           // радиус для fallback-сферы и ореола
            //public const int    TriggerCount = 20;                 // съеденных кристаллов до появления щита
            public const double LifeTime = 60.0;                // сколько щит ждёт на арене, сек
            public const double ProtectionTime = 30.0;          // защита от мин после подбора, сек
            public const double ShipHaloRadius = 2.5;           // радиус ореола вокруг корабля
        }

        public static class Boost
        {
            public const int    ModelId = 10;                      // id модели ускорения в _models прокси
            public const string Path = @"models\Boost.stp";
            public const double Size = 2.0;                     // габарит модели ускорения в единицах арены
            public const double FallbackRadius = 1.4;           // радиус для fallback-сферы и ореола
            //public const int    TriggerCount = 15;                 // съеденных кристаллов до появления ускорения
            public const double LifeTime = 60.0;                // сколько ускорение ждёт на арене, сек
            public const double BoostTime = 30.0;               // ускорение после подбора, сек
            public const double SpeedMultiplier = 1.5;          // множитель скорости
            public const double ShipHaloRadius = 2.5;           // радиус ореола вокруг корабля
        }

        public static class Labyrinth
        {
            public const bool UseLabyrinth = true;   // false → откат на сферу
            public const int RingCount = 10;         // число колец в коридоре
            public const double RingOuterR = 4.0;     // внешний радиус тора
            public const double RingInnerR = 3.4;     // радиус прохода (труба тора)
            public const double Spacing = 9.0;        // шаг между кольцами по оси
            public const double PassCooldown = 45.0;  // сек до следующего refill
            public const double PlayerStartHealth = 5.0;
            public const double BotStartHealth = 3.0;
            public const int SpawnAmmo = 20;       // как при старте игры
            public const double BendRad = 0.30;   // макс. изгиб на сегмент, ~17°
        }

        // Боты 
        // Тело бота повторяет игрока: тот же шаг (StepLength), тот же тик,
        // тот же темп поворота. Отличается только «мозг».
        public static class Bot
        {
            public static int Count = 3;
            public const int BaseLength = 5;
            public const int MaxLength = 300;
            public const int LookaheadSteps = 5;
            public const double TurnDegPerSecond = 135.0;
            public const double RespawnDelay = 3.0;
            public const double MinSpawnDistance = 15.0;
            public const int KillScore = 100;
            public const double MaxHealth = 5.0;

            // Радиус зоны отчуждения вокруг корабля игрока. Лог показал подлёты
            // на 3-4 юнита — хвосты ботов перекрывали кабину. Стартово 12,
            // подстрой: подлёты вернулись — увеличь, боты «трусливы» — уменьши
            public const double AvoidRadius = 2.0;

            // Хитбокс для снарядов: уязвимы только первые N сегментов
            // (голова + 4). Хвост — «броня». Правило
            // симметричное: действует и на игрока.
            public const int VulnerableSegments = 5;

            // Оружие ботов
            public const int AmmoPerPickup = 10;      // снарядов за подобранный пикап
            public const double FireCooldown = 1.0;   // пауза между выстрелами (у игрока 0.25)
            public const double FireRange = 45.0;     // с какой дистанции бот открывает огонь
            public const double AimConeDot = 0.90;    // конус ~25°: стреляет только примерно по курсу
            public const double AimError = 2.0;       // разброс прицеливания, единиц арены
            public const double MuzzleAhead = 1.2;    // точка вылета снаряда впереди головы

            public const int ProtectedSegments = 10;     // у головы: касание = смерть касающемуся
            public const int BiteZoneLength = 10;        // у хвоста: зона укуса
            public const int MinKeepSegments = 5;       // жертва не укорачивается ниже этого
            public const int BiteScorePerSegment = 10;   // очков за сегмент, как за кристалл

            // Корабль ботов: всегда Shuttle_0 (Variants[0]), под своими id.
            // 60..63 — бот 0, 70..73 — бот 1 и т.д. (3 части + 1 пушка)
            public const int ShipModelIdBase = 60;
            public const int ShipIdStride = 10;

            public const int SegmentIdBase = 10000;
            public const int IdStride = 512;

            public static readonly string[] Names =
            {
                "Viper", "Raptor", "Cobra", "Falcon", "Wraith",
                "Specter", "Nomad", "Blaze", "Frost", "Rogue",
                "Havoc", "Krait", "Onyx", "Vortex", "Zenith"
            };

            // Палитра случайных цветов ботов (r,g,b в 0..1)
            public static readonly double[][] Colors =
            {
                new[] { 1.00, 0.30, 0.20 },  // красный
                new[] { 0.20, 0.55, 1.00 },  // синий
                new[] { 1.00, 0.80, 0.10 },  // жёлтый
                new[] { 0.30, 0.90, 0.60 },  // зелёный
                new[] { 0.85, 0.30, 0.90 },  // фиолетовый
                new[] { 1.00, 0.55, 0.10 },  // оранжевый
                new[] { 0.30, 0.85, 0.90 },  // бирюзовый
                new[] { 0.95, 0.45, 0.55 },  // розовый
                new[] { 0.65, 0.90, 0.20 },  // лайм
                new[] { 0.55, 0.45, 0.95 },  // индиго
                new[] { 0.95, 0.70, 0.75 },  // светло-розовый
                new[] { 0.40, 0.70, 0.40 },  // тёмно-зелёный
                new[] { 0.80, 0.80, 0.30 },  // олива
                new[] { 0.60, 0.40, 0.30 },  // коричневый
                new[] { 0.55, 0.55, 0.75 },  // серо-голубой
            };
        }
        
        // Здоровье игрока
        public static class Health
        {
            public const int MaxHits = 5;
            public const double InvulnTime = 0.5;
        }
        public static class SuperItems
        {
            public const int MaxShields = 6;
            public const int MaxBoosts = 6;
            public const int MaxLabyrinths = 6;
            public const double GuaranteeSeconds = 30.0;
        }

        // Миссии: линейная прогрессия. Level пишется SnakeGame при старте
        // миссии, боты и спавнеры читают отсюда. Static — намеренно:
        // единый источник, как и весь GameConfig
        public static class Mission
        {
            public static int Level = 1;                //куррент миссия, 1 - base
            public const int MaxLevel = 9;               //предел
            public const double MaxArenaSize = 400;     //потолок арены

            public static int CrystalsFor(int level)
            {
                if (level <= 1) return 100;
                if (level <= 2) return 200;
                if (level <= 3) return 300;
                return Math.Min(300 + (level - 3) * 50, MaxCrystalCount);                 
            }

            public static int MinesFor(int level)
            {
                if (level == 1) return 0;
                if (level == 2) return 50;
                return Math.Min(50 + (level - 2) * 50, MaxMineCount);
            }

            public static double ArenaFor(int level)
            {
                double s = DefaultArenaSize + 50 * (level - 1);
                return Math.Min(s, MaxArenaSize);
            }

            // Уровень угрозы ботов: 0 — безоружны и неагрессивны,
            // 1 — охотятся и кусают, но без оружия,
            // 2 — полный арсенал, как у игрока
            public static int BotThreat => Level <= 2 ? 0 : (Level == 3 ? 1 : 2);

            // Агрессия в миссиях 4+: множитель тяги охоты, дальности огня
            // и точности прицеливания. 4-я — 1.0, дальше +0.25 за миссию
            public static double BotAggression => Level <= 4
                ? 1.0 : Math.Min(1.0 + 0.25 * (Level - 4), 3.0);

            // С 5-й миссии боты охотятся именно за игроком — приоритет цели
            public static bool HuntPlayer => Level >= 5;
        }

        // Сложность. Живёт в GameOptions (выбор меню), применяется через
        // статический класс — единый источник для игры и ботов
        public enum GameDifficulty { Easy, Normal, Hard, Survival }

        public static class Difficulty
        {
            public static GameDifficulty Current = GameDifficulty.Normal;

            // Мины: множитель к MinesPerCristal и к потолку мин
            public static double MinesMul => Current switch
            {
                GameDifficulty.Easy => 0.5,
                GameDifficulty.Hard => 1.5,
                GameDifficulty.Survival => 2.0,
                _ => 1.0
            };

            // Агрессия ботов: поверх агрессии миссии
            public static double BotAggroMul => Current switch
            {
                GameDifficulty.Easy => 0.6,
                GameDifficulty.Hard => 1.4,
                GameDifficulty.Survival => 1.7,
                _ => 1.0
            };
        }

    }
}
