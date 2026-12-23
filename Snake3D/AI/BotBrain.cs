using System;
using System.Collections.Generic;
using static Snake3D.GameConfig;

namespace Snake3D
{
    // ═══════════════════════════════════════════════════════════════════
    // МОЗГ БОТА. Не знает про прокси и рендер — только геометрия.
    // Каждый тик: перебирает 15 направлений (5 рысканий × 3 тангажа),
    // для каждого просчитывает путь на N шагов вперёд и выбирает лучшее.
    // Приоритет: выживание → еда → держаться подальше от стен.
    // ═══════════════════════════════════════════════════════════════════
    public class BotBrain
    {
        private readonly Random _rand = new Random();
        private const double DegToRad = Math.PI / 180;
        private double _depotTimer;
        private double _depotRest;   // передышка после отказа от депо
        private int _huntLog;

        // FIX BRAIN-GRID: переиспользуемые буферы на бота — ноль аллокаций на тик
        private readonly List<Point3D> _obstacles = new(64);
        private readonly List<Point3D> _nearCrystals = new(4);
        private readonly List<Point3D> _nearMines = new(16);
        private readonly List<EnemyInfo> _enemies = new(32);
        private readonly List<VictimInfo> _victims = new(32);

        // FIX BRAIN-TUBE: буфер «трубки» кандидата — препятствия, до которых
        // путь может дотянуться зоной проверки. Переиспользуется, без аллокаций
        private readonly List<Point3D> _tube = new(64);

        public Vector3D Decide(BotSnake bot, SnakeGame game)
        {
            var swB = System.Diagnostics.Stopwatch.StartNew();   // FIX BRAIN-DIAG

            Point3D head = bot.Segments[0];
            Vector3D forward = bot.Forward;

            // Максимум, на сколько бот может довернуть за один тик.
            // Считается из тех же констант, что у игрока, поэтому бот
            // физически не маневреннее человека.
            double aggroTurn = game.Mode == GameMode.Mission ? GameConfig.Mission.BotAggression : 1.0;
            double maxTurn = GameConfig.Bot.TurnDegPerSecond * DegToRad * game.LogicInterval * aggroTurn;

            // Локальный базис: up — любой перпендикуляр к forward (выбираем
            // «не параллельную» ось), right — перпендикуляр к обоим.
            // Через них строим всех кандидатов на поворот.
            Vector3D helper = Math.Abs(forward.Y) < 0.9 ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0);
            Vector3D up = (helper - forward * Vector3D.DotProduct(forward, helper)).Normalized();
            Vector3D right = Vector3D.CrossProduct(forward, up).Normalized();

            // Препятствия — только в радиусе прогноза: сегменты дальше
            // lookahead шагов до кандидатов физически не дотянуться
            double obsScanR = bot.Step * (GameConfig.Bot.LookaheadSteps + 1);
            double obsScanR2 = obsScanR * obsScanR;

            // FIX BRAIN-GRID: чужие тела и мины — из сетки, построенной один
            // раз на тик. Своё тело — прямым перебором: правила сегментов 0–3
            // и «хвостовая треть не мешает» сохранены точно
            BuildGrids(game);
            QueryCells(_obCells, head, obsScanR, bot.Id, _obstacles);

            // Своё тело: только первые 2/3 — кончик хвоста на прогноз
            // не влияет, а перебирать длинную тушу на тик дорого
            int ownObs = bot.Segments.Count * 2 / 3;
            for (int i = 4; i < ownObs; i++)
                if (DistanceSq(head, bot.Segments[i]) < obsScanR2) _obstacles.Add(bot.Segments[i]);
            var obstacles = _obstacles;   // FIX BRAIN-GRID: дальше по коду без изменений

            IReadOnlyList<Point3D> crystals = game.Crystals;
            IReadOnlyList<Point3D> pickups = game.WeaponPickups;        // пикап оружия
            IReadOnlyList<Point3D> shieldPickups = game.Shields;
            IReadOnlyList<Point3D> boostPickups = game.Boosts;

            // Депо только при критическом здоровье: HP 2 — ещё боеспособен,
            // а щит на арене решает проблему дешевле прогулки к коридору
            bool wantDepot = game.LabOpen && bot.Health <= 1.0;
            if (_depotRest > 0) { _depotRest -= game.LogicInterval; wantDepot = false; }

            Point3D? depotTarget = null;
            if (wantDepot)
            {
                _depotTimer += game.LogicInterval;
                if (_depotTimer > 15.0)     // 15 секунд не зарядился — отпускаем охоту
                {
                    _depotTimer = 0;
                    _depotRest = 10.0;
                }
                else
                {
                    double wpR = bot.Step * 3.0;
                    foreach (var wp in game.LabPath)
                        if (DistanceSq(head, wp) > wpR * wpR) { depotTarget = wp; break; }
                    if (depotTarget == null && game.LabPath.Count > 0)
                        depotTarget = game.LabPath[game.LabPath.Count - 1];
                }
            }
            else
                _depotTimer = 0;


