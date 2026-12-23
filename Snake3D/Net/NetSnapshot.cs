using LiteNetLib.Utils;
using System.Collections.Generic;

namespace Snake3D.Net
{
    // FIX NET-ONE: снапшот v3 — цель «одна датаграмма на тик».
    // Раньше тик ехал тремя чанками и умирал при потере любого из двух
    // последних — при потерях канала 60% выживало ~6% тиков. Теперь:
    //   • тела ботов шлются по третям (ротация), в промежутках — только
    //     голова, тело гость сдвигает сам;
    //   • направления — по 3 байта вместо 12 (точности 1/127 достаточно);
    //   • HUD — байты/шорты вместо интов.
    // Если тик всё же не влез (например, обновился список кристаллов) —
    // срабатывает прежний чанк-фолбэк, он сохранён.
    public static class NetSnapshot
    {
        public const int MaxDatagram = 1016;   // порог: выше — чанк-фолбэк

        // FIX NET-SIZE: точка 12 байт → 6. Шкала 10 = точность 0,1 юнита.
        // ВАЖНО: диапазон short — ±3276,7 юнита. Обе стороны меняются синхронно
        private const double SCALE = 10.0;

        // ── FIX ATTACK: выстрелы за тик. Копятся через ReportAttack из SnakeGame
        // (сигнатура прежняя — вызовы менять не нужно), выгружаются в Snap
        // через DrainAttacks при сборке снапшота
        public struct AttackEvent { public byte VictimSeat; public Vector3D Dir; public Point3D From; }
        static readonly List<AttackEvent> _attacks = new();

        public static void ReportAttack(int victimSeat, Vector3D dir, Point3D from)
        {
            if (_attacks.Count >= 16) _attacks.RemoveAt(0);   // старейший — наружу, свежие ценнее
            _attacks.Add(new AttackEvent { VictimSeat = (byte)victimSeat, Dir = dir, From = from });
        }

        public static List<AttackEvent> DrainAttacks()
        {
            if (_attacks.Count == 0) return new List<AttackEvent>();
            var l = new List<AttackEvent>(_attacks);
            _attacks.Clear();
            return l;
        }

        // ── FIX NET-ONE: трекинг изменений списков — бывшая логика WriteList.
        // null = «не менялся, гость пропустит». После изменения список
        // дублируется ещё 3 тика — переживаем потерю одного пакета
        static readonly Dictionary<string, List<Point3D>> _prevLists = new();
        static readonly Dictionary<string, int> _resend = new();

        // ── FIX CRYSTAL-DELTA: реестр кристаллов с постоянными id.
        // Синхронизация по позиции: кристаллы не двигаются, новая точка =
        // спавн, исчезнувшая точка = съедено
        static readonly Dictionary<int, (double X, double Y, double Z)> _crystalCur = new();
        static Dictionary<int, (double X, double Y, double Z)> _crystalSent = new();
        static readonly Dictionary<(double X, double Y, double Z), int> _crystalPosId = new();
        static readonly HashSet<(double X, double Y, double Z)> _crystalSeen = new();
        static readonly List<(double X, double Y, double Z)> _crystalGone = new();
        static int _crystalNextId;
        static int _ticksSinceCrystalFull;

        // FIX CRYSTAL-RESEND: повтор последней дельты 3 тика — переживаем потерю
        // одного пакета. Дельта идемпотентна у гостя (повторное удаление/добавление
        // того же id безопасно), поэтому слепой повтор корректен
        static readonly List<int> _lastRem = new();
        static readonly List<(int Id, double X, double Y, double Z)> _lastAdd = new();
        static int _crystalResendLeft;

        // FIX CRYSTAL-JITTER: ключ позиции квантуется до той же шкалы,
        // что и сетевая точка (PutP, 0,1 юнита) — FP-джиттер ниже 0,05
        // больше не churn'ит реестр и не раздувает снапшот
        static double Q(double v) => Math.Round(v * 10.0) / 10.0;

