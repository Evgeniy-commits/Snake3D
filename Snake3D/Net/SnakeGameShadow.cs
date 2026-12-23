using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using Snake3DViewer;

namespace Snake3D.Net
{
    // Тень мира на стороне гостя: читает снапшоты хоста и рисует сцену.
    // Позиции НЕ ставятся напрямую из снапшота — они попадают в буферы
    // prev/cur, а TickRender каждый кадр интерполирует между ними.
    // Рендер 60 fps получает плавное движение даже при редких снапшотах.
    public sealed class SnakeGameShadow
    {
        public struct Tuning
        {
            public double SegmentRadius, CrystalRadius, SuperRadius;
            public double ShellRadius, PickupSize, ProjectileSize;
        }

        private readonly SnakeSceneProxy _p;
        private readonly int _seat;
        private readonly Tuning _t;
        private readonly long _t0 = Environment.TickCount64;
        private long _lastSpinMs;
        private bool _camSnapped;

        // ── интерполяция ──        
        private bool _hasSnap, _firstSnapDone;

        // FIX PAUSE: хост на паузе — часы гостя стоят, рендер держит последний снапшот
        public volatile bool HostPaused;
        public void SetPaused(bool paused) => HostPaused = paused;

        // игрок-хост
        private readonly List<Pnt> _pPrev = new(), _pCur = new();
        private Pnt _pPosPrev, _pPosCur, _pFPrev, _pFCur, _pUPrev, _pUCur;
        private int _playerRendered;

        private class BotBody
        {
            public readonly List<Pnt> Prev = new(), Cur = new();
            public Pnt FPrev, FCur;
            public Pnt UPrev, UCur;
            public int Rendered;
            public bool Shield, Boost;              // FIX HUD
            public int Health = 5, Score, Ammo;     // FIX HUD
            public bool ShieldShown, BoostShown;    // FIX HALO: показано ли уже
        }
        private readonly Dictionary<int, BotBody> _bots = new();

        // снаряды
        private readonly List<Pnt> _projPosPrev = new(), _projPosCur = new();
        private readonly List<Pnt> _projDirCur = new();
        private int _projCountPrev = -1;

        // статичные списки
        // FIX LIST: храним последние позиции — хост держит константный счёт
        // (EnsureCrystals/EnsureMines), длина списка не меняется годами
        private List<Pnt>? _crystals, _mines, _supers, _shields, _boosts, _weapons;
        private readonly Dictionary<int, Pnt> _crystalById = new();

        private bool _labBuilt;
        private int _labRingsPrev = -1;

        private int OwnBotId => _seat - 1;
        private int OwnHeadSlot => 10000 + OwnBotId * 512;

        //FIX v2: калибровка таймлайна по тику хоста
        private int _lastTick;

        //Датчик Альфы
        private double _alphaSum, _alphaMax = -1e9, _alphaMin = 1e9;
        private int _alphaN, _appliesN;
        private long _alphaLast;

        // FIX DIAG: копия кадров за окно — первый блок if(logTick) сбрасывает
        // _alphaN раньше, чем второй печатает [PERF], поэтому счётчик нужно
        // перекладывать в поле до сброса
        private int _framesAcc;

        // FIX v9: период тика хоста приходит со снапшота. С FIX CLOCK альфа
        // считается по игровым часам гостя (_hostMs), а не по интервалу доставки —
        // дрожь доставки (зазоры 1–102 мс) больше не искажает скорость проигрывания
        private double _tickPeriodMs = 65.0;
        private double _curSnapTimeMs;          // игровое время хоста для HUD
        private bool _clockInit;
        private long _lastApplyArrMs;

        // FIX CLOCK: игровые часы гостя, синхронизированные с хостом.
        // _hostMs идёт со скоростью рендера и мягко подтягивается к игровому
        // времени тиков; _tickMsPrev/_tickMsCur — границы текущего интервала
        // интерполяции в игровых миллисекундах
        private double _hostMs;
        private double _tickMsPrev, _tickMsCur;
        private long _lastRenderNow;
        private bool _clockSync;

        // FIX CLOCK-2: якорная модель времени. hostTime больше не считается как
        // tick * period — иначе изменение периода пересчитывает ВСЮ историю
        // задним числом (2700 тиков × 0.1 с = прыжок на 4.5 минуты). Теперь
        // время = якорь + тики с якоря × текущий период; прошлое не трогается
        private int _anchorTick;
        private double _anchorMs;

        // FIX v6: реальный интервал прихода снапшотов (EMA) и счётчики перфа.
        // FIX CLOCK: EMA интервала доставки осталась только как диагностика —
        // в расчёте альфы больше не участвует
        private long _lastArrWall;
        private double _arrGapMs;
        private double _frameEma, _spinEma;

        // FIX DIAG: детектор молчаливого разрыва потока снапшотов
        private long _gapWarnLast;

        // FIX DIAG: счётчик пропущенных тиков между применениями —
        // доля пропусков прямо указывает на потери чанков в канале
        private int _missedTicksAcc, _missedEvents;

        // FIX HUD: состояние моего места для гостевого HUD. Заполняется в Apply
        public int MyScore;
        public int MyHealth = 5;          // 5 = GameConfig.Health.MaxHits (тут 5 константой — чтобы не тянуть GameConfig)
        public bool MyShield, MyBoost;
        public int MyAmmo;
        public bool MyDead;               // свой бот уничтожен — ждём рестарт хоста;

