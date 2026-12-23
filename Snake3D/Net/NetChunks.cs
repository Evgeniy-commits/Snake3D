using System;
using System.Collections.Generic;
using LiteNetLib.Utils;

namespace Snake3D.Net
{
    public sealed class SnapshotAssembler
    {
        public const byte ChunkTag = 0x5A;               // не совпадает с SNAPSHOT/OPTS/SHIPCFG
        private const int HeaderSize = 1 + 4 + 1 + 1;    // tag + tick + total + index
        private const int StaleMs = 3000;                // недособранный тик живёт 3 с

        private readonly int _maxChunk;
        private readonly Dictionary<(int tick, byte total), byte[][]> _pending = new();
        private readonly Dictionary<(int tick, byte total), long> _seen = new();

        public SnapshotAssembler(int maxChunkSize = NetSnapshot.MaxDatagram - HeaderSize)
        {
            _maxChunk = Math.Max(64, maxChunkSize);
        }

        // ── ХОСТ: нарезать полный снапшот на готовые к отправке пакеты ──
        public byte[][] Split(int tick, byte[] payload)
        {
            int total = (payload.Length + _maxChunk - 1) / _maxChunk;
            var chunks = new byte[total][];
            for (int i = 0; i < total; i++)
            {
                int off = i * _maxChunk;
                int len = Math.Min(_maxChunk, payload.Length - off);
                var slice = new byte[len];
                Buffer.BlockCopy(payload, off, slice, 0, len);

                var w = new NetDataWriter();
                w.Put(ChunkTag);
                w.Put(tick);
                w.Put((byte)total);
                w.Put((byte)i);
                w.Put(slice);
                chunks[i] = w.CopyData();
            }
            return chunks;
        }

        // ── ГОСТЬ, путь диспетчера: тег уже снят в OnPacket ──
        public byte[]? Feed(NetDataReader r)
        {
            int tick = r.GetInt();
            byte total = r.GetByte();
            byte index = r.GetByte();
            if (total == 0 || index >= total) return null;
            return Push(tick, total, index, r.GetRemainingBytes());
        }

        // ── ГОСТЬ, прямой путь: массив с тегом. Обычный пакет — насквозь ──
        public byte[]? Feed(byte[] data)
        {
            if (data.Length < HeaderSize)
                return data[0] == ChunkTag ? null : data;   // недостроенный чанк — дроп, не пропуск
            if (data[0] != ChunkTag) return data;
            var r = new NetDataReader(data);
            r.GetByte();                                    // tag
            return Feed(r);
        }

        private byte[]? Push(int tick, byte total, byte index, byte[] body)
        {
            SweepStale();

            // FIX STALE: пришёл более новый тик — старые недострои не нужны,
            // их состояние перекрыто. Потерянный чанк стоит тика, а не зависания
            if (_pending.Count > 0)
            {
                List<(int, byte)>? drop = null;
                foreach (var k in _pending.Keys)
                    if (k.tick < tick)
                        (drop ??= new List<(int, byte)>()).Add(k);
                if (drop != null)
                    foreach (var k in drop) { _pending.Remove(k); _seen.Remove(k); }
            }

            var key = (tick, total);
            if (!_pending.TryGetValue(key, out var slots))
            {
                slots = new byte[total][];
                _pending[key] = slots;
                _seen[key] = Environment.TickCount64;
            }

            slots[index] = body;                         // дубль чанка просто перезапишет слот

            int fullLen = 0;
            for (int i = 0; i < total; i++)
            {
                if (slots[i] == null) return null;       // ещё не все — ждём
                fullLen += slots[i].Length;
            }

            var full = new byte[fullLen];
            int pos = 0;
            for (int i = 0; i < total; i++)
            {
                Buffer.BlockCopy(slots[i], 0, full, pos, slots[i].Length);
                pos += slots[i].Length;
            }

            _pending.Remove(key);
            _seen.Remove(key);
            return full;
        }

        private void SweepStale()
        {
            long now = Environment.TickCount64;
            List<(int, byte)>? stale = null;
            foreach (var kv in _seen)
            {
                if (now - kv.Value > StaleMs)
                    (stale ??= new List<(int, byte)>()).Add(kv.Key);
            }
            if (stale != null)
                foreach (var k in stale)
                {
                    _seen.Remove(k);
                    _pending.Remove(k);
                }
        }
    }
}

