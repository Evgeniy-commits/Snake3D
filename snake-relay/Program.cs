using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;

const byte CREATE = 1, JOIN = 2;
const int PORT = 11000;
const string KEY = "snake3d-v1";

var rooms = new Dictionary<string, Room>();
var membership = new Dictionary<NetPeer, Member>();
var rand = new Random();

// FIX: консоль на каждый пакет может блокировать обработчик на сотни мс
// (перенаправленный вывод, буфер, окно VS) — печаем сводку раз в секунду
int fwdCount = 0;
var lastFwdStat = DateTime.Now;

var listener = new EventBasedNetListener();
var server = new NetManager(listener)
{
    AutoRecycle = true,
    IPv6Enabled = false
};

if (!server.Start(PORT))
{
    Console.WriteLine($"It was not possible to occupy the port {PORT}");
    return;
}
Console.WriteLine($"Relay v3 (fwd-full) on udp:{PORT} — alive");

listener.ConnectionRequestEvent += req => req.AcceptIfKey(KEY);

listener.PeerConnectedEvent += peer =>
    Console.WriteLine($"++ {peer} (total {membership.Count})");

listener.PeerDisconnectedEvent += (peer, info) =>
{
    Console.WriteLine($"-- {peer}: {info.Reason}");
    if (!membership.TryGetValue(peer, out var m)) return;
    membership.Remove(peer);
    if (!rooms.TryGetValue(m.Room, out var room)) return;

    room.Members.Remove(peer);
    if (m.IsHost && room.Members.Count > 0)
    {
        byte[] drop = { 3 };
        foreach (var p in room.Members)
            p.Send(drop, DeliveryMethod.ReliableOrdered);
        rooms.Remove(m.Room);
        Console.WriteLine($"room {m.Room} closed — host left");
    }
};

listener.NetworkReceiveEvent += (peer, reader, channel, method) =>
{
    byte tag = reader.GetByte();

    if (tag == CREATE)
    {
        string code = NewCode();
        rooms[code] = new Room(code, peer);
        membership[peer] = new Member(code, true);
        var w = new NetDataWriter();
        w.Put((byte)4);
        w.Put(code);
        peer.Send(w, DeliveryMethod.ReliableOrdered);
        Console.WriteLine($"room {code} created");
    }
    else if (tag == JOIN)
    {
        string code = reader.GetString();
        if (!rooms.TryGetValue(code, out var room))
        {
            byte[] no = { 5 };
            peer.Send(no, DeliveryMethod.ReliableOrdered);
            return;
        }
        room.Members.Add(peer);
        membership[peer] = new Member(code, false);
        Console.WriteLine($"{peer} → room {code}");
    }
    else
    {
        try
        {
            if (!membership.TryGetValue(peer, out var m))
            {
                Console.WriteLine($"fwd: {peer} — не в комнате (тег {tag}), пакет потерян");
                return;
            }
            if (!rooms.TryGetValue(m.Room, out var room))
            {
                Console.WriteLine($"fwd: комната {m.Room} исчезла (тег {tag})");
                return;
            }

            int rest = reader.AvailableBytes;
            byte[] body = new byte[rest];
            reader.GetBytes(body, rest);

            // тег возвращаем на место — пакет уходит ЦЕЛИКОМ
            byte[] fwd = new byte[rest + 1];
            fwd[0] = tag;
            Array.Copy(body, 0, fwd, 1, rest);

            // FIX: вместо строки на каждый пакет — счётчик и сводка раз в секунду.
            // Console.WriteLine на 15 пак/с потенциально блокирует обработчик
            // и даёт паттерн «пауза → пачка», совпадающий с рывками
            fwdCount++;
            if ((DateTime.Now - lastFwdStat).TotalMilliseconds > 1000)
            {
                Console.WriteLine($"fwd: {fwdCount} пак/с");
                fwdCount = 0;
                lastFwdStat = DateTime.Now;
            }

            if (m.IsHost)
            {
                foreach (var p in room.Members)
                    if (!p.Equals(peer)) p.Send(fwd, method);
            }
            else
            {
                room.Host.Send(fwd, method);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"fwd ERROR: {ex.GetType().Name}: {ex.Message}");
        }
    }
};

string NewCode()
{
    const string abc = "ACDEFGHJKLMNPQRTUVWXY345679";
    Span<char> c = stackalloc char[5];
    for (int i = 0; i < abc.Length; i++) c[i] = abc[rand.Next(abc.Length)];
    return new string(c);
}

while (true)
{
    server.PollEvents();
    Thread.Sleep(15);
}

class Room
{
    public readonly string Code;
    public readonly NetPeer Host;
    public readonly List<NetPeer> Members = new();
    public Room(string code, NetPeer host) { Code = code; Host = host; Members.Add(host); }
}
record Member(string Room, bool IsHost);