        // FIX ATTACK: «в меня стреляют» — вычисляется в Apply на один тик,
        // HUD у гостя читает флаг и гасит его после показа вспышки
        public bool MyUnderAttack;
        public double AttackFromX, AttackFromY, AttackFromZ;
        public double AttackDirX, AttackDirY, AttackDirZ;

        public double HostTimeSec => _curSnapTimeMs / 1000.0;   // игровое время хоста из метки тика

        public SnakeGameShadow(SnakeSceneProxy proxy, int seat, Tuning tune)
        { _p = proxy; _seat = seat; _t = tune; }

        // Читает снапшот в буферы. Всё рисование — в TickRender.
        // FIX: данные приходят копией байтов (reader из сетевого колбэка живёт
        // только до выхода из него), время прихода пакета — из колбэка, а не
        // из момента выполнения на диспетчере: пакеты доезжают пачками, и
        // время Apply на UI-потоке врёт, отчего альфа интерполяции дёргается.
        // FIX v2: таймлайн больше не якорится на время прихода — только на
        // НОМЕР ТИКА хоста. arrivalMs оставлен в сигнатуре для совместимости
        // вызова, в расчёте не участвует
        public void Apply(byte[] data, long arrivalMs)
        {
            // FIX APPLY-DIAG: из чего состоит Apply — парсинг или мутация прокси
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double proxyMs = 0.0;   // суммарное время всех мутаций _p за это применение

            var r = new NetDataReader(data);

            int tick = r.GetInt();
            float periodMs = r.GetFloat();
            r.GetByte();               // flags — резерв
            r.GetByte();               // rotMod — гостю не нужен, ротацию он видит по mode
            if (periodMs > 10f && periodMs < 500f) _tickPeriodMs = periodMs;

            if (_clockInit && tick < _lastTick)
            {
                if (_lastTick - tick > 1000) _clockInit = false;   // рестарт хоста
                else return;                                       // устаревший пакет — в мусор
            }
            if (_clockInit && tick == _lastTick) return;

            int dTicks = _clockInit ? tick - _lastTick : 1;

            // FIX CLOCK: игровое время тика. tick * период — уже есть (_curSnapTimeMs),
            // так что можно обойтись без новых байтов в пакете
            if (!_clockInit) { _anchorTick = tick; _anchorMs = 0.0; }
            double hostTime = _anchorMs + (tick - _anchorTick) * _tickPeriodMs;
            _anchorTick = tick; _anchorMs = hostTime;
            _tickMsPrev = _clockInit ? _tickMsCur : hostTime - _tickPeriodMs;
            _tickMsCur = hostTime;

            // FIX JITTER: рендер отстаёт от новейшего тика на 0.9 периода — буфер,
            // поглощающий дрожь доставки. Прежняя подгонка к hostTime съедала
            // отставание до нуля, и каждый зазор > периода морозил картинку на alpha=1
            if (!_clockSync || dTicks > 12)
            {
                _hostMs = hostTime - _tickPeriodMs * 0.9;
                _clockSync = true;
            }
            else
            {
                double err = (hostTime - _tickPeriodMs * 0.9) - _hostMs;
                if (Math.Abs(err) > _tickPeriodMs * 2.0)
                    _hostMs = hostTime - _tickPeriodMs * 0.9;      // грубый рассинхрон — перескок
                else
                    _hostMs += err * 0.08;                          // мягкая подтяжка
            }

            // FIX LOSS: телепорт только при настоящем обрыве (>12 тиков).
            // FIX LOSS 2: потолок пропусков поднят 3 → 8 — в плохой среде
            // теряются целые окна, интервал растягивается до 9 периодов.
            // FIX CLOCK: при часах по тикам растяжение не нужно — потерянные
            // тики покрыты span (tickMsCur - tickMsPrev), miss остался только
            // для телеметрии [Miss]
            bool fresh = !_clockInit || dTicks > 12;
            int miss = dTicks > 0 ? Math.Min(8, Math.Max(0, dTicks - 1)) : 0;

            _missedTicksAcc += miss;
            if (miss > 0) _missedEvents++;

            // FIX CLOCK: EMA интервала доставки — теперь только диагностика,
            // на дубликатах (dTicks==0) и аномальных разрывах (>1.8× периода)
            // не обновляется, чтобы не отравляться keepalive
            if (_lastArrWall > 0)
            {
                double gap = arrivalMs - _lastArrWall;
                double maxGap = _tickPeriodMs * 1.8;
                if (dTicks > 0 && gap > 1.0 && gap < maxGap)
                    _arrGapMs = _arrGapMs <= 0.0 ? gap : _arrGapMs * 0.6 + gap * 0.4;
            }
            _lastArrWall = arrivalMs;
            _lastApplyArrMs = arrivalMs;

            // ── игрок-хост: слот 0 = корабль ──
            var pSegs = ReadBody(r);
            var pPos = ReadPoint(r);
            var pF = ReadByteVec(r);
            var pU = ReadByteVec(r);
            byte hFlags = r.GetByte();
            int hHealth = r.GetByte(); int hScore = r.GetShort(); int hAmmo = r.GetByte();
            bool hShield = (hFlags & 1) != 0; bool hBoost = (hFlags & 2) != 0;

            // FIX APPLY-DIAG: чистый парсинг заголовка + игрока
            double parseMs = sw.Elapsed.TotalMilliseconds;

            if (fresh)
            {
                _pPrev.Clear(); _pPrev.AddRange(pSegs);
                _pFPrev = pF; _pUPrev = pU; _pPosPrev = pPos;
            }
            else
            {
                _pPrev.Clear(); _pPrev.AddRange(_pCur);
                _pFPrev = _pFCur; _pUPrev = _pUCur; _pPosPrev = _pPosCur;
            }
            _pCur.Clear(); _pCur.AddRange(pSegs);
            _pFCur = pF; _pUCur = pU; _pPosCur = pPos;

            // ── боты ──
            int botCount = r.GetInt();
            for (int nb = 0; nb < botCount; nb++)
            {
                int id = r.GetByte();
                bool alive = r.GetByte() == 1;
                if (!alive)
                {
                    if (id == OwnBotId)
                    {
                        MyDead = true;
                        MyHealth = 0;
                        // FIX CAM-SNAP-RESPAWN: при респавне своего бота камера должна
                        // мгновенно встать за голову, а не лететь через всю арену с lerp
                        // (позиция респавна может быть далеко от места смерти).
                        _camSnapped = false;
                    }
                    // FIX APPLY-DIAG: мутации прокси при смерти бота
                    double ts0 = sw.Elapsed.TotalMilliseconds;
                    if (_bots.TryGetValue(id, out var dead))
                    {
                        int baseSlot = 10000 + id * 512;
                        for (int k = 0; k < dead.Rendered; k++) _p.RemoveSegment(baseSlot + k);
                        _bots.Remove(id);
                    }

                    // FIX HALO-STUCK: погасить ореолы при смерти. Новый BotBody при
                    // респавне имеет ShieldShown=false/BoostShown=false, а бот спавнится
                    // без щита/буста (Shield=false). Сравнение b.Shield != b.ShieldShown
                    // даст false==false → SetBotShipShield не вызовется, и старый ореол
                    // (если был активен перед смертью) останется висеть на сцене.
                    _p.SetBotShipShield(id, false, 0.0);
                    _p.SetBotShipBoost(id, false, 0.0);

                    _p.PlaceBotShip(id, 0, -10000.0, 0, 0, 1, 0, 0, 0, 1);
                    proxyMs += sw.Elapsed.TotalMilliseconds - ts0;
                    continue;
                }

                int mode = r.GetByte();
                int len = r.GetByte();

                List<Pnt>? fullSegs = null;
                Pnt head;
                if (mode == 0)
                {
                    fullSegs = ReadBody(r);
                    head = fullSegs.Count > 0 ? fullSegs[0] : default;
                }
                else head = ReadPoint(r);

                var f = ReadByteVec(r);
                var u = ReadByteVec(r);
                byte flags2 = r.GetByte();
                int bHealth = r.GetByte(); int bScore = r.GetShort(); int bAmmo = r.GetByte();
                bool bShield = (flags2 & 1) != 0; bool bBoost = (flags2 & 2) != 0;

                List<Pnt> segs;
                if (fullSegs != null)
                {
                    segs = fullSegs;
                }
                else if (_bots.TryGetValue(id, out var known) && known.Cur.Count > 0)
                {
                    // FIX LOSS: head-only бот — тело прошлого состояния, сдвинутое
                    // на дельту головы. Змейка следует за головой, сдвиг хорошо
                    // аппроксимирует изгиб; точное тело догонит при ротации
                    var oh = known.Cur[0];
                    segs = new List<Pnt>(known.Cur.Count);
                    for (int k = 0; k < known.Cur.Count; k++)
                    {
                        var q = known.Cur[k];
                        segs.Add(new Pnt(q.X + head.X - oh.X, q.Y + head.Y - oh.Y, q.Z + head.Z - oh.Z));
                    }
                }
                else
                {
                    // FIX LOSS: бот впервые виден в head-only — синтез линии назад по курсу
                    segs = new List<Pnt>(Math.Max(1, len));
                    double sp = 2.0 * _t.SegmentRadius;
                    for (int k = 0; k < len; k++)
                        segs.Add(new Pnt(head.X - f.X * k * sp, head.Y - f.Y * k * sp, head.Z - f.Z * k * sp));
                }

                if (!_bots.TryGetValue(id, out var b)) _bots[id] = b = new BotBody();
                b.Shield = bShield; b.Boost = bBoost;
                b.Health = bHealth; b.Score = bScore; b.Ammo = bAmmo;

                if (fresh)
                {
                    b.Prev.Clear(); b.Prev.AddRange(segs);
                    b.FPrev = f; b.UPrev = u;
                }
                else
                {
                    b.Prev.Clear(); b.Prev.AddRange(b.Cur);
                    b.FPrev = b.FCur; b.UPrev = b.UCur;
                }
                b.Cur.Clear(); b.Cur.AddRange(segs);
                b.FCur = f; b.UCur = u;
            }

            // FIX HUD: прокидываем данные своего места
            if (_bots.TryGetValue(OwnBotId, out var me))
            {
                MyDead = false;
                MyScore = me.Score; MyHealth = me.Health;
                MyShield = me.Shield; MyBoost = me.Boost; MyAmmo = me.Ammo;

                //System.Diagnostics.Trace.WriteLine(
                //   $"[GROW] тик={tick} мой бот: длина={me.Cur.Count} отрисовано={me.Rendered} очков={me.Score}");
            }

            // ── еда и объекты: статичные списки, ставим сразу ──
            // FIX APPLY-DIAG 2: какая именно секция съедает прокси-время
            double qx1 = sw.Elapsed.TotalMilliseconds;
            ApplyCrystalSection(r);
            double tCry = sw.Elapsed.TotalMilliseconds - qx1;

            double qx2 = sw.Elapsed.TotalMilliseconds;
            ApplyList(r, _p.ClearMines,
                (i, q) => _p.AddMineAt(i, q.X, q.Y, q.Z, _t.SegmentRadius), ref _mines);
            double tMines = sw.Elapsed.TotalMilliseconds - qx2;

            double qx3 = sw.Elapsed.TotalMilliseconds;
            ApplyList(r, _p.ClearSuperCrystals,
                (i, q) => _p.AddSuperCrystalAt(q.X, q.Y, q.Z, _t.SuperRadius), ref _supers);
            double tSup = sw.Elapsed.TotalMilliseconds - qx3;

            double qx4 = sw.Elapsed.TotalMilliseconds;
            ApplyList(r, _p.RemoveShield,
                (i, q) => _p.AddShieldAt(q.X, q.Y, q.Z, _t.ShellRadius), ref _shields);
            ApplyList(r, _p.RemoveBoost,
                (i, q) => _p.AddBoostAt(q.X, q.Y, q.Z, _t.ShellRadius), ref _boosts);
            ApplyList(r, _p.RemoveWeapon,
                (i, q) => _p.AddWeaponAt(q.X, q.Y, q.Z, _t.PickupSize), ref _weapons);
            double tMisc = sw.Elapsed.TotalMilliseconds - qx4;

            proxyMs += sw.Elapsed.TotalMilliseconds - qx1;

            if (tCry + tMines + tSup + tMisc > 3.0)
                System.Diagnostics.Trace.WriteLine(
                    $"[ApplySec] крист={tCry:F1} | мины={tMines:F1} | супер={tSup:F1} | прочее={tMisc:F1} мс");


            // ── снаряды: читаем в буферы, движение — в TickRender ──
            int projCount = r.GetInt();
            var projPos = new List<Pnt>(projCount);
            var projDir = new List<Pnt>(projCount);
            for (int i = 0; i < projCount; i++) { projPos.Add(ReadPoint(r)); projDir.Add(ReadByteVec(r)); }
            if (projCount != _projCountPrev)
            {
                // FIX APPLY-DIAG: перестройка снарядов в прокси — редкая, но тяжёлая
                double ts2 = sw.Elapsed.TotalMilliseconds;
                _p.ClearProjectiles();
                for (int i = 0; i < projCount; i++)
                    _p.AddProjectileAt(i, projPos[i].X, projPos[i].Y, projPos[i].Z,
                                       projDir[i].X, projDir[i].Y, projDir[i].Z, _t.ProjectileSize);
                proxyMs += sw.Elapsed.TotalMilliseconds - ts2;
            }
            _projCountPrev = projCount;
            _projPosPrev.Clear(); _projPosPrev.AddRange(_projPosCur);
            _projPosCur.Clear(); _projPosCur.AddRange(projPos);
            _projDirCur.Clear(); _projDirCur.AddRange(projDir);

            // ── лабиринт: точки пути, направление кольца = касательная ──
            bool labOpen = r.GetByte() == 1;
            var rings = new List<(Pnt pos, Pnt dir)>();
            if (labOpen)
            {
                bool labChanged = r.GetByte() == 1;
                if (labChanged || !_labBuilt)
                {
                    int labN = r.GetInt();
                    var pts = new List<Pnt>(labN);
                    for (int i = 0; i < labN; i++) pts.Add(ReadPoint(r));
                    for (int i = 0; i < labN; i++)
                    {
                        Pnt a = pts[i];
                        Pnt b = i + 1 < labN ? pts[i + 1] : pts[i - 1];
                        double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
                        if (i + 1 >= labN) { dx = -dx; dy = -dy; dz = -dz; }
                        double len2 = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        rings.Add(len2 > 1e-9
                            ? (a, new Pnt(dx / len2, dy / len2, dz / len2))
                            : (a, new Pnt(0, 1, 0)));
                    }
                }
            }
            if (!labOpen && _labBuilt)
            {
                // FIX APPLY-DIAG: закрытие лабиринта
                double ts3 = sw.Elapsed.TotalMilliseconds;
                _p.CloseLabyrinth();
                proxyMs += sw.Elapsed.TotalMilliseconds - ts3;
                _labBuilt = false; _labRingsPrev = -1;
            }
            if (labOpen && (!_labBuilt || rings.Count != _labRingsPrev))
            {
                // FIX APPLY-DIAG: постройка лабиринта — редкая, но тяжёлая
                double ts4 = sw.Elapsed.TotalMilliseconds;
                _p.BeginLabyrinth(rings.Count);
                for (int i = 0; i < rings.Count; i++)
                {
                    var (q, d) = rings[i];
                    _p.AddLabRing(i, q.X, q.Y, q.Z, d.X, d.Y, d.Z);
                }
                _p.FinishLabyrinth();
                proxyMs += sw.Elapsed.TotalMilliseconds - ts4;
                _labBuilt = true; _labRingsPrev = rings.Count;
            }

            // ── FIX ATTACK: читаем выстрелы за тик и проверяем «в меня стреляют» ──
            int atkN = r.GetInt();
            bool underAttack = false;
            if (_bots.TryGetValue(OwnBotId, out var ownAtk) && ownAtk.Cur.Count > 0)
            {
                double hx = ownAtk.Cur[0].X, hy = ownAtk.Cur[0].Y, hz = ownAtk.Cur[0].Z;
                for (int i = 0; i < atkN; i++)
                {
                    r.GetByte();                    // seat
                    var ad = ReadByteVec(r);
                    var af = ReadPoint(r);
                    double vx = hx - af.X, vy = hy - af.Y, vz = hz - af.Z;
                    double vl = Math.Sqrt(vx * vx + vy * vy + vz * vz);
                    if (vl < 1e-9) continue;
                    double dot = (ad.X * vx + ad.Y * vy + ad.Z * vz) / vl;
                    if (dot > 0.3 && !underAttack)
                    {
                        underAttack = true;
                        AttackFromX = af.X; AttackFromY = af.Y; AttackFromZ = af.Z;
                        AttackDirX = ad.X; AttackDirY = ad.Y; AttackDirZ = ad.Z;
                    }
                }
            }
            else
            {
                for (int i = 0; i < atkN; i++)
                { r.GetByte(); ReadByteVec(r); ReadPoint(r); }
            }
            MyUnderAttack = underAttack;

            _curSnapTimeMs = hostTime;
            _lastTick = tick;   // FIX v11: забытый апдейт — без него dTicks растёт бесконечно
            _clockInit = true;

            // первый снапшот: prev = cur — без скачка
            if (!_firstSnapDone)
            {
                _pPrev.AddRange(_pCur);
                _projPosPrev.AddRange(_projPosCur);
                _pFPrev = _pFCur; _pUPrev = _pUCur; _pPosPrev = _pPosCur;
                foreach (var kv in _bots)
                {
                    kv.Value.Prev.AddRange(kv.Value.Cur);
                    kv.Value.FPrev = kv.Value.FCur;
                    kv.Value.UPrev = kv.Value.UCur;
                }
                _firstSnapDone = true;
            }
            _hasSnap = true;
            _appliesN++;

            // FIX APPLY-DIAG: итог по применению. Печатаем только дорогие —
            // иначе зальём вывод мусором на здоровых тиках
            double totalMs = sw.Elapsed.TotalMilliseconds;
            if (totalMs > 5)
                System.Diagnostics.Trace.WriteLine(
                    $"[Apply] всего={totalMs:F1} | парс={parseMs:F1} | прокси={proxyMs:F1} | буферы={totalMs - parseMs - proxyMs:F1} мс");
        }