            // ── Фильтрация мира: один раз на тик, а не на каждого кандидата ──
            // Кристаллы: только ближайшие 3 к голове. 1000 → 3 записи,
            // боту этого достаточно для выбора направления.
            var nearCrystals = _nearCrystals;   // FIX BRAIN-GRID: буфер переиспользуется
            nearCrystals.Clear();
            {
                // Три ближайших за один проход, без сортировки всего списка
                double d0 = double.MaxValue, d1 = double.MaxValue, d2 = double.MaxValue;
                Point3D c0 = default, c1 = default, c2 = default;
                foreach (var c in crystals)
                {
                    double d = DistanceSq(head, c);
                    if (d < d0) { d2 = d1; c2 = c1; d1 = d0; c1 = c0; d0 = d; c0 = c; }
                    else if (d < d1) { d2 = d1; c2 = c1; d1 = d; c1 = c; }
                    else if (d < d2) { d2 = d; c2 = c; }
                }
                if (d0 < double.MaxValue) nearCrystals.Add(c0);
                if (d1 < double.MaxValue) nearCrystals.Add(c1);
                if (d2 < double.MaxValue) nearCrystals.Add(c2);
            }

            // Мины: только в радиусе угрозы (LookaheadSteps × шаг × запас).
            // все мины в списке боту не нужны — важны те, что на пути.
            // FIX BRAIN-GRID: мины из сетки — радиус тот же, семантика та же
            double mineScanR = bot.Step * (GameConfig.Bot.LookaheadSteps + 5);
            QueryCells(_mineCells, head, mineScanR, int.MinValue, _nearMines);
            var nearMines = _nearMines;

            double half = game.ArenaSize / 1.7;                         // та же граница, что в Advance игрока
            double crashR = GameConfig.StepLength * 0.6;                // тот же радиус аварии
            double mineR = bot.SegmentRadius + bot.FoodRadius + 0.8;    // тот же допуск, что у игрока на минах

            // FIX BRAIN-OPT: враги для PathThreat — тоже предвычисляем.
            // FIX BRAIN-GRID: буфер переиспользуется
            var enemies = _enemies;
            enemies.Clear();
            {
                // Игрок
                if (game.PlayerSegments.Count > 0)
                    enemies.Add(new EnemyInfo { Head = game.Head, Fwd = game.Forward });

                // Боты
                foreach (var other in game.Bots)
                {
                    if (other == null || !other.IsAlive || other == bot) continue;
                    if (other.Segments.Count == 0) continue;
                    enemies.Add(new EnemyInfo { Head = other.Segments[0], Fwd = other.Forward });
                }
            }

            // FIX BRAIN-OPT: предвычисляем жертв ОДИН раз на тик.
            // Раньше HuntPull звался для каждого кандидата × каждой жертвы (225 раз).
            // FIX BRAIN-GRID: буфер переиспользуется
            var victims = _victims;
            victims.Clear();
            {
                double biteRange = bot.Step * (GameConfig.Bot.LookaheadSteps + 10);
                double chaseRange = game.ArenaSize;

                // Игрок — приоритетная жертва (если вообще можно охотиться)
                bool canHuntPlayer = game.Mode == GameMode.FreeHunt
                                     || GameConfig.Mission.BotThreat >= 1;
                if (canHuntPlayer && game.PlayerSegments.Count >= 6)
                {
                    victims.Add(MakeVictim(game.PlayerSegments, bot, biteRange, chaseRange, isPlayer: true));
                }

                // Другие боты
                foreach (var other in game.Bots)
                {
                    if (other == null || !other.IsAlive || other == bot) continue;
                    if (other.Segments.Count < 6) continue;
                    victims.Add(MakeVictim(other.Segments, bot, biteRange, chaseRange, isPlayer: false));
                }
            }

            Vector3D best = forward;
            double bestScore = double.NegativeInfinity;

            // Ранний выход v3.1: прямой курс свободен от тел, стен и смертельных мин — летим прямо.
            // БЫЛО: проверялись только тела, и бот на полном ходу влетал в стену,
            // потому что стены в early-exit вообще не участвовали

            // Выживание: охота — всегда, гейт перехвата не нужен —
            // бот ищет любой способ убить, а не только честную точку встречи
            bool bloodthirst = GameConfig.Difficulty.Current == GameDifficulty.Survival;

            bool huntActive = bloodthirst;
            if (!huntActive &&
                (game.Mode != GameMode.Mission || GameConfig.Mission.BotThreat >= 1))
            {
                double p1 = HuntPull(head, game.PlayerSegments, bot, game, out bool kcPlayer);
                if (p1 > 0.0 && kcPlayer) huntActive = true;

                if (!huntActive)
                    foreach (var other in game.Bots)
                    {
                        if (other == null || !other.IsAlive || other == bot) continue;
                        double p2 = HuntPull(head, other.Segments, bot, game, out bool kc);
                        if (p2 > 0.0 && kc) { huntActive = true; break; }
                    }
            }

            if (!huntActive && obstacles.Count == 0)
            {
                bool needTurn = false;
                foreach (var c in nearCrystals)
                    if (DistanceSq(head, c) < bot.Step * bot.Step * 25.0) { needTurn = true; break; }

                if (!needTurn && pickups.Count == 0 && shieldPickups.Count == 0 &&
                    boostPickups.Count == 0 && game.SuperCrystals.Count == 0 &&
                    !(game.LabOpen && bot.LabInterest > 0.0) &&
                    StraightIsSafe(forward, head, bot.Step, GameConfig.Bot.LookaheadSteps,
                                   half, nearMines, mineR, bot))
                {
                    return forward;
                }
            }

            for (int iy = 0; iy < 5; iy++)
            {
                double yaw = (iy - 2) * maxTurn * 0.5;       // -max, -max/2, 0, +max/2, +max
                for (int ip = 0; ip < 3; ip++)
                {
                    double pitch = (ip - 1) * maxTurn * 0.5; // -max/2, 0, +max/2

                    Vector3D dir = RotateAround(forward, up, yaw);
                    dir = RotateAround(dir, right, pitch).Normalized();

                    bool straight = iy == 2 && ip == 1;
                    double s = Evaluate(dir, head, bot.Step, GameConfig.Bot.LookaheadSteps,
                                         half, crashR, mineR, obstacles, nearMines,
                                         nearCrystals, pickups, straight, depotTarget,
                                          game.Shields, game.Boosts, game, bot, huntActive,
                                          victims, enemies);
                    if (s > bestScore) { bestScore = s; best = dir; }
                }
            }