        // Вызывать каждый тик в LogicTick на хосте — вместо TrackList("crystals", ...)
        public static void SyncCrystals(IReadOnlyList<Point3D> list)
        {
            _crystalSeen.Clear();
            foreach (var p in list)
            {
                var key = (Q(p.X), Q(p.Y), Q(p.Z));   // FIX CRYSTAL-JITTER
                if (!_crystalSeen.Add(key)) continue;          // дубли позиций пропускаем
                if (!_crystalPosId.TryGetValue(key, out int id))
                {
                    id = _crystalNextId++;
                    _crystalPosId[key] = id;
                    _crystalCur[id] = key;
                }
            }
            // исчезнувшие позиции — съеденные кристаллы
            _crystalGone.Clear();
            foreach (var kv in _crystalPosId)
                if (!_crystalSeen.Contains(kv.Key)) _crystalGone.Add(kv.Key);
            foreach (var key in _crystalGone)
            {
                _crystalCur.Remove(_crystalPosId[key]);
                _crystalPosId.Remove(key);
            }
        }

        public static double[]? TrackList(string key, IReadOnlyList<Point3D> list)
        {
            bool same = _prevLists.TryGetValue(key, out var prev) &&
                       prev.Count == list.Count && SamePoints(prev, list);

            if (same && _resend.TryGetValue(key, out int left) && left > 0)
            {
                _resend[key] = left - 1;   // повтор после изменения
                same = false;
            }

            if (same) return null;

            _prevLists[key] = new List<Point3D>(list);
            _resend[key] = 3;
            var arr = new double[list.Count * 3];
            for (int i = 0; i < list.Count; i++)
            {
                arr[i * 3] = list[i].X;
                arr[i * 3 + 1] = list[i].Y;
                arr[i * 3 + 2] = list[i].Z;
            }
            return arr;
        }

        static bool SamePoints(List<Point3D> a, IReadOnlyList<Point3D> b)
        {
            for (int i = 0; i < a.Count; i++)
                if (a[i].X != b[i].X || a[i].Y != b[i].Y || a[i].Z != b[i].Z) return false;
            return true;
        }

        // Вызывать при новом госте в комнате: свежеподключённый не видел
        // прошлых состояний — иначе «0 = не менялся» оставит его без арены.
        // Место вызова прежнее — сигнатура не изменилась
        public static void ResetStaticCache()
        {
            _prevLists.Clear();
            _resend.Clear();
            _attacks.Clear();
            _crystalSent.Clear();              // FIX CRYSTAL-DELTA: новый гость
            _ticksSinceCrystalFull = 0;        // получит полный список первым тиком
        }

        public sealed class Bot
        {
            public int Id;
            public bool Alive = true;
            public bool ForceFull;                            // свой бот гостя — полное тело каждый тик
            public double[] SegsXYZ = Array.Empty<double>();  // x,y,z подряд, мировые координаты
            public double FX, FY, FZ, UX, UY, UZ;
            public int Health = 5, Score, Ammo;
            public bool Shield, Boost;
        }

        // Данные одного снапшота — заполняется в LogicTick из состояния игры
        public sealed class Snap
        {
            public int Tick;
            public float PeriodMs = 65f;
            public int RotMod = 3;
            public double[] HostSegsXYZ = Array.Empty<double>();
            public double HostFX, HostFY, HostFZ, HostUX, HostUY, HostUZ;
            public double HostPX, HostPY, HostPZ;
            public int HostHealth = 5, HostScore, HostAmmo;
            public bool HostShield, HostBoost;
            public readonly List<Bot> Bots = new();

            // FIX CRYSTAL-DELTA: кристаллы теперь гоняются реестром SyncCrystals/
            // WriteCrystals — поле оставлено для совместимости, не используется
            // null = «список не менялся» — гость пропустит
            public double[]? Crystals, Mines, Supers, Shields, Boosts, Weapons;
            public double[] ProjPosXYZ = Array.Empty<double>();
            public double[] ProjDirXYZ = Array.Empty<double>();
            public bool LabOpen;
            public double[]? LabPts;                          // null = не менялся
            public readonly List<int> AtkSeat = new();
            public readonly List<double> AtkDirXYZ = new();
            public readonly List<double> AtkPosXYZ = new();
        }