        // FIX CRYSTAL-DELTA: режимы секции — 0 нет изменений, 1 полный список,
        // 2 дельта (удалённые id + добавленные id с точками). Прокси
        // перестраивается только когда состав действительно изменился.
        // Формат зеркалит WriteCrystals на хосте — менять только синхронно!
        private readonly List<int> _crystalOrder = new();
        private readonly Dictionary<int, int> _crystalIdToIndex = new();

        // FIX CRYSTAL-GUARD: буферы для чтения полного списка — переиспользуемые,
        // без аллокаций на каждое применение
        private int[] _guardIds = new int[512];
        private Pnt[] _guardPts = new Pnt[512];

        private void ApplyCrystalSection(NetDataReader r)
        {
            byte mode = r.GetByte();

            //System.Diagnostics.Trace.WriteLine($"[Cryst] mode={mode}, count={_crystalOrder.Count}");

            if (mode == 0) return;

            if (mode == 1)
            {
                // Полный список: полный сброс + перестройка
                // FIX CRYSTAL-GUARD: хост повторяет полный список (страховка от
                // потерь). Повторная перестройка 200 форм — 26 мс на каждое
                // применение. Читаем список в буфер, сравниваем состав и позиции
                // с текущим состоянием: совпало — прокси не трогаем вовсе
                int n = r.GetInt();
                if (n > _guardIds.Length)
                {
                    _guardIds = new int[n];
                    _guardPts = new Pnt[n];
                }

                bool same = n == _crystalOrder.Count;
                for (int i = 0; i < n; i++)
                {
                    int id = r.GetInt();
                    var pos = ReadPoint(r);
                    _guardIds[i] = id;
                    _guardPts[i] = pos;

                    if (same)
                    {
                        if (!_crystalIdToIndex.TryGetValue(id, out int idx))
                            same = false;
                        else
                        {
                            var c = _crystalById[id];
                            if (c.X != pos.X || c.Y != pos.Y || c.Z != pos.Z)
                                same = false;
                        }
                    }
                }
                if (same) return;   // FIX CRYSTAL-GUARD: список не изменился — перестройка не нужна

                _crystalById.Clear();
                _crystalOrder.Clear();
                _crystalIdToIndex.Clear();
                _p.ClearCrystals();

                for (int i = 0; i < n; i++)
                {
                    int id = _guardIds[i];
                    var pos = _guardPts[i];
                    _crystalById[id] = pos;
                    _crystalOrder.Add(id);
                    _crystalIdToIndex[id] = i;
                    _p.AddCrystalAt(i, pos.X, pos.Y, pos.Z, _t.CrystalRadius);
                }
                return;
            }

            // Дельта: удалённые + добавленные
            int remN = r.GetInt();
            for (int i = 0; i < remN; i++)
            {
                int id = r.GetInt();
                if (!_crystalIdToIndex.TryGetValue(id, out int idx)) continue;

                _p.RemoveCrystalAt(idx);

                // Сдвигаем индексы всех, кто был после удалённого
                for (int k = idx + 1; k < _crystalOrder.Count; k++)
                    _crystalIdToIndex[_crystalOrder[k]] = k - 1;

                _crystalOrder.RemoveAt(idx);
                _crystalIdToIndex.Remove(id);
                _crystalById.Remove(id);
            }

            int addN = r.GetInt();
            for (int i = 0; i < addN; i++)
            {
                int id = r.GetInt();
                var pos = ReadPoint(r);

                if (_crystalIdToIndex.ContainsKey(id))
                {
                    // Уже есть — только позицию обновим (на случай, если хост
                    // переставил кристалл; сейчас не двигаются, но дельта может
                    // прислать id повторно). Прокси не трогаем — позиция в
                    // _crystalBase, её меняет только Clear+Add. Если реально
                    // сдвинулся — см. примечание ниже.
                    _crystalById[id] = pos;
                    continue;
                }

                int idx = _crystalOrder.Count;   // в конец
                _crystalOrder.Add(id);
                _crystalIdToIndex[id] = idx;
                _crystalById[id] = pos;
                _p.AddCrystalAt(idx, pos.X, pos.Y, pos.Z, _t.CrystalRadius);
            }
        }