            swB.Stop();
            if (swB.Elapsed.TotalMilliseconds > 5.0)
                System.Diagnostics.Trace.WriteLine(
                    $"[Brain] бот={bot.Id} сегментов={bot.Segments.Count} препятствий={obstacles.Count} " +
                    $"в_трубке={_tube.Count} жертв={victims.Count} мс={swB.Elapsed.TotalMilliseconds:F1}");

            return best;
        }

        // Сброс состояния между жизнями: без него _depotTimer/_depotRest
        // тянутся через смерть — бот с новыми HP несёт «передышку» из прошлой
        public void Reset()
        {
            _depotTimer = 0;
            _depotRest = 0;
            _huntLog = 0;
        }

        // Просчёт кандидата: летим по dir до первой блокировки, считаем очки.
        // free — сколько шагов пройдено без аварии; еда меряется от точки,
        // где бот окажется в конце горизонта прогноза.
        private double Evaluate(Vector3D dir, Point3D head, double stepLen, int lookahead,
                double half, double crashR, double mineR,
                List<Point3D> obstacles, IReadOnlyList<Point3D> mines,
                IReadOnlyList<Point3D> crystals, IReadOnlyList<Point3D> pickups,
                bool isStraight, Point3D? depotTarget,
                IReadOnlyList<Point3D> shieldList, IReadOnlyList<Point3D> boostList,
                SnakeGame game, BotSnake bot, bool hunting,
                List<VictimInfo> victims, List<EnemyInfo> enemies)
        {
            Point3D pos = head;
            Point3D safe = head;
            Point3D firstStep = head + dir * stepLen;   // FIX: первый шаг запоминаем сразу,
                                                        // он нужен даже тупиковым кандидатам
            int free = 0;
            double minePenalty = 0.0;               // штраф за мины на пути
            double crashR2 = crashR * crashR, mineR2 = mineR * mineR;

            // Зона, внутри которой препятствие вообще может повлиять на шаг:
            // сам радиус аварии с запасом на длину шага
            double obsZoneR2 = (crashR + stepLen) * (crashR + stepLen);

            // FIX BRAIN-TUBE: путь кандидата — прямая от головы длиной
            // lookahead × stepLen. Точка может попасть в зону проверки шага
            // (радиус crashR + stepLen) только если ближе этого радиуса к
            // прямой. Отбираем такие один раз на кандидата — вместо полного
            // перебора obstacles на каждом шаге. В толпе бот видит сотни
            // сегментов, и прежний перебор 15 × 10 × N съедал кадр.
            // Математическая эквивалентность: расстояние от точки до отрезка
            // пути — минимум по всем его точкам; если минимум больше зоны,
            // ни один шаг в зону точку не поймает — отбрасываем без потерь.
            // Бюджет-семантика и порядок проверок сохранены
            _tube.Clear();
            double tubeR = crashR + stepLen;
            double tubeR2 = tubeR * tubeR;
            double pathLen = lookahead * stepLen;
            for (int oi = 0; oi < obstacles.Count; oi++)
            {
                var o = obstacles[oi];
                double rx = o.X - head.X, ry = o.Y - head.Y, rz = o.Z - head.Z;
                double t = rx * dir.X + ry * dir.Y + rz * dir.Z;   // dir нормализован — t в юнитах
                if (t < 0) t = 0; else if (t > pathLen) t = pathLen;
                double px = rx - dir.X * t, py = ry - dir.Y * t, pz = rz - dir.Z * t;
                if (px * px + py * py + pz * pz <= tubeR2) _tube.Add(o);
            }

            // Миссия: пассивные боты (угроза 0) не охотятся и не «подставляются».
            // Объявлена в начале метода, чтобы оба блока ниже — охота и агрессия —
            // видели флаг независимо друг от друга
            bool missionPassive = game.Mode == GameMode.Mission &&
                                  GameConfig.Mission.BotThreat == 0;

            // Сложность меню: множитель всей агрессии бота.
            // Easy 0.6, Normal 1.0, Hard 1.4, Survival 1.7
            double diffMul = GameConfig.Difficulty.BotAggroMul;

            // ── Прогноз полёта: до первой блокировки ──
            for (int k = 1; k <= lookahead; k++)
            {
                pos = pos + dir * stepLen;

                if (Math.Abs(pos.X) > half || Math.Abs(pos.Y) > half || Math.Abs(pos.Z) > half)
                { pos = safe; break; }      // за стеной не оцениваем — откат к безопасной точке

                // Бюджет: не больше 20 проверок препятствий на шаг.
                // Без него цикл по 60+ сегментам ботов съедает кадр
                bool blocked = false;
                int budget = 20;
                foreach (var o in _tube)   // FIX BRAIN-TUBE: только препятствия у пути
                {
                    double dx = pos.X - o.X, dy = pos.Y - o.Y, dz = pos.Z - o.Z;
                    double d2 = dx * dx + dy * dy + dz * dz;
                    if (d2 >= obsZoneR2) continue;    // далеко — бюджет не трогаем
                    if (--budget <= 0) break;         // зона обследована достаточно
                    if (d2 < crashR2) { blocked = true; break; }
                }
                // Мины: не блокируют путь, а стоят очков. Исключение — бот,
                // которому нечем платить: тогда мина для него смертельна
                if (!blocked && mines.Count > 0)
                    foreach (var m in mines)
                    {
                        // дешёвый отсев: мина не на курсе кандидата — расстояние не считаем
                        double rx = m.X - head.X, ry = m.Y - head.Y, rz = m.Z - head.Z;
                        double along = rx * dir.X + ry * dir.Y + rz * dir.Z;
                        if (along <= 0.0) continue;

                        double dx = pos.X - m.X, dy = pos.Y - m.Y, dz = pos.Z - m.Z;
                        if (dx * dx + dy * dy + dz * dz < mineR2)
                        {
                            if (bot.Score <= 50) { blocked = true; break; }   // без денег мина = смерть
                            minePenalty += 50.0;                              // цена подрыва
                        }
                    }

                if (blocked) { pos = safe; break; }
                free++;
                safe = pos;
            }

            if (free == 0)
            {
                // FIX: все кандидаты смертельны — выбираем тот, чей первый шаг
                // дальше от стены: на следующем тике с этой точки разворот ещё возможен.
                // Первый шаг за стеной уходит в самый низ (-1e9)
                double m1 = Math.Min(Math.Min(half - Math.Abs(firstStep.X),
                                              half - Math.Abs(firstStep.Y)),
                                     half - Math.Abs(firstStep.Z));
                return -1e9 + m1 * 1000.0;
            }

            // ── Еда и пикапы: ближайшие от точки прибытия ──
            double food = double.MaxValue;
            foreach (var c in crystals)
            {
                double dx = pos.X - c.X, dy = pos.Y - c.Y, dz = pos.Z - c.Z;
                double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (d < food) food = d;
            }
            if (food == double.MaxValue) food = 0;

            double pickupDist = double.MaxValue;
            foreach (var pk in pickups)
            {
                double dx = pos.X - pk.X, dy = pos.Y - pk.Y, dz = pos.Z - pk.Z;
                double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (d < pickupDist) pickupDist = d;
            }
            if (pickupDist == double.MaxValue) pickupDist = 0;

            double centerDist = Math.Sqrt(pos.X * pos.X + pos.Y * pos.Y + pos.Z * pos.Z);

            double score = free * 1000.0;        // безопасность важнее всего — вес задавит еду

            // Штраф за мины ×3: само подрывание стоит 50 очков по правилам игры,
            // утроенный вес добавляет осторожность без запрета полёта сквозь
            score -= minePenalty * 3.0;

            // ── Охота за хвостом: только вне депо-режима. Раненый бот,
            // летящий за патронами, не должен отвлекаться на охоту ──
            if (!depotTarget.HasValue && !missionPassive)
            {
                double aggro = GameConfig.Mission.BotAggression;
                double playerBias = GameConfig.Mission.HuntPlayer ? 2.0 : 1.0;

                foreach (var v in victims)
                {
                    double hp = PullFromVictim(pos, v);
                    if (hp <= 0.0) continue;

                    double mult = v.IsPlayer ? playerBias : 1.0;
                    score += hp * 4000.0 * aggro * diffMul * mult;
                }
            }

            // ── Еда: в депо — почти не учитывается, там главное коридор ──
            if (depotTarget.HasValue)
            {
                double ddx = pos.X - depotTarget.Value.X;
                double ddy = pos.Y - depotTarget.Value.Y;
                double ddz = pos.Z - depotTarget.Value.Z;
                score -= Math.Sqrt(ddx * ddx + ddy * ddy + ddz * ddz) * 150.0;
                score -= food * 5.0;
            }
            else
            {
                score -= food * 40.0;       // ближе к еде — лучше
                score -= pickupDist * 80.0; // пикап оружия вдвое «вкуснее» кристалла
            }

            score -= centerDist * 10.0;     // мягкая тяга к центру: не липнем к стенам

            // ── Запас до стены в шагах ──
            // FIX: штраф квадратичный. Линейный * 30 был слишком слаб против
            // free * 1000 — бот дотягивал до стены в погоне за свободой.
            // Максимум штрафа (lookahead² * 30 ≈ 3000) остаётся дешевле тысячи
            // за шаг, поэтому живой путь всё ещё всегда бьёт «длинный, но к стене» —
            // меняется только тайминг: отворачиваем за 2-3 шага до опасной зоны
            double margin = Math.Min(Math.Min(half - Math.Abs(pos.X), half - Math.Abs(pos.Y)),
                                     half - Math.Abs(pos.Z));
            double marginSteps = margin / stepLen;
            double wallDanger = GameConfig.Bot.LookaheadSteps - marginSteps;   // FIX
            if (wallDanger > 0)
                score -= wallDanger * wallDanger * 30.0;                       // FIX

            if (isStraight) score += 15.0;      // прямой курс предпочтительнее — меньше дёрганья
            score += _rand.NextDouble() * 8.0;  // капля хаоса: боты не ходят строем

            // FIX BRAIN-OPT: PathThreat считается по предвычисленным «врагам».
            // Враг — это (Head, Forward) — не зависит от кандидата, поэтому
            // вычисляем один раз в Decide.
            if (!depotTarget.HasValue && !missionPassive)
            {
                double aggro = GameConfig.Mission.BotAggression;
                double aggression = 0.0;

                foreach (var e in enemies)
                {
                    double t = PathThreat(pos, e.Head, e.Fwd, stepLen, lookahead);
                    if (t > aggression) aggression = t;
                }
                score += aggression * aggro * diffMul;
            }

            // ── Охота с оружием: чем точнее нос на жертву, тем сильнее тяга ──
            // Стреляет WantsFire — здесь бот только подводит нос в конус огня,
            // если патроны есть и жертва в дальности выстрела
            if (hunting && bot.Ammo > 0)
            {
                double fireRange = GameConfig.Bot.FireRange *
                                   (game.Mode == GameMode.Mission ? GameConfig.Mission.BotAggression : 1.0);
                Point3D? tgt = null;
                double bestD = fireRange;

                if (game.PlayerSegments.Count > 0)
                {
                    double d = Math.Sqrt(DistanceSq(head, game.PlayerSegments[0]));
                    if (d < bestD) { bestD = d; tgt = game.PlayerSegments[0]; }
                }
                foreach (var other in game.Bots)
                {
                    if (other == null || !other.IsAlive || other == bot) continue;
                    double d = Math.Sqrt(DistanceSq(head, other.Segments[0]));
                    if (d < bestD) { bestD = d; tgt = other.Segments[0]; }
                }

                if (tgt != null)
                {
                    Vector3D to = new Vector3D(tgt.Value.X - head.X, tgt.Value.Y - head.Y,
                                               tgt.Value.Z - head.Z).Normalized();
                    double dot = Vector3D.DotProduct(dir, to);
                    if (dot > 0.0)
                        score += dot * dot * 2500.0 * diffMul;   // в лоб цели — максимум, вбок — на нет
                }
            }

            // ── Лабиринтная тяга ──
            if (game.LabOpen && bot.LabInterest > 0.0)
            {
                double f = Math.Min(1.0, bot.LabInterest / 10.0);
                double span = GameConfig.Labyrinth.Spacing * GameConfig.Labyrinth.RingCount;
                double d = AxisDistance(pos, game.LabAxisStart, game.LabAxisDir, span);

                score -= d * 55.0 * f;          // дальняя: коридор виден со всего поля
                double pull = Math.Max(0.0, 1.0 - d / (GameConfig.Labyrinth.RingInnerR * 0.8));
                score += 900.0 * pull * f;      // ближняя: удержание внутри коридора
            }

            // ── Щит: тяга, раненому — сильнее ──
            if (shieldList.Count > 0)
            {
                double d = NearestDist(pos, shieldList);
                double perUnit = bot.Health <= 1.5 ? 70.0 : 45.0;
                score -= d * perUnit;
                if (bot.Health <= 1.5) score += 120.0;
            }

            // ── Бусты и суперы: вне депо ──
            if (!depotTarget.HasValue)
            {
                if (boostList.Count > 0)
                {
                    double d = NearestDist(pos, boostList);
                    // Охотнику буст дороже: крюк за ускорением окупается реальным укусом.
                    // Неохотники видят буст как раньше — вес 50, никто его не игнорирует
                    score -= d * (hunting ? 110.0 : 50.0);
                }

                var supers = game.SuperCrystals;
                if (supers.Count > 0)
                {
                    double d = NearestDist(pos, supers);
                    score -= d * 120.0;         // супер ценнее кристалла
                }
            }

            return score;
        }

