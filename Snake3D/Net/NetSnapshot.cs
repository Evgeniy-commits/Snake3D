using LiteNetLib.Utils;

namespace Snake3D.Net
{
    public static class NetSnapshot
    {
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

            // ── объекты арены ──
            WritePoints(w, g.Crystals);
            WritePoints(w, g.Mines);
            WritePoints(w, g.SuperCrystals);
            WritePoints(w, g.Shields);
            WritePoints(w, g.Boosts);
            WritePoints(w, g.WeaponPickups);

            // ── снаряды: через публичные доступы ──
            w.Put(g.ProjectileCount);
            for (int i = 0; i < g.ProjectileCount; i++)
            {
                PutPoint(w, g.GetProjectilePos(i));
                PutVec(w, g.GetProjectileDir(i));
            }

            // ── лабиринт: только точки пути ──
            w.Put((byte)(g.LabOpen ? 1 : 0));
            if (g.LabOpen) WritePoints(w, g.LabPath);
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
        static void PutPoint(NetDataWriter w, Point3D p)
        { w.Put((float)p.X); w.Put((float)p.Y); w.Put((float)p.Z); }
        static void PutVec(NetDataWriter w, Vector3D v)
        { w.Put((float)v.X); w.Put((float)v.Y); w.Put((float)v.Z); }
    }
}