        // Вызывается из OnFrame КАЖДЫЙ кадр: двигает сегменты, корабли и снаряды
        // между двумя последними снапшотами.
        public void TickRender()
        {
            if (!_hasSnap) return;
            long now = Environment.TickCount64;

            // FIX DIAG: молчаливый разрыв теперь кричит в лог — поток стоит,
            // а картинка заморожена
            if (_lastApplyArrMs > 0 && now - _lastApplyArrMs > 500 && now - _gapWarnLast > 2000 && !HostPaused)
            {
                System.Diagnostics.Trace.WriteLine(
                    $"[Net←] поток встал: {now - _lastApplyArrMs} мс без снапшотов");
                _gapWarnLast = now;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();   // DIAG

            // FIX CLOCK: альфа по игровым часам гостя, синхронизированным с хостом.
            // Скорость проигрывания теперь ровно та, что на хосте: дрожь доставки
            // (зазоры 1–102 мс) не растягивает и не сжимает интерполяцию.
            // Замирание на alpha=1, пока хост не тикнул, — честное поведение:
            // хост и сам не двигает мир между тиками. Потерянные тики покрыты
            // span (tickMsCur - tickMsPrev) — проигрываются на правильной
            // скорости без телепорта
            double frameDt = _lastRenderNow > 0 ? now - _lastRenderNow : 16.7;
            _lastRenderNow = now;

            // FIX PAUSE: пока хост на паузе — часы гостя не идут. Без этого гость
            // экстраполирует до капа и рисует ботам «полёт в стену», а при возврате
            // всё дёргается назад. При снятии паузы большой err в Apply даст
            // грубый перескок часов — скачок вернёт картинку в реальность
            if (HostPaused)
            {
                if (_hostMs > _tickMsCur) _hostMs = _tickMsCur;
                frameDt = 0;
            }

            _hostMs += frameDt;

            double span = Math.Max(1.0, _tickMsCur - _tickMsPrev);
            double alpha = (_hostMs - _tickMsPrev) / span;
            // FIX JITTER: до полпериода за новейшим снапшотом — линейная экстраполяция.
            // Lerp с alpha>1 продолжает движение по последней скорости — ровно то,
            // что хост делает между тиками, поэтому на прямых участках ошибка нулевая
            if (alpha > 1.5) alpha = 1.5;
            if (alpha < 0.0) alpha = 0.0;
            if (_hostMs > _tickMsCur + _tickPeriodMs * 0.5)
                _hostMs = _tickMsCur + _tickPeriodMs * 0.5;   // страховой кап часов            

            // FIX v4: датчик — «применено/с» это главный маркер:
            // если применений меньше ~14, Apply недодаёт снапшотов — виноват путь
            // доставки, а не интерполяция. FIX DIAG: флаг общий с [PERF] —
            // раньше второй блок проверял уже обновлённый _alphaLast и молчал
            bool logTick = now - _alphaLast > 1000;
            _alphaSum += alpha; _alphaN++;
            if (alpha > _alphaMax) _alphaMax = alpha;
            if (alpha < _alphaMin) _alphaMin = alpha;
            if (logTick)
            {
                System.Diagnostics.Trace.WriteLine(
                    $"[Alpha] сред={_alphaSum / _alphaN:F2} мин={_alphaMin:F2} макс={_alphaMax:F2} " +
                    $"кадров={_alphaN} применено={_appliesN} | период={_tickPeriodMs:F1} мс");
                // FIX DIAG: статистика пропущенных тиков за секунду —
                // каждый пропуск это потерянный снапшот (чанк) в канале
                System.Diagnostics.Trace.WriteLine(
                    $"[Miss] пропущено тиков={_missedTicksAcc} из {_appliesN} применений " +
                    $"(событий с пропуском: {_missedEvents})");
                _framesAcc = _alphaN;               // FIX DIAG: копия до сброса
                _missedTicksAcc = 0; _missedEvents = 0;
                _alphaSum = 0; _alphaN = 0; _alphaMax = -1e9; _alphaMin = 1e9;
                _appliesN = 0; _alphaLast = now;
            }

            // игрок-хост: тело + корабль
            int n = _pCur.Count;
            while (_playerRendered < n)
            { _p.AddSegment(0, 0, 0, _t.SegmentRadius, _playerRendered); _playerRendered++; }
            while (_playerRendered > n) { _playerRendered--; _p.RemoveSegment(_playerRendered); }

            for (int i = 0; i < n; i++)
            {
                var q = Lerp(i < _pPrev.Count ? _pPrev[i] : _pCur[i], _pCur[i], alpha);
                _p.MoveSegment(i, q.X, q.Y, q.Z);
            }

            var pos = Lerp(_pPosPrev, _pPosCur, alpha);
            var f = Norm(Lerp(_pFPrev, _pFCur, alpha));
            var u = Lerp(_pUPrev, _pUCur, alpha);
            _p.PlaceShip(pos.X, pos.Y, pos.Z, f.X, f.Y, f.Z, u.X, u.Y, u.Z, TimeSec());
            // Корабль заменяет голову: прячем ПОСЛЕ PlaceShip —
            // если прокси внутри возвращает видимость, порядок это гарантирует
            _p.HideSegment(0);
            _p.HideSegment(1);

            // FIX COCKPIT: режим кабины спрашиваем у прокси каждый кадр —
            // ни флагов, ни вызовов из view-слоя
            bool cockpit = false;
            try { cockpit = _p.IsCockpitView(); } catch { }

            // боты
            foreach (var kv in _bots)
            {
                var b = kv.Value;
                int idBase = 10000 + kv.Key * 512;

                while (b.Rendered < b.Cur.Count)
                { _p.AddSegment(0, 0, 0, _t.SegmentRadius, idBase + b.Rendered); b.Rendered++; }
                while (b.Rendered > b.Cur.Count) { b.Rendered--; _p.RemoveSegment(idBase + b.Rendered); }
                if (b.Rendered > 0) _p.HideSegment(idBase);
                if (b.Rendered > 1) _p.HideSegment(idBase + 1);

                // FIX HALO: ореолы щита/буста бота — из снапшота, как у хоста
                if (b.Shield != b.ShieldShown)
                {
                    b.ShieldShown = b.Shield;
                    _p.SetBotShipShield(kv.Key, b.Shield, GameConfig.Shield.ShipHaloRadius);
                }
                if (b.Boost != b.BoostShown)
                {
                    b.BoostShown = b.Boost;
                    _p.SetBotShipBoost(kv.Key, b.Boost, GameConfig.Boost.ShipHaloRadius);
                }

                for (int k = 0; k < b.Cur.Count; k++)
                {
                    var q = Lerp(k < b.Prev.Count ? b.Prev[k] : b.Cur[k], b.Cur[k], alpha);
                    _p.MoveSegment(idBase + k, q.X, q.Y, q.Z);
                }

                // ← FIX (временный откат): PlaceShip двигает единственную плеерскую
                // модель — если звать её и для игрока-хоста, и для своего бота,
                // цикл по ботам (он позже) перетаскивает модель на позицию бота,
                // и хост остаётся без корабля. Пока все корабли на стоковых моделях,
                // полноценное решение — отдельная сборка корабля гостю
                // FIX COCKPIT откат: у гостя нет отдельной кабины — модель корабля
                // СЛУЖИТ кабиной, парковка за сцену оставляла гостя без корабля.
                // Модель всегда стоит на голове, как у хоста
                if (b.Cur.Count > 0)
                {
                    var head = Lerp(b.Prev.Count > 0 ? b.Prev[0] : b.Cur[0], b.Cur[0], alpha);
                    // FIX ZERO-DIR-RESPAWN: свежий бот (после респавна) имеет Prev.Count==0
                    // и FPrev/UPrev==(0,0,0) — new BotBody. Lerp((0,0,0), FCur, alpha) при
                    // alpha==0 даёт нулевой вектор. Norm((0,0,0)) возвращает (0,0,0) (len<1e-9).
                    // PlaceBotShip получает нулевой forward/up → gp_Dir бросает в OCCT
                    // (Standard_ConstructionError) или ship получает вырожденный базис.
                    // Для свежего бота — брать FCur/UCur напрямую, без Lerp.
                    Pnt bfRaw, buRaw;
                    if (b.Prev.Count > 0)
                    {
                        bfRaw = Lerp(b.FPrev, b.FCur, alpha);
                        buRaw = Lerp(b.UPrev, b.UCur, alpha);
                    }
                    else
                    {
                        bfRaw = b.FCur;
                        buRaw = b.UCur;
                    }
                    var bf = Norm(bfRaw);
                    var bu = Norm(buRaw);
                    double dUp = bu.X * bf.X + bu.Y * bf.Y + bu.Z * bf.Z;
                    bu = Norm(new Pnt(bu.X - bf.X * dUp, bu.Y - bf.Y * dUp, bu.Z - bf.Z * dUp));
                    _p.PlaceBotShip(kv.Key, head.X, head.Y, head.Z, bf.X, bf.Y, bf.Z, bu.X, bu.Y, bu.Z);
                }
            }

            // снаряды
            for (int i = 0; i < _projPosCur.Count; i++)
            {
                var q = Lerp(i < _projPosPrev.Count ? _projPosPrev[i] : _projPosCur[i],
                             _projPosCur[i], alpha);
                _p.MoveProjectile(i, q.X, q.Y, q.Z);
            }

            // камера гостя — за головой своего бота, уже по интерполированным данным
            if (_bots.TryGetValue(OwnBotId, out var own) && own.Cur.Count > 0)   // FIX: была проверка own.Cur.Count > 0 без TryGetValue
            {
                var head = Lerp(own.Prev.Count > 0 ? own.Prev[0] : own.Cur[0], own.Cur[0], alpha);
                var of = Norm(Lerp(own.FPrev, own.FCur, alpha));
                var ou = Norm(Lerp(own.UPrev, own.UCur, alpha));
                double dUp = ou.X * of.X + ou.Y * of.Y + ou.Z * ou.Z;
                ou = Norm(new Pnt(ou.X - of.X * dUp, ou.Y - of.Y * dUp, ou.Z - of.Z * dUp));
                _p.FollowHead(OwnHeadSlot, snap: !_camSnapped);
                _p.SetOrientation(of.X, of.Y, of.Z, ou.X, ou.Y, ou.Z);
                _camSnapped = true;
            }

            // вращение кристаллов — по кадру, а не по снапшоту
            var swSpin = System.Diagnostics.Stopwatch.StartNew();   // DIAG
            double dt = _lastSpinMs == 0 ? 0 : Math.Min(0.1, (now - _lastSpinMs) / 1000.0);
            _lastSpinMs = now;
            _p.UpdateSpin(dt);
            _p.UpdateCrystalOrientations();
            swSpin.Stop();

            // DIAG: средняя стоимость кадра и его самой тяжёлой секции
            sw.Stop();
            _frameEma = _frameEma <= 0 ? sw.Elapsed.TotalMilliseconds
                                       : _frameEma * 0.9 + sw.Elapsed.TotalMilliseconds * 0.1;
            _spinEma = _spinEma <= 0 ? swSpin.Elapsed.TotalMilliseconds
                                     : _spinEma * 0.9 + swSpin.Elapsed.TotalMilliseconds * 0.1;
            if (logTick)
            {
                int frames = _framesAcc;   // FIX DIAG: значение из первого блока — там копия до сброса
                System.Diagnostics.Trace.WriteLine(
                    $"[PERF] кадров/с={frames} TickRender={_frameEma:F1} мс " +
                    $"| спин+ориентации={_spinEma:F1} мс");
                _missedTicksAcc = 0; _missedEvents = 0;
                _alphaSum = 0; _alphaN = 0; _alphaMax = -1e9; _alphaMin = 1e9;
                _appliesN = 0; _alphaLast = now;
            }
        }

        // FIX CROSSHAIR: точка мира, куда прилетит снаряд моего бота.
        // false — бот мёртв/ещё не спавнился
        public bool TryGetAimPoint(out double x, out double y, out double z)
        {
            x = y = z = 0;
            if (!_bots.TryGetValue(OwnBotId, out var own) || own.Cur.Count == 0) return false;
            var f = Norm(own.FCur);
            x = own.Cur[0].X + f.X * GameConfig.Weapon.AimDistance;
            y = own.Cur[0].Y + f.Y * GameConfig.Weapon.AimDistance;
            z = own.Cur[0].Z + f.Z * GameConfig.Weapon.AimDistance;
            return true;
        }

        // FIX: up больше не скачет между осями. Проекция мировой оси Z
        // на плоскость, перпендикулярную forward, меняется непрерывно при
        // любых разворотах; резервная ось Y — только при вырождении (полёт строго вертикально)
        private static Pnt DeriveUp(Pnt f)
        {
            double d = f.Z;                      // Z·f, мировая ось Z = (0,0,1)
            var up = new Pnt(-f.X * d, -f.Y * d, 1.0 - f.Z * d);
            double l = Math.Sqrt(up.X * up.X + up.Y * up.Y + up.Z * up.Z);
            if (l < 0.05) return new Pnt(0, 1, 0);   // строго вертикальный курс
            return new Pnt(up.X / l, up.Y / l, up.Z / l);
        }

        private static Pnt Lerp(Pnt a, Pnt b, double t)
            => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);