        // Поворот Родригеса — та же формула, что в SnakeGame.RotateVector
        private static Vector3D RotateAround(Vector3D v, Vector3D axis, double theta)
        {
            axis = axis.Normalized();
            double cosT = Math.Cos(theta), sinT = Math.Sin(theta);
            var parallel = axis * Vector3D.DotProduct(axis, v);
            var perpendicular = v - parallel;
            var rotatedPerp = perpendicular * cosT + Vector3D.CrossProduct(axis, perpendicular) * sinT;
            return parallel + rotatedPerp;
        }

        private static double DistanceSq(Point3D a, Point3D b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            return dx * dx + dy * dy + dz * dz;
        }
        private static double NearestDist(Point3D from, IReadOnlyList<Point3D> list)
        {
            double best = double.MaxValue;
            foreach (var p in list)
            {
                double d = DistanceSq(from, p);
                if (d < best) best = d;
            }
            return best == double.MaxValue ? 0 : Math.Sqrt(best);
        }

        // Насколько точка pos опасна для летящего по course врага:
        // проекция вперёд по курсу и поперечное отклонение
        private static double PathThreat(Point3D pos, Point3D enemyHead,
            Vector3D enemyFwd, double stepLen, int lookahead)
        {
            Vector3D rel = new Vector3D(pos.X - enemyHead.X, pos.Y - enemyHead.Y, pos.Z - enemyHead.Z);
            double ahead = Vector3D.DotProduct(rel, enemyFwd);
            if (ahead <= 0 || ahead > stepLen * lookahead) return 0;   // враг не долетит или уже прошёл

            Vector3D perp = rel - enemyFwd * ahead;
            double lateral = perp.Length;
            double cutR = stepLen * 2.0;
            if (lateral > cutR) return 0;

            // Чем ближе к курсу и чем раньше враг туда прибудет — тем вкуснее
            return 300.0 * (1.0 - lateral / cutR) * (1.0 - ahead / (stepLen * lookahead));
        }

