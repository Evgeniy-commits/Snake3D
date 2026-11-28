using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Snake3D.Net
{
    // Транспорт — только грубая доставка байтов. Никакой логики протокола.
    // Две будущие реализации: LiteNetLibTransport (сейчас), WebSocketTransport (Blazor).
    public interface ITransport : IDisposable
    {
        event Action? Connected;                  // релей ответил рукопожатием
        event Action<string>? Disconnected;       // причина
        event Action<byte[]>? Received;           // сырой пакет, с тегом первым байтом

        void Connect(string host, int port, string key);
        void Send(byte[] data, bool reliable);
        void Poll();                              // прокачка сетевых событий
        bool IsConnected { get; }
    }
}