        private static Pnt Norm(Pnt v)
        {
            double l = Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
            return l > 1e-9 ? new Pnt(v.X / l, v.Y / l, v.Z / l) : v;
        }

        // FIX NET-SIZE: хост шлёт флаг «менялся ли список» перед списком.
        // 0 = не менялся — прокси уже актуален, читаем только флаг
        private void ApplyList(NetDataReader r, Action clear, Action<int, Pnt> add, ref List<Pnt>? prev)
        {
            if (r.GetByte() == 0) return;

            int n = r.GetInt();
            var pts = new List<Pnt>(n);
            for (int i = 0; i < n; i++) pts.Add(ReadPoint(r));

            bool same = prev != null && prev.Count == n;
            if (same)
            {
                for (int i = 0; i < n; i++)
                {
                    var a = prev![i];
                    var b = pts[i];
                    if (a.X != b.X || a.Y != b.Y || a.Z != b.Z) { same = false; break; }
                }
            }

            if (!same)
            {
                clear();
                for (int i = 0; i < n; i++) add(i, pts[i]);
                prev = pts;
            }
        }

        private List<Pnt> ReadBody(NetDataReader r)
        {
            int n = r.GetInt();
            var l = new List<Pnt>(n);
            for (int i = 0; i < n; i++) l.Add(ReadPoint(r));
            return l;
        }
        // Зеркало NetSnapshot.PutPoint: /10. Держим ту же шкалу, что хост
        private static Pnt ReadPoint(NetDataReader r)
        {
            short x = r.GetShort();
            short y = r.GetShort();
            short z = r.GetShort();
            return new(x / 10.0, y / 10.0, z / 10.0);
        }

        // FIX NET-ONE: зеркало NetSnapshot.PutB — квантование ×127, смещение 128
        private static Pnt ReadByteVec(NetDataReader r)
        {
            double x = (r.GetByte() - 128) / 127.0;
            double y = (r.GetByte() - 128) / 127.0;
            double z = (r.GetByte() - 128) / 127.0;
            return new(x, y, z);
        }

        private static Pnt ReadVec(NetDataReader r) => new(r.GetFloat(), r.GetFloat(), r.GetFloat());

        private double TimeSec() => (Environment.TickCount64 - _t0) / 1000.0;

        private readonly struct Pnt
        {
            public readonly double X, Y, Z;
            public Pnt(double x, double y, double z) { X = x; Y = y; Z = z; }
        }
    }
}