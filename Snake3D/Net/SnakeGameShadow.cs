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

        // FIX v9: период тика хоста приходит со снапшота; альфа считается
        // от фактического интервала доставки (_arrGapMs). Часы рендера
        // (_renderTimeMs/_prevSnapTimeMs) удалены — они вносили лаг и пилу
        private double _tickPeriodMs = 65.0;
        private double _curSnapTimeMs;          // игровое время хоста для HUD
        private bool _clockInit;
        private long _lastApplyArrMs;

        // FIX v10: растянутый интервал интерполяции — потерянные тики
        // (1–3 шт.) проигрываются сжато за один интервал доставки,
        // вместо телепорта. Телепорт остаётся только для реальных обрывов
        private double _spanMs;

        // FIX v6: реальный интервал прихода снапшотов (EMA) и счётчики перфа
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
            var r = new NetDataReader(data);          // ← FIX: разбор из стабильной копии

            int tick = r.GetInt();            // FIX v2: тик хоста сохраняем, а не выбрасываем
            float periodMs = r.GetFloat();   // FIX: период приходит с хоста, порядок чтения = порядку записи!
            byte flags = r.GetByte();
            if (periodMs > 10f && periodMs < 500f) _tickPeriodMs = periodMs;

            // FIX v4: отбраковка пакетов по номеру тика. Релей может переставить
            // порядок или продублировать пакет: откат состояний назад — это и есть
            // качели «мин=-0,5 → макс=1,5» из датчика. Большой скачок вниз — хост
            // перезапустился, сбрасываем часы целиком
            if (_clockInit && tick < _lastTick)
            {
                if (_lastTick - tick > 1000) _clockInit = false;   // рестарт хоста
                else return;                                       // устаревший пакет — в мусор
            }
            int dTicks = _clockInit ? tick - _lastTick : 1;

            // FIX v10: телепорт — только настоящий старт или длинный обрыв.
            // Потеря 1–3 тиков (чанк-потери) — не телепорт, а сжатое
            // воспроизведение: prev = старое cur, интервал растянут на число
            // пропущенных тиков. Движение между состояниями существует —
            // проигрываем его быстрее нормы, глазу незаметно
            bool fresh = !_clockInit || dTicks > 5;
            int miss = Math.Min(3, Math.Max(0, dTicks - 1));
            _spanMs = _tickPeriodMs * (1 + miss);

            // FIX DIAG: пропуски тиков копим для датчика — доля пропусков
            // прямо показывает, как часто рвётся чанк
            _missedTicksAcc += miss;
            if (miss > 0) _missedEvents++;

            // FIX v6: интервал прихода меряем по факту. Это единственная
            // честная метрика темпа: чанки доезжают пачками, декларация
            // хоста (65 мс) говорит о темпе генерации, а не доставки
            long nowMs = Environment.TickCount64;
            if (_lastArrWall > 0)
            {
                double gap = nowMs - _lastArrWall;
                if (gap > 1.0 && gap < 500.0)
                    _arrGapMs = _arrGapMs <= 0.0 ? gap : _arrGapMs * 0.85 + gap * 0.15;
            }
            _lastArrWall = nowMs;
            _lastApplyArrMs = nowMs;

            // ── игрок-хост: слот 0 = корабль ──
            var pSegs = ReadBody(r);
            var pF = ReadVec(r);
            var pU = ReadVec(r);
            var pPos = ReadPoint(r);
            byte hShield = r.GetByte(); byte hBoost = r.GetByte();
            int hHealth = r.GetInt(); int hScore = r.GetInt();
            int hAmmo = r.GetInt();   // FIX HUD: добавлено вместе с Put в NetSnapshot.Write 

            // FIX v8: после пропуска тиков prev = cur — мир встаёт ровно на
            // свежий снапшот за один кадр, без ползучего догоняния.
            // FIX v10: ветка срабатывает только при настоящих обрывах
            // (старт, рестарт хоста, >5 пропущенных тиков) — при потере
            // 1–3 тиков идёт нормальный путь prev = старое cur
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
            for (int n = 0; n < botCount; n++)
            {
                int id = r.GetByte();
                bool alive = r.GetByte() == 1;
                var segs = ReadBody(r);
                var f = ReadVec(r);
                var u = ReadVec(r);
                byte bShield = r.GetByte(); byte bBoost = r.GetByte();
                int bHealth = r.GetInt(); int bScore = r.GetInt();
                int bAmmo = r.GetInt();   // FIX HUD

                if (!alive)
                {
                    if (id == OwnBotId) { MyDead = true; MyHealth = 0; }   // FIX HUD: свой бот умер
                    if (_bots.TryGetValue(id, out var dead))
                    {
                        int baseSlot = 10000 + id * 512;
                        for (int k = 0; k < dead.Rendered; k++) _p.RemoveSegment(baseSlot + k);
                        _bots.Remove(id);
                    }
                    _p.PlaceBotShip(id, 0, -10000.0, 0, 0, 1, 0, 0, 0, 1);
                    continue;
                }

                if (!_bots.TryGetValue(id, out var b)) _bots[id] = b = new BotBody();
                b.Shield = bShield != 0; b.Boost = bBoost != 0;
                b.Health = bHealth; b.Score = bScore; b.Ammo = bAmmo;

                // FIX v8: как у игрока-хоста — свежий снапшот без скачка.
                // FIX v10: только при настоящих обрывах, см. комментарий выше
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

                // FIX DIAG: рост хвоста — длина из снапшота против отрисованных сегментов
                System.Diagnostics.Trace.WriteLine(
                   $"[GROW] тик={tick} мой бот: длина={me.Cur.Count} отрисовано={me.Rendered} очков={me.Score}");
            }

            // ── еда и объекты: статичные списки, ставим сразу ──
            ApplyList(r, _p.ClearCrystals,
                (i, q) => _p.AddCrystalAt(i, q.X, q.Y, q.Z, _t.CrystalRadius), ref _crystals);
            ApplyList(r, _p.ClearMines,
                (i, q) => _p.AddMineAt(i, q.X, q.Y, q.Z, _t.SegmentRadius), ref _mines);
            ApplyList(r, _p.ClearSuperCrystals,
                (i, q) => _p.AddSuperCrystalAt(q.X, q.Y, q.Z, _t.SuperRadius), ref _supers);
            ApplyList(r, _p.RemoveShield,
                (i, q) => _p.AddShieldAt(q.X, q.Y, q.Z, _t.ShellRadius), ref _shields);
            ApplyList(r, _p.RemoveBoost,
                (i, q) => _p.AddBoostAt(q.X, q.Y, q.Z, _t.ShellRadius), ref _boosts);
            ApplyList(r, _p.RemoveWeapon,
                (i, q) => _p.AddWeaponAt(q.X, q.Y, q.Z, _t.PickupSize), ref _weapons);

            // ── снаряды: читаем в буферы, движение — в TickRender ──
            int projCount = r.GetInt();
            var projPos = new List<Pnt>(projCount);
            var projDir = new List<Pnt>(projCount);
            for (int i = 0; i < projCount; i++) { projPos.Add(ReadPoint(r)); projDir.Add(ReadVec(r)); }
            if (projCount != _projCountPrev)
            {
                _p.ClearProjectiles();
                for (int i = 0; i < projCount; i++)
                    _p.AddProjectileAt(i, projPos[i].X, projPos[i].Y, projPos[i].Z,
                                       projDir[i].X, projDir[i].Y, projDir[i].Z, _t.ProjectileSize);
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
                bool labChanged = r.GetByte() == 1;   // читаем флаг хоста

                if (labChanged || !_labBuilt)          // точки есть только когда менялся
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
                        double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        rings.Add(len > 1e-9
                            ? (a, new Pnt(dx / len, dy / len, dz / len))
                            : (a, new Pnt(0, 1, 0)));
                    }
                }
            }
            if (!labOpen && _labBuilt) { _p.CloseLabyrinth(); _labBuilt = false; _labRingsPrev = -1; }
            if (labOpen && (!_labBuilt || rings.Count != _labRingsPrev))
            {
                _p.BeginLabyrinth(rings.Count);
                for (int i = 0; i < rings.Count; i++)
                {
                    var (q, d) = rings[i];
                    _p.AddLabRing(i, q.X, q.Y, q.Z, d.X, d.Y, d.Z);
                }
                _p.FinishLabyrinth();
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
                    int seat = r.GetByte();
                    var ad = ReadVec(r);
                    var af = ReadPoint(r);
                    // фильтр «в меня стреляют»: выстрел грубо в мою сторону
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
                // бот ещё не спавнился — список всё равно нужно дочитать
                for (int i = 0; i < atkN; i++)
                { r.GetByte(); ReadVec(r); ReadPoint(r); }
            }
            MyUnderAttack = underAttack;

            // ── тайминг снапшотов ──
            // FIX v9: часы рендера больше не нужны — альфа считается от времени
            // прихода в TickRender и непрерывна ПО ПОСТРОЕНИЮ: на приходе
            // позиция рендера = старое cur = новое prev, скачка нет ни при
            // какой неровности доставки. Осталась только метка игрового
            // времени хоста для HUD
            _curSnapTimeMs = tick * _tickPeriodMs;
            _lastTick = tick;   // FIX v11: забытый апдейт — без него dTicks растёт
                                // бесконечно, каждый снапшот считался fresh
                                // (телепортом) и интерполяция не работала вовсе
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
            _appliesN++;   // FIX v4: датчик применений в секунду — ключевой            
        }

        // Вызывается из OnFrame КАЖДЫЙ кадр: двигает сегменты, корабли и снаряды
        // между двумя последними снапшотами.
        public void TickRender()
        {
            if (!_hasSnap) return;
            long now = Environment.TickCount64;

            // FIX DIAG: молчаливый разрыв теперь кричит в лог — поток стоит,
            // а картинка заморожена (альфа упёрлась в потолок)
            if (_lastApplyArrMs > 0 && now - _lastApplyArrMs > 500 && now - _gapWarnLast > 2000)
            {
                System.Diagnostics.Trace.WriteLine(
                    $"[Net←] поток встал: {now - _lastApplyArrMs} мс без снапшотов");
                _gapWarnLast = now;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();   // DIAG

            // FIX v9: альфа = доля интервала доставки, прошедшая с прихода
            // свежего снапшота. База 0 (не 0,5!): рендер идёт строго между
            // двумя последними снапшотами, на приходе позиция непрерывна —
            // старое cur и есть новое prev. Потолок 1.25 — запас на джиттер,
            // ниже нуля не опускаемся — рывков назад нет по построению.
            // FIX v10: интервал растягивается на пропущенные тики — потеря
            // 1–3 снапшотов проигрывается сжато, а не телепортом
            double span = Math.Max(30.0, _spanMs > 0 ? _spanMs : (_arrGapMs > 0 ? _arrGapMs : _tickPeriodMs));
            double sinceArr = now - _lastApplyArrMs;
            double alpha = Math.Max(0.0, Math.Min(1.25, sinceArr / span));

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
                    var bf = Norm(Lerp(b.FPrev, b.FCur, alpha));
                    var bu = Norm(Lerp(b.UPrev, b.UCur, alpha));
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
        private static Pnt ReadVec(NetDataReader r) => new(r.GetFloat(), r.GetFloat(), r.GetFloat());

        private double TimeSec() => (Environment.TickCount64 - _t0) / 1000.0;

        private readonly struct Pnt
        {
            public readonly double X, Y, Z;
            public Pnt(double x, double y, double z) { X = x; Y = y; Z = z; }
        }
    }
}