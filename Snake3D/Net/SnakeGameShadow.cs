using System;
using System.Collections.Generic;
using LiteNetLib.Utils;
using Snake3DViewer;

namespace Snake3D.Net
{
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

        private int _playerPrev = -1;
        private readonly Dictionary<int, int> _botPrev = new();

        private int _crystals = -1, _mines = -1, _supers = -1,
                    _shields = -1, _boosts = -1, _weapons = -1, _projPrev = -1;
        private bool _labBuilt;
        private int _labRingsPrev = -1;

        private int OwnBotId => _seat - 1;
        private int OwnHeadSlot => 10000 + OwnBotId * 512;

        public SnakeGameShadow(SnakeSceneProxy proxy, int seat, Tuning tune)
        { _p = proxy; _seat = seat; _t = tune; }

        public void Apply(NetDataReader r)
        {
            r.GetInt();                       // tick
            byte flags = r.GetByte();

            // ── игрок-хост: слот 0 = корабль ──
            var pSegs = ReadBody(r);
            var pF = ReadVec(r);
            var pU = ReadVec(r);
            var pPos = ReadPoint(r);
            r.GetByte(); r.GetByte(); r.GetInt(); r.GetInt();  // shield/boost/health/score

            SyncIndexed(_playerPrev, pSegs,
                i => _p.AddSegment(pSegs[i].X, pSegs[i].Y, pSegs[i].Z, _t.SegmentRadius, i),
                v => _playerPrev = v);
            for (int i = 0; i < pSegs.Count; i++)
                _p.MoveSegment(i, pSegs[i].X, pSegs[i].Y, pSegs[i].Z);
            _p.HideSegment(0);
            _p.HideSegment(1);

            _p.PlaceShip(pPos.X, pPos.Y, pPos.Z,
                         pF.X, pF.Y, pF.Z, pU.X, pU.Y, pU.Z, TimeSec());

            // ── боты ──
            Pnt ownPos = default, ownF = new Pnt(0, 1, 0), ownU = new Pnt(0, 0, 1);
            bool ownKnown = false;

            int botCount = r.GetInt();
            for (int n = 0; n < botCount; n++)
            {
                int id = r.GetByte();
                bool alive = r.GetByte() == 1;
                var segs = ReadBody(r);
                var f = ReadVec(r);
                r.GetByte(); r.GetByte(); r.GetInt(); r.GetInt();  // shield/boost/health/score

                if (!alive)
                {
                    if (_botPrev.TryGetValue(id, out int dead))
                    {
                        int baseSlot = 10000 + id * 512;
                        for (int k = 0; k < dead; k++) _p.RemoveSegment(baseSlot + k);
                        _botPrev.Remove(id);
                    }
                    continue;
                }

                int idBase = 10000 + id * 512;
                bool had = _botPrev.TryGetValue(id, out int prevLen);

                if (!had || prevLen != segs.Count)
                {
                    if (had)
                        for (int k = 0; k < prevLen; k++) _p.RemoveSegment(idBase + k);
                    for (int k = 0; k < segs.Count; k++)
                        _p.AddSegment(segs[k].X, segs[k].Y, segs[k].Z, _t.SegmentRadius, idBase + k);
                    _p.HideSegment(idBase);
                    if (segs.Count > 1) _p.HideSegment(idBase + 1);
                    _botPrev[id] = segs.Count;
                }
                else
                    for (int k = 0; k < segs.Count; k++)
                        _p.MoveSegment(idBase + k, segs[k].X, segs[k].Y, segs[k].Z);

                // Позиция корабля бота = его голова (первый сегмент);
                // up выводим из forward — настоящий up бота в снапшот не едет
                if (segs.Count > 0)
                {
                    var pos = segs[0];
                    var up = DeriveUp(f);
                    _p.PlaceBotShip(id, pos.X, pos.Y, pos.Z,
                                    f.X, f.Y, f.Z, up.X, up.Y, up.Z);
                }

                if (id == OwnBotId && segs.Count > 0)
                {
                    ownPos = segs[0]; ownF = f; ownU = DeriveUp(f);
                    ownKnown = true;
                }
            }

            // ── еда и объекты ──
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

            // ── снаряды ──
            int projCount = r.GetInt();
            if (projCount != _projPrev)
            {
                _p.ClearProjectiles();
                for (int i = 0; i < projCount; i++)
                {
                    var q = ReadPoint(r); var d = ReadVec(r);
                    _p.AddProjectileAt(i, q.X, q.Y, q.Z, d.X, d.Y, d.Z, _t.ProjectileSize);
                }
                _projPrev = projCount;
            }
            else
                for (int i = 0; i < projCount; i++)
                {
                    var q = ReadPoint(r); ReadVec(r);
                    _p.MoveProjectile(i, q.X, q.Y, q.Z);
                }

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

            // ── вид гостя ──
            if (ownKnown)
            {
                System.Diagnostics.Trace.WriteLine(
                        $"[Shadow] seat={_seat}, бот={OwnBotId}, голова=({ownPos.X:F0};{ownPos.Y:F0};{ownPos.Z:F0})");
                _p.SetOrientation(ownF.X, ownF.Y, ownF.Z, ownU.X, ownU.Y, ownU.Z);
                _p.FollowHead(OwnHeadSlot, snap: !_camSnapped);
                _camSnapped = true;
            }

            long now = Environment.TickCount64;
            double dt = _lastSpinMs == 0 ? 0 : Math.Min(0.1, (now - _lastSpinMs) / 1000.0);
            _lastSpinMs = now;
            _p.UpdateSpin(dt);
            _p.UpdateCrystalOrientations();            
        }

        // up из forward: вертикальный курс — вертикаль из Y, иначе из Z.
        // Стандартный выбор прокси (блок 6) — повторяем его же правило
        private static Pnt DeriveUp(Pnt f)
        {
            if (Math.Abs(f.Z) > 0.999) return new Pnt(0, 1, 0);
            return new Pnt(0, 0, 1);
        }

        private void SyncIndexed(int prev, List<Pnt> segs, Action<int> add, Action<int> setPrev)
        {
            if (prev < 0) { for (int i = 0; i < segs.Count; i++) add(i); setPrev(segs.Count); return; }
            for (int i = prev; i < segs.Count; i++) add(i);
            for (int i = segs.Count; i < prev; i++) _p.RemoveSegment(i);
            setPrev(segs.Count);
        }

        private void ApplyList(NetDataReader r, Action clear, Action<int, Pnt> add, ref int last)
        {
            int n = r.GetInt();
            var pts = new List<Pnt>(n);
            for (int i = 0; i < n; i++) pts.Add(ReadPoint(r));
            if (n != last) { clear(); for (int i = 0; i < n; i++) add(i, pts[i]); last = n; }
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