        // Решение «стрелять или нет». Приоритет цели: игрок → мина.
        // Стреляем только если цель в конусе ~25° от курса — бот не
        // разворачивается на месте ради выстрела.
        public bool WantsFire(BotSnake bot, SnakeGame game, out Vector3D aimDir, out bool atPlayer)
        {
            atPlayer = false;
            aimDir = bot.Forward;
            if (bot.Ammo <= 0 || game.IsGameOver || !game.IsRunning) return false;

            // Миссия: стрелять разрешено только вооружённым ботам (4+).
            // В миссиях 1–3 стволы у ботов не активны вовсе
            if (game.Mode == GameMode.Mission && GameConfig.Mission.BotThreat < 2)
                return false;

            Point3D head = bot.Segments[0];
            Point3D target = default;
            double dist = 0;
            bool haveTarget = false;

            // Приоритет 1а: игрок — с упреждением. Щит игрока: снаряд не берёт,
            // стрелять по нему нет смысла
            Point3D pH = game.Head;

            // Дальность огня растёт с агрессией миссии (миссия 4 — база,
            // дальше +25% за уровень до потолка агрессии 3.0)
            double aggr = (game.Mode == GameMode.Mission ? GameConfig.Mission.BotAggression : 1.0)
                          * GameConfig.Difficulty.BotAggroMul;
            double fireRange = GameConfig.Bot.FireRange * aggr;

            double dx = pH.X - head.X, dy = pH.Y - head.Y, dz = pH.Z - head.Z;
            dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (dist <= fireRange && !game.ProtectionActive)   // ← имя сверь
            {
                double flight = dist / GameConfig.Weapon.ProjectileSpeed;
                double playerSpeed = GameConfig.StepLength / game.LogicInterval;
                target = new Point3D(
                    pH.X + game.Forward.X * playerSpeed * flight,
                    pH.Y + game.Forward.Y * playerSpeed * flight,
                    pH.Z + game.Forward.Z * playerSpeed * flight);
                haveTarget = true;
                atPlayer = true;
            }

            // Приоритет 1б: вражеские боты без щита — ближайший в конусе.
            // По щитовому боту не стреляем — экономим патроны
            if (!haveTarget)
            {
                double bestD = double.MaxValue;
                foreach (var other in game.Bots)
                {
                    if (other == null || !other.IsAlive || other == bot) continue;
                    if (other.ShieldActive) continue;

                    Point3D oh = other.Segments[0];
                    double ox = oh.X - head.X, oy = oh.Y - head.Y, oz = oh.Z - head.Z;
                    double d = Math.Sqrt(ox * ox + oy * oy + oz * oz);
                    if (d > fireRange || d >= bestD) continue;

                    Vector3D to = new Vector3D(ox, oy, oz).Normalized();
                    if (Vector3D.DotProduct(bot.Forward, to) < GameConfig.Bot.AimConeDot) continue;

                    // упреждение как у игрока, но со скоростью бота
                    double flight = d / GameConfig.Weapon.ProjectileSpeed;
                    double botSpeed = GameConfig.StepLength / game.LogicInterval;
                    target = new Point3D(
                        oh.X + other.Forward.X * botSpeed * flight,
                        oh.Y + other.Forward.Y * botSpeed * flight,
                        oh.Z + other.Forward.Z * botSpeed * flight);
                    bestD = d; dist = d; haveTarget = true;
                }
            }

            // Приоритет 2: мина на пути. Строго на курсе (лучевой коридор),
            // и только пока боезапас больше половины — не сливаем магазин
            // на штраф в 50 очков
            if (!haveTarget && bot.Ammo > GameConfig.Labyrinth.SpawnAmmo / 2)
            {
                double lookLen = fireRange;
                double tube = bot.SegmentRadius + 2.0;       // узкий коридор курса

                foreach (var m in game.Mines)
                {
                    Vector3D rel = new Vector3D(m.X - head.X, m.Y - head.Y, m.Z - head.Z);
                    double along = Vector3D.DotProduct(rel, bot.Forward);
                    if (along <= 0 || along > lookLen) continue;

                    Vector3D lateral = rel - bot.Forward * along;
                    if (lateral.Length < tube)
                    {
                        target = m; dist = along; haveTarget = true;
                        break;
                    }
                }
            }

            if (!haveTarget) return false;

            Vector3D dir = new Vector3D(target.X - head.X, target.Y - head.Y, target.Z - head.Z).Normalized();
            if (Vector3D.DotProduct(bot.Forward, dir) < GameConfig.Bot.AimConeDot) return false;

            aimDir = AddAimError(dir, dist, aggr);
            return true;
        }

