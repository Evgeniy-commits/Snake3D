using System;
using System.Collections.Generic;
using LiteNetLib.Utils;

namespace Snake3D.Net
{
    // FIX NET-BIG: снапшот растёт с ростом змей и превысил потолок LiteNetLib
    // (~1023 байта для Unreliable). Нарезаем на чанки:
    // [byte tag][uint tick][ushort total][ushort index][payload<=900]
    public static class SnapshotChunker
    {
        public const byte Tag = 0x20;          // не пересекается с тегами протокола (макс. SHIPCFG = 21)
        private const int MaxPayload = 1000;    // запас от потолка 1023

        public static List<byte[]> Split(int tick, byte[] snapshot)
        {
            int total = (snapshot.Length + MaxPayload - 1) / MaxPayload;
            var parts = new List<byte[]>(total);
            for (int i = 0; i < total; i++)
            {
                int len = Math.Min(MaxPayload, snapshot.Length - i * MaxPayload);
                var w = new NetDataWriter();
                w.Put(Tag);
                w.Put((uint)tick);
                w.Put((ushort)total);
                w.Put((ushort)i);
                w.Put(snapshot, i * MaxPayload, len);
                parts.Add(w.CopyData());
            }
            return parts;
        }
    }

    // Сборка у гостя. Применяем только полные кадры и только свежее последнего:
    // потерялся один чанк = пропущен один тик, следующий снапшот его догонит.
    // Никаких ретрансмиссий — очередь не встаёт, рывков от HOL нет
    public class SnapshotAssembler
    {
        private int _lastTick = -1;
        private int _pendingTick = -1;
        private int _pendingTotal;
        private readonly Dictionary<int, byte[]> _chunks = new();

        // FIX DIAG: счётчики потерь — суммарно и с момента старта. Каждая
        // потеря = потерянный снапшот целиком = главный подозреваемый рывков
        private long _lostFrames, _lostChunks;

        // reader позиционирован ПОСЛЕ тега 0x20.
        // Вернёт собранный снапшот или null (ждём части / кадр устарел)
        public byte[]? Feed(NetDataReader reader)
        {
            try
            {
                int tick = (int)reader.GetUInt();
                int total = reader.GetUShort();
                int index = reader.GetUShort();
                int rest = reader.AvailableBytes;
                var payload = new byte[rest];
                reader.GetBytes(payload, rest);

                if (total == 0 || index >= total) return null;  // мусор, а не чанк
                if (tick <= _lastTick) return null;             // кадр устарел

                if (tick != _pendingTick)
                {
                    // FIX DIAG: неполный кадр остался позади — потерян целиком.
                    // Это и есть «телепорт»: в SnakeGameShadow dTicks>5 не
                    // наступит (тиков пропущено 1–3), но снапшота не было
                    if (_pendingTick >= 0 && _chunks.Count < _pendingTotal)
                    {
                        _lostFrames++;
                        _lostChunks += _pendingTotal - _chunks.Count;
                        System.Diagnostics.Trace.WriteLine(
                            $"[Chunk] потеря кадра: тик={_pendingTick} " +
                            $"(собрано {_chunks.Count}/{_pendingTotal}) " +
                            $"| всего потерь={_lostFrames}");
                    }
                    _pendingTick = tick;
                    _pendingTotal = total;
                    _chunks.Clear();
                }
                _chunks[index] = payload;

                if (_chunks.Count < _pendingTotal) return null; // ждём остальные части

                // FIX DIAG: скачок номера тика у СОБРАННОГО кадра — тоже потеря
                // (пропущенные тики, чанки которых не долетели вовсе)
                if (_lastTick >= 0 && tick - _lastTick > 1)
                {
                    _lostFrames += tick - _lastTick - 1;
                    System.Diagnostics.Trace.WriteLine(
                        $"[Chunk] пропуск тиков: {_lastTick} → {tick} " +
                        $"(потеряно снапшотов: {tick - _lastTick - 1}) " +
                        $"| всего потерь={_lostFrames}");
                }

                // FIX: склейка по фактическим длинам кусков — без привязки
                // к MaxPayload соседнего класса (он приватный, и правильно)
                int fullLen = 0;
                for (int i = 0; i < _pendingTotal; i++) fullLen += _chunks[i].Length;

                var full = new byte[fullLen];
                int off = 0;
                for (int i = 0; i < _pendingTotal; i++)
                {
                    Array.Copy(_chunks[i], 0, full, off, _chunks[i].Length);
                    off += _chunks[i].Length;
                }

                _lastTick = tick;
                _pendingTick = -1;
                _chunks.Clear();
                return full;
            }
            catch
            {
                return null; // битый чанк не роняет приём
            }
        }
    }
}