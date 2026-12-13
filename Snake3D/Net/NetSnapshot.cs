using LiteNetLib.Utils;
using System.Collections.Generic;

namespace Snake3D.Net
{
    public static class NetSnapshot
    {
        // FIX NET-SIZE: точка 12 байт → 6. Шкала 100 = точность 0,01 юнита.
        // ВАЖНО: диапазон short — ±327.67 юнита. Если арена крупнее —
        // уменьшите SCALE до 10 (точность 0,1). Обе стороны меняются синхронно
        private const double SCALE = 10.0;

        // FIX NET-SIZE: статичные списки шлём только при изменении.
        // После изменения дублируем 3 тика — переживаем потерю чанка
        static readonly Dictionary<string, List<Point3D>> _prevLists = new();
        static readonly Dictionary<string, int> _resend = new();

        // FIX ATTACK: выстрелы за тик — гости подсвечивают направление атаки.
        // victimSeat: 0 = по всем гостям, N = конкретное место
        public struct AttackEvent { public byte VictimSeat; public Vector3D Dir; public Point3D From; }
        static readonly List<AttackEvent> _attacks = new();

        public static void ReportAttack(int victimSeat, Vector3D dir, Point3D from)
        {
            if (_attacks.Count >= 16) return;   // пачка выстрелов — ограничиваем
            _attacks.Add(new AttackEvent { VictimSeat = (byte)victimSeat, Dir = dir, From = from });
        }

        // Вызывать при новом госте в комнате: свежеподключённый не видел
        // прошлых состояний — иначе «0 = не менялся» оставит его без арены
        public static void ResetStaticCache()
        {
            _prevLists.Clear();
            _resend.Clear();
        }

        public static void Write(NetDataWriter w, SnakeGame g, int tick)
        {
            w.Put(NetTags.SNAPSHOT);
            w.Put(tick);
            w.Put((float)g.LogicInterval);
            w.Put((byte)((g.IsRunning ? 1 : 0) | (g.IsPaused ? 2 : 0)));

            // ── игрок-хост ──
            WriteBody(w, g.PlayerSegments);
            PutVec(w, g.Forward);
            PutVec(w, g.Up);
            PutPoint(w, g.Head);
            w.Put((byte)(g.ProtectionActive ? 1 : 0));
            w.Put((byte)(g.BoostActive ? 1 : 0));
            w.Put((int)g.Health);
            w.Put((int)g.Score);
            w.Put((int)g.Ammo);

            // ── боты ──
            w.Put(g.Bots.Count);
            foreach (var b in g.Bots)
            {
                w.Put((byte)b.Id);
                w.Put((byte)(b.IsAlive ? 1 : 0));
                WriteBody(w, b.Segments);
                PutVec(w, b.Forward);
                PutVec(w, b.Up);
                w.Put((byte)(b.ShieldActive ? 1 : 0));
                w.Put((byte)(b.BoostActive ? 1 : 0));
                w.Put((int)b.Health);
                w.Put((int)b.Score);
                w.Put((int)b.Ammo);
            }

            // ── объекты арены: только изменившиеся ──
            WriteList(w, "crystals", g.Crystals);
            WriteList(w, "mines", g.Mines);
            WriteList(w, "supers", g.SuperCrystals);
            WriteList(w, "shields", g.Shields);
            WriteList(w, "boosts", g.Boosts);
            WriteList(w, "weapons", g.WeaponPickups);

            // ── снаряды: через публичные доступы ──
            w.Put(g.ProjectileCount);
            for (int i = 0; i < g.ProjectileCount; i++)
            {
                PutPoint(w, g.GetProjectilePos(i));
                PutVec(w, g.GetProjectileDir(i));
            }

            // ── лабиринт: только точки пути, только изменившиеся ──
            w.Put((byte)(g.LabOpen ? 1 : 0));
            if (g.LabOpen) WriteList(w, "labpath", g.LabPath);

            // ── FIX ATTACK: выстрелы за тик, в самом конце пакета ──
            w.Put(_attacks.Count);
            foreach (var a in _attacks)
            {
                w.Put(a.VictimSeat);
                PutVec(w, a.Dir);
                PutPoint(w, a.From);
            }
            _attacks.Clear();   // накопитель за тик: следующий тик — с чистого
        }

        static void WriteBody(NetDataWriter w, System.Collections.Generic.IReadOnlyList<Point3D> segs)
        {
            w.Put(segs.Count);
            foreach (var s in segs) PutPoint(w, s);
        }
        static void WritePoints(NetDataWriter w, System.Collections.Generic.IReadOnlyList<Point3D> list)
        {
            w.Put(list.Count);
            foreach (var p in list) PutPoint(w, p);
        }

        static void WriteList(NetDataWriter w, string key, IReadOnlyList<Point3D> list)
        {
            bool same = _prevLists.TryGetValue(key, out var prev) &&
                        prev.Count == list.Count &&
                        SamePoints(prev, list);

            // Повтор после изменения: переживаем потерю чанка с флагом 1
            if (same && _resend.TryGetValue(key, out int left) && left > 0)
            {
                _resend[key] = left - 1;
                same = false;
            }

            if (same)
            {
                w.Put((byte)0);                    // не менялся — только флаг
            }
            else
            {
                _prevLists[key] = new List<Point3D>(list);
                _resend[key] = 3;
                w.Put((byte)1);
                WritePoints(w, list);              // полный список — прежний формат после флага
            }
        }

        static bool SamePoints(List<Point3D> a, IReadOnlyList<Point3D> b)
        {
            for (int i = 0; i < a.Count; i++)
                if (a[i].X != b[i].X || a[i].Y != b[i].Y || a[i].Z != b[i].Z) return false;
            return true;
        }

        // FIX NET-SIZE: точка 12 байт → 6 (3 × short, шкала 100)
        static void PutPoint(NetDataWriter w, Point3D p)
        {
            w.Put((short)Math.Clamp(Math.Round(p.X * SCALE), short.MinValue, short.MaxValue));
            w.Put((short)Math.Clamp(Math.Round(p.Y * SCALE), short.MinValue, short.MaxValue));
            w.Put((short)Math.Clamp(Math.Round(p.Z * SCALE), short.MinValue, short.MaxValue));
        }

        // FIX NET-SIZE: векторы ориентации остаются float — точность нужна
        static void PutVec(NetDataWriter w, Vector3D v)
        { w.Put((float)v.X); w.Put((float)v.Y); w.Put((float)v.Z); }
    }
}