        // FIX BRAIN-OPT: предвычисленные данные жертвы. Раньше HuntPull звался
        // 15 кандидатов × 15 жертв = 225 раз на тик на бота → 3600 вызовов при
        // 15 ботах → мозг: 45 мс. Теперь tip/vf/advantage считаются ОДИН раз
        // в Decide, а Evaluate только пересчитывает rel = tip - pos (дешёво).
        // FIX BRAIN-GRID: struct вместо class — MakeVictim больше не аллоцирует
        private struct VictimInfo
        {
            public Point3D Tip;          // кончик хвоста жертвы
            public Vector3D Vf;          // направление хвоста (tip - предпоследний)
            public double Advantage;     // вес охоты (длина/длина жертвы)
            public double BiteRange;     // радиус укуса
            public double ChaseRange;    // радиус погони
            public bool IsPlayer;
        }

        // FIX BRAIN-OPT: предвычисленный «враг» для PathThreat — голова + курс.
        private struct EnemyInfo
        {
            public Point3D Head;
            public Vector3D Fwd;
        }

        // FIX BRAIN-OPT: собрать предвычисленные данные одной жертвы.
        private static VictimInfo MakeVictim(IReadOnlyList<Point3D> segs, BotSnake bot,
                                             double biteRange, double chaseRange, bool isPlayer)
        {
            int n = segs.Count;
            Point3D tip = segs[n - 1];

            Vector3D vf = new Vector3D(
                tip.X - segs[n - 2].X,
                tip.Y - segs[n - 2].Y,
                tip.Z - segs[n - 2].Z);
            if (vf.Length < 1e-9) vf = bot.Forward;
            else vf = vf.Normalized();

            double advantage = 1.0 + (bot.Segments.Count - n) / 20.0;
            if (advantage < 0.4) advantage = 0.4;
            if (n > 40) advantage += 0.3;

            return new VictimInfo
            {
                Tip = tip,
                Vf = vf,
                Advantage = advantage,
                BiteRange = biteRange,
                ChaseRange = chaseRange,
                IsPlayer = isPlayer
            };
        }