        public static void Write(NetDataWriter w, Snap s)
        {
            w.Put(NetTags.SNAPSHOT);   // FIX: тег обязателен — его снимает
                                       // диспетчер NetworkClient перед SnapshotReceived
            w.Put(s.Tick);
            w.Put(s.PeriodMs);
            w.Put((byte)0);                        // flags — резерв
            w.Put((byte)Math.Max(1, s.RotMod));

            // ── игрок-хост ──
            WriteBody(w, s.HostSegsXYZ);
            PutP(w, s.HostPX, s.HostPY, s.HostPZ);
            PutB(w, s.HostFX, s.HostFY, s.HostFZ);
            PutB(w, s.HostUX, s.HostUY, s.HostUZ);
            w.Put((byte)((s.HostShield ? 1 : 0) | (s.HostBoost ? 2 : 0)));
            w.Put((byte)Math.Clamp(s.HostHealth, 0, 255));
            w.Put((short)Math.Clamp(s.HostScore, short.MinValue, short.MaxValue));
            w.Put((byte)Math.Clamp(s.HostAmmo, 0, 255));

            // ── боты: ротация полных тел ──
            w.Put(s.Bots.Count);
            int bucket = s.RotMod > 0 ? Math.Abs(s.Tick) % s.RotMod : 0;
            foreach (var b in s.Bots)
            {
                w.Put((byte)b.Id);
                w.Put((byte)(b.Alive ? 1 : 0));
                if (!b.Alive) continue;

                int len = b.SegsXYZ.Length / 3;
                bool full = b.ForceFull || len == 0 ||
                            (s.RotMod > 0 && b.Id % s.RotMod == bucket);
                w.Put((byte)(full ? 0 : 1));
                w.Put((byte)Math.Min(len, 255));
                if (full) WriteBody(w, b.SegsXYZ);
                else PutP(w, b.SegsXYZ[0], b.SegsXYZ[1], b.SegsXYZ[2]);   // только голова

                PutB(w, b.FX, b.FY, b.FZ);
                PutB(w, b.UX, b.UY, b.UZ);
                w.Put((byte)((b.Shield ? 1 : 0) | (b.Boost ? 2 : 0)));
                w.Put((byte)Math.Clamp(b.Health, 0, 255));
                w.Put((short)Math.Clamp(b.Score, short.MinValue, short.MaxValue));
                w.Put((byte)Math.Clamp(b.Ammo, 0, 255));
            }

            // ── списки (только при изменении) ──
            WriteCrystals(w);      // FIX CRYSTAL-DELTA: дельта вместо полного списка
            WriteList(w, s.Mines);
            WriteList(w, s.Supers);
            WriteList(w, s.Shields);
            WriteList(w, s.Boosts);
            WriteList(w, s.Weapons);

            // ── снаряды ──
            int pc = s.ProjPosXYZ.Length / 3;
            w.Put(pc);
            for (int i = 0; i < pc; i++)
            {
                PutP(w, s.ProjPosXYZ[i * 3], s.ProjPosXYZ[i * 3 + 1], s.ProjPosXYZ[i * 3 + 2]);
                PutB(w, s.ProjDirXYZ[i * 3], s.ProjDirXYZ[i * 3 + 1], s.ProjDirXYZ[i * 3 + 2]);
            }

            // ── лабиринт ──
            w.Put(s.LabOpen ? (byte)1 : (byte)0);
            if (s.LabOpen)
            {
                if (s.LabPts == null) w.Put((byte)0);
                else
                {
                    w.Put((byte)1);
                    int n = s.LabPts.Length / 3;
                    w.Put(n);
                    for (int i = 0; i < n; i++)
                        PutP(w, s.LabPts[i * 3], s.LabPts[i * 3 + 1], s.LabPts[i * 3 + 2]);
                }
            }

            // ── выстрелы ──
            int an = s.AtkSeat.Count;
            w.Put(an);
            for (int i = 0; i < an; i++)
            {
                w.Put(s.AtkSeat[i]);
                PutB(w, s.AtkDirXYZ[i * 3], s.AtkDirXYZ[i * 3 + 1], s.AtkDirXYZ[i * 3 + 2]);
                PutP(w, s.AtkPosXYZ[i * 3], s.AtkPosXYZ[i * 3 + 1], s.AtkPosXYZ[i * 3 + 2]);
            }
        }

        private static void WriteBody(NetDataWriter w, double[] xyz)
        {
            int n = xyz.Length / 3;
            w.Put(n);
            for (int i = 0; i < n; i++) PutP(w, xyz[i * 3], xyz[i * 3 + 1], xyz[i * 3 + 2]);
        }

