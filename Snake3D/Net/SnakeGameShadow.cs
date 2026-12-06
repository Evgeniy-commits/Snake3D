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
        //private long _localMinusHost;   // локальные часы − игровое время хоста
        //private bool _offsetInit;

        //Датчик Альфы
        private double _alphaSum, _alphaMax = -1e9, _alphaMin = 1e9;
        private int _alphaN, _appliesN;
        private long _alphaLast;

        // FIX v3: фактический период тика хоста. Прежняя жёсткая цифра 50 мс
        // врала: хост тикает ~15 раз в секунду, дрейф 16 мс/снапшот загонял альфу
        // в потолок 1.5 — рендер замирал на экстраполяции и прыгал на приходе
        //private double _tickPeriodMs = 50.0;
        //private int _periodSamples;
        private long _lastArrMs;

        // FIX v4: рендер-часы. Часы бегут локальным кадром, каждый снапшот
        // мягко (10%) подтягивает их к своему игровому времени. Джиттер сети
        // больше не доезжает до картинки целиком
        private double _tickPeriodMs = 65.0;
        private int _periodSamples;
        private double _renderTimeMs;
        private double _prevSnapTimeMs, _curSnapTimeMs;
        private bool _clockInit;
        private long _lastRenderNow, _lastApplyArrMs;

        // FIX HUD: состояние моего места для гостевого HUD. Заполняется в Apply
        public int MyScore;
        public int MyHealth = 5;          // 5 = GameConfig.Health.MaxHits (тут 5 константой — чтобы не тянуть GameConfig)
        public bool MyShield, MyBoost;
        public int MyAmmo;
        public bool MyDead;               // свой бот уничтожен — ждём рестарт хоста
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

            // ── игрок-хост: слот 0 = корабль ──
            var pSegs = ReadBody(r);
            var pF = ReadVec(r);
            var pU = ReadVec(r);
            var pPos = ReadPoint(r);
            byte hShield = r.GetByte(); byte hBoost = r.GetByte();
            int hHealth = r.GetInt(); int hScore = r.GetInt();
            int hAmmo = r.GetInt();   // FIX HUD: добавлено вместе с Put в NetSnapshot.Write 

            _pPrev.Clear(); _pPrev.AddRange(_pCur);
            _pCur.Clear(); _pCur.AddRange(pSegs);
            _pFPrev = _pFCur; _pFCur = pF;
            _pUPrev = _pUCur; _pUCur = pU;
            _pPosPrev = _pPosCur; _pPosCur = pPos;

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
                b.Prev.Clear(); b.Prev.AddRange(b.Cur);
                b.Cur.Clear(); b.Cur.AddRange(segs);
                b.FPrev = b.FCur; b.FCur = f;
                b.UPrev = b.UCur; b.UCur = u;
            }

            // FIX HUD: прокидываем данные своего места
            if (_bots.TryGetValue(OwnBotId, out var me))
            {
                MyDead = false;
                MyScore = me.Score; MyHealth = me.Health;
                MyShield = me.Shield; MyBoost = me.Boost; MyAmmo = me.Ammo;

                // FIX DIAG: рост хвоста — длина из снапшота против отрисованных сегментов
                System.Diagnostics.Trace.WriteLine(
                    $"[GROW] тик={tick} мой бот: длина={me.Cur.Count} отрисовано={me.Rendered}");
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

            // ── тайминг снапшотов ──
            // ← FIX v5: период приходит с хоста (см. разбор протокола), измерять
            // его по времени прихода бессмысленно — пакеты доезжают пачками
            _prevSnapTimeMs = _clockInit ? _curSnapTimeMs : _curSnapTimeMs - _tickPeriodMs;
            _curSnapTimeMs = tick * _tickPeriodMs;

            if (!_clockInit)
                _renderTimeMs = _curSnapTimeMs - 0.5 * _tickPeriodMs;
            else
            {
                double target = _curSnapTimeMs - 0.5 * _tickPeriodMs;
                double err = _renderTimeMs - target;
                if (Math.Abs(err) > 250.0) _renderTimeMs = target;
                else _renderTimeMs -= err * 0.10;
            }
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

            // FIX v4: часы отображения бегут локальным кадром — движение гладко
            // по построению, снапшоты только корректируют темп. Никаких EMA
            // смещений и якорей по времени прихода
            double frameDtMs = _lastRenderNow == 0 ? 0 : (now - _lastRenderNow);
            if (frameDtMs < 0) frameDtMs = 0;
            if (frameDtMs > 100.0) frameDtMs = 100.0;   // после сна системы — без прыжка
            _lastRenderNow = now;
            _renderTimeMs += frameDtMs;

            // альфа = положение рендер-часов между двумя снапшотами
            double span = Math.Max(1.0, _curSnapTimeMs - _prevSnapTimeMs);
            double alpha = (_renderTimeMs - _prevSnapTimeMs) / span;
            alpha = Math.Max(-0.5, Math.Min(2.0, alpha));

            // FIX v4: датчик — теперь ещё и «применено/с», это главный маркер:
            // если применений меньше ~14, Apply недодаёт снапшотов — виноват путь
            // доставки, а не интерполяция
            _alphaSum += alpha; _alphaN++;
            if (alpha > _alphaMax) _alphaMax = alpha;
            if (alpha < _alphaMin) _alphaMin = alpha;
            if (now - _alphaLast > 1000)
            {
                System.Diagnostics.Trace.WriteLine(
                    $"[Alpha] сред={_alphaSum / _alphaN:F2} мин={_alphaMin:F2} макс={_alphaMax:F2} " +
                    $"кадров={_alphaN} применено={_appliesN} | период={_tickPeriodMs:F1} мс");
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
                double dUp = ou.X * of.X + ou.Y * of.Y + ou.Z * of.Z;
                ou = Norm(new Pnt(ou.X - of.X * dUp, ou.Y - of.Y * dUp, ou.Z - of.Z * dUp));
                _p.FollowHead(OwnHeadSlot, snap: !_camSnapped);
                _p.SetOrientation(of.X, of.Y, of.Z, ou.X, ou.Y, ou.Z);
                _camSnapped = true;
            }

            // вращение кристаллов — по кадру, а не по снапшоту
            double dt = _lastSpinMs == 0 ? 0 : Math.Min(0.1, (now - _lastSpinMs) / 1000.0);
            _lastSpinMs = now;
            _p.UpdateSpin(dt);
            _p.UpdateCrystalOrientations();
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

        private void ApplyList(NetDataReader r, Action clear, Action<int, Pnt> add, ref List<Pnt>? prev)
        {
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
        private static Pnt ReadPoint(NetDataReader r) => new(r.GetFloat(), r.GetFloat(), r.GetFloat());
        private static Pnt ReadVec(NetDataReader r) => new(r.GetFloat(), r.GetFloat(), r.GetFloat());

        private double TimeSec() => (Environment.TickCount64 - _t0) / 1000.0;

        private readonly struct Pnt
        {
            public readonly double X, Y, Z;
            public Pnt(double x, double y, double z) { X = x; Y = y; Z = z; }
        }
    }
}