        // FIX BRAIN-OPT: та же логика, что HuntPull, но по предвычисленным полям.
        // Единственная «дорогая» операция — rel.Length (sqrt) и проекция.
        private static double PullFromVictim(Point3D pos, VictimInfo v)
        {
            Vector3D rel = new Vector3D(v.Tip.X - pos.X, v.Tip.Y - pos.Y, v.Tip.Z - pos.Z);
            double d = rel.Length;

            double dot = rel.X * v.Vf.X + rel.Y * v.Vf.Y + rel.Z * v.Vf.Z;
            bool intercept = false;
            Point3D target = v.Tip;

            if (dot < -1e-3)
            {
                double lead = -d * d / (2.0 * dot);
                if (lead > d) lead = d;
                target = new Point3D(v.Tip.X + v.Vf.X * lead,
                                     v.Tip.Y + v.Vf.Y * lead,
                                     v.Tip.Z + v.Vf.Z * lead);
                intercept = true;
            }

            double dd = Math.Sqrt(
                (pos.X - target.X) * (pos.X - target.X) +
                (pos.Y - target.Y) * (pos.Y - target.Y) +
                (pos.Z - target.Z) * (pos.Z - target.Z));

            if (dd < v.BiteRange)
                return (1.0 - dd / v.BiteRange) * v.Advantage * (intercept ? 1.5 : 1.0);

            if (d >= v.ChaseRange) return 0.0;
            return 0.30 * v.Advantage * (1.0 - d / v.ChaseRange) * (intercept ? 2.0 : 0.8);
        }

        private double HuntPull(Point3D pos, IReadOnlyList<Point3D> victimSegs, BotSnake bot, SnakeGame game)
            => HuntPull(pos, victimSegs, bot, game, out _);

        private double HuntPull(Point3D pos, IReadOnlyList<Point3D> victimSegs, BotSnake bot, SnakeGame game,
                                out bool killChance)
        {
            killChance = false;
            if (victimSegs.Count < 6) return 0;

            Point3D tip = victimSegs[victimSegs.Count - 1];
            Vector3D rel = new Vector3D(tip.X - pos.X, tip.Y - pos.Y, tip.Z - pos.Z);
            double d = rel.Length;

            double advantage = 1.0 + (bot.Segments.Count - victimSegs.Count) / 20.0;
            if (advantage < 0.4) advantage = 0.4;
            if (victimSegs.Count > 40) advantage += 0.3;

            Vector3D vf = new Vector3D(
                tip.X - victimSegs[victimSegs.Count - 2].X,
                tip.Y - victimSegs[victimSegs.Count - 2].Y,
                tip.Z - victimSegs[victimSegs.Count - 2].Z);
            if (vf.Length < 1e-9) vf = bot.Forward; else vf = vf.Normalized();

            double dot = rel.X * vf.X + rel.Y * vf.Y + rel.Z * vf.Z;
            bool intercept = false;
            Point3D target = tip;

            if (dot < -1e-3)
            {
                double lead = -d * d / (2.0 * dot);
                if (lead > d) lead = d;
                target = new Point3D(tip.X + vf.X * lead,
                                     tip.Y + vf.Y * lead,
                                     tip.Z + vf.Z * lead);
                intercept = true;
                killChance = true;      // перехват возможен — это реальная охота
            }

            double dd = Math.Sqrt(DistanceSq(pos, target));
            double biteRange = bot.Step * (GameConfig.Bot.LookaheadSteps + 10);

            if (dd < biteRange)
            {
                killChance = true;      // и так в зоне укуса
                return (1.0 - dd / biteRange) * advantage * (intercept ? 1.5 : 1.0);
            }

            double chaseRange = game.ArenaSize;
            if (d >= chaseRange) return 0;

            return 0.30 * advantage * (1.0 - d / chaseRange) * (intercept ? 2.0 : 0.8);
        }

        // Разброс прицеливания: случайный сдвиг поперёк линии огня,
        // растёт с дистанцией — «стреляет по sensation, не по лазеру»
        private Vector3D AddAimError(Vector3D dir, double dist, double aggr)
        {
            Vector3D helper = Math.Abs(dir.Y) < 0.9 ? new Vector3D(0, 1, 0) : new Vector3D(1, 0, 0);
            Vector3D perp = Vector3D.CrossProduct(dir, helper).Normalized();
            // Разброс прицеливания падает с агрессией: чем выше миссия,
            // тем точнее стрельба. Базовый AimError = 2.0
            double err = GameConfig.Bot.AimError / aggr;
            double shift = (_rand.NextDouble() * 2 - 1) * err;
            return (dir + perp * (shift / Math.Max(dist, 1e-3))).Normalized();
        }

        // ═══ FIX BRAIN-GRID: пространственный хеш мира ═══
        // Мир раскладывается в сетку один раз на тик, каждый бот берёт
        // только соседние ячейки. Прежний перебор «все сегменты всех ботов
        // на каждого бота» давал ~12 000 проверок на тик, Evaluate поверх —
        // до сотен тысяч. Семантика не меняется: точки в том же радиусе.
        // owner позволяет боту не считать своё тело из сетки (оно добавляется
        // прямым перебором со своими правилами 0–3)
        private struct GridPt { public Point3D P; public int Owner; }