        // FIX CRYSTAL-DELTA: секция кристаллов — три режима.
        // 0 = не менялся (1 байт), 1 = полный список, 2 = дельта.
        // Полный — на первом тике, раз в 30 тиков (ресинк) и при больших
        // изменениях; между ними — только удалённые id и добавленные id+точка
        private static void WriteCrystals(NetDataWriter w)
        {
            int remN = 0, addN = 0;
            foreach (var kv in _crystalSent)
                if (!_crystalCur.ContainsKey(kv.Key)) remN++;
            foreach (var kv in _crystalCur)
                if (!_crystalSent.TryGetValue(kv.Key, out var p) ||
                    p.X != kv.Value.X || p.Y != kv.Value.Y || p.Z != kv.Value.Z) addN++;

            // FIX CRYSTAL-FULL: 30 тиков (2 с) — слишком часто для канала с потерями:
            // каждые 2 с полный список едет чанками, потерянный чанк вынуждает
            // гостя честную перестройку 200 форм. 180 тиков (12 с) — ресинк
            // остаётся, но реже; дельта повторяется дольше (см. ниже)
            bool full = _crystalSent.Count == 0 || _ticksSinceCrystalFull >= 180 ||
                        addN + remN > _crystalCur.Count / 2;

            // FIX CRYSTAL-JITTER: диагностика churn — сколько позиций меняется за тик
            if (remN + addN > 0)
                System.Diagnostics.Trace.WriteLine(
                    $"[Net→] крист-дельта: -{remN} +{addN} полный={full}");

            if (full)
            {
                w.Put((byte)1);
                w.Put(_crystalCur.Count);
                foreach (var kv in _crystalCur)
                {
                    w.Put(kv.Key);
                    PutP(w, kv.Value.X, kv.Value.Y, kv.Value.Z);
                }
                _crystalSent = new Dictionary<int, (double, double, double)>(_crystalCur);
                _ticksSinceCrystalFull = 0;
            }
            else if (remN == 0 && addN == 0)
            {
                w.Put((byte)0);
            }
            else
            {
                bool resend = _crystalResendLeft > 0 && remN == 0 && addN == 0;
                List<int> rem;
                List<(int Id, double X, double Y, double Z)> add;

                if (resend)
                {
                    rem = _lastRem;
                    add = _lastAdd;
                }
                else
                {
                    // FIX CRYSTAL-REMOVE: сбор удаляемых id до изменения словаря —
                    // никакого Remove внутри foreach по этому же словарю
                    rem = new List<int>();
                    add = new List<(int Id, double X, double Y, double Z)>();
                    foreach (var kv in _crystalSent)
                        if (!_crystalCur.ContainsKey(kv.Key)) rem.Add(kv.Key);
                    foreach (var kv in _crystalCur)
                        if (!_crystalSent.TryGetValue(kv.Key, out var p) ||
                            p.X != kv.Value.X || p.Y != kv.Value.Y || p.Z != kv.Value.Z)
                            add.Add((kv.Key, kv.Value.X, kv.Value.Y, kv.Value.Z));
                }

                w.Put((byte)2);
                w.Put(rem.Count);
                foreach (var id in rem) w.Put(id);
                w.Put(add.Count);
                foreach (var a in add) { w.Put(a.Id); PutP(w, a.X, a.Y, a.Z); }

                if (!resend)
                {
                    // замена реестра целиком вместо поэлементного Remove
                    _crystalSent = new Dictionary<int, (double X, double Y, double Z)>(_crystalCur);
                    _lastRem.Clear(); _lastRem.AddRange(rem);
                    _lastAdd.Clear(); _lastAdd.AddRange(add);
                    _crystalResendLeft = 8;
                }
                else _crystalResendLeft--;
            }
            _ticksSinceCrystalFull++;
        }

        private static void WriteList(NetDataWriter w, double[]? pts)
        {
            if (pts == null) { w.Put((byte)0); return; }
            w.Put((byte)1);
            int n = pts.Length / 3;
            w.Put(n);
            for (int i = 0; i < n; i++) PutP(w, pts[i * 3], pts[i * 3 + 1], pts[i * 3 + 2]);
        }

        // FIX NET-SIZE: точка 6 байт (3 × short, шкала 10) — общая для обеих версий
        private static void PutP(NetDataWriter w, double x, double y, double z)
        { w.Put(Clip10(x)); w.Put(Clip10(y)); w.Put(Clip10(z)); }

        private static short Clip10(double v) =>
            (short)Math.Clamp((long)Math.Round(v * 10.0), -32767, 32767);

        private static void PutB(NetDataWriter w, double x, double y, double z)
        { w.Put(Quant(x)); w.Put(Quant(y)); w.Put(Quant(z)); }

        private static byte Quant(double v) =>
            (byte)Math.Clamp((int)Math.Round(v * 127.0) + 128, 0, 255);
    }
}