        private const double CELL = 24.0;
        private static int _gridTickStamp = -1;
        private static SnakeGame? _gridGame;
        private static readonly Dictionary<long, List<GridPt>> _obCells = new();
        private static readonly Dictionary<long, List<GridPt>> _mineCells = new();
        private static readonly Stack<List<GridPt>> _cellPool = new();

        private static long CellKey(int ix, int iy, int iz) =>
            ((long)(ix + 2048) << 24) | ((long)(iy + 2048) << 12) | (long)(iz + 2048);

        private static void BuildGrids(SnakeGame game)
        {
            if (_gridTickStamp == game.LogicTick && _gridGame == game) return;
            _gridTickStamp = game.LogicTick;
            _gridGame = game;

            // пул ячеек: списки не пересоздаются, только чистятся —
            // ноль аллокаций на тик
            foreach (var l in _obCells.Values) { l.Clear(); _cellPool.Push(l); }
            _obCells.Clear();
            foreach (var l in _mineCells.Values) { l.Clear(); _cellPool.Push(l); }
            _mineCells.Clear();

            // Тело игрока: первые 2/3 — хвостовая треть зона кусания
            int playerObs = game.PlayerSegments.Count * 2 / 3;
            for (int i = 0; i < playerObs; i++) AddToGrid(_obCells, game.PlayerSegments[i], -1);

            foreach (var other in game.Bots)
            {
                if (other == null || !other.IsAlive) continue;
                int otherObs = other.Segments.Count * 2 / 3;
                for (int i = 0; i < otherObs; i++) AddToGrid(_obCells, other.Segments[i], other.Id);
            }

            foreach (var m in game.Mines) AddToGrid(_mineCells, m, int.MinValue);
        }

        private static void AddToGrid(Dictionary<long, List<GridPt>> cells, Point3D p, int owner)
        {
            int ix = (int)Math.Floor(p.X / CELL);
            int iy = (int)Math.Floor(p.Y / CELL);
            int iz = (int)Math.Floor(p.Z / CELL);
            long k = CellKey(ix, iy, iz);
            if (!cells.TryGetValue(k, out var l))
            {
                l = _cellPool.Count > 0 ? _cellPool.Pop() : new List<GridPt>(8);
                cells[k] = l;
            }
            l.Add(new GridPt { P = p, Owner = owner });
        }

        private static void QueryCells(Dictionary<long, List<GridPt>> cells, Point3D center,
                                       double r, int skipOwner, List<Point3D> dst)
        {
            dst.Clear();
            double r2 = r * r;
            int span = (int)Math.Ceiling(r / CELL);
            int cx = (int)Math.Floor(center.X / CELL);
            int cy = (int)Math.Floor(center.Y / CELL);
            int cz = (int)Math.Floor(center.Z / CELL);
            for (int dx = -span; dx <= span; dx++)
                for (int dy = -span; dy <= span; dy++)
                    for (int dz = -span; dz <= span; dz++)
                    {
                        if (!cells.TryGetValue(CellKey(cx + dx, cy + dy, cz + dz), out var l)) continue;
                        for (int i = 0; i < l.Count; i++)
                        {
                            var gp = l[i];
                            if (gp.Owner == skipOwner) continue;
                            if (DistanceSq(center, gp.P) < r2) dst.Add(gp.P);
                        }
                    }
        }

        //Хелпер////////////////
        // Расстояние от точки до оси коридора (с обрезкой по длине коридора)
        private static double AxisDistance(Point3D pos, Point3D a, Vector3D dir, double span)
        {
            Vector3D rel = new Vector3D(pos.X - a.X, pos.Y - a.Y, pos.Z - a.Z);
            double t = Vector3D.DotProduct(rel, dir);
            if (t < 0) t = 0;
            if (t > span) t = span;
            Vector3D onAxis = new Vector3D(a.X + dir.X * t, a.Y + dir.Y * t, a.Z + dir.Z * t);
            double dx = pos.X - onAxis.X, dy = pos.Y - onAxis.Y, dz = pos.Z - onAxis.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        // Проверка «прямой курс переживёт горизонт прогноза»: стены всегда,
        // мины — только для бедных ботов, у которых подрыв = смерть
        private bool StraightIsSafe(Vector3D dir, Point3D head, double stepLen, int lookahead,
                                    double half, List<Point3D> mines, double mineR, BotSnake bot)
        {
            Point3D pos = head;
            double mineR2 = mineR * mineR;
            for (int k = 1; k <= lookahead; k++)
            {
                pos = pos + dir * stepLen;
                if (Math.Abs(pos.X) > half || Math.Abs(pos.Y) > half || Math.Abs(pos.Z) > half)
                    return false;

                if (bot.Score <= 50 && mines.Count > 0)
                    foreach (var m in mines)
                    {
                        double dx = pos.X - m.X, dy = pos.Y - m.Y, dz = pos.Z - m.Z;
                        if (dx * dx + dy * dy + dz * dz < mineR2) return false;
                    }
            }
            return true;
        }
    }
}

//Бот не «думает» — он перебирает. 15 вариантов × 10 шагов = 150 проверок на тик, это копейки даже для трёх ботов.
//Вес free × 1000 означает: пока есть хоть один безопасный вариант, никакая еда его не перебьёт.
//Так бот не умирает за кристалл, зажатый между стеной и миной.