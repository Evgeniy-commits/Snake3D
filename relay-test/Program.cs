using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;

// ===== Настройки =====
const string RELAY_ADDRESS = "192.168.1.101";   // телефонная сеть — 10.94.99.51
const int RELAY_PORT = 11000;
const string KEY = "snake3d-v1";

// ===== Теги =====
const byte CREATE = 1, JOIN = 2;                                  // клиент → релей
const byte ROOM_CLOSED = 3, ROOM_CREATED = 4, ROOM_NOT_FOUND = 5; // релей → клиент
const byte HELLO = 16;    // гость → хост: имя
const byte WELCOME = 17;  // хост → гость: номер места + имя гостя

Console.Write("Имя: ");
string myName = Console.ReadLine();
if (string.IsNullOrWhiteSpace(myName)) myName = "player";

bool amHost = false;
int nextSeat = 1;
var seats = new Dictionary<NetPeer, int>();

var writer = new NetDataWriter();
var listener = new EventBasedNetListener();
var client = new NetManager(listener) { AutoRecycle = true, IPv6Enabled = false };

if (!client.Start())
{
    Console.WriteLine("не удалось запустить NetManager");
    return;
}

var serverPeer = client.Connect(RELAY_ADDRESS, RELAY_PORT, KEY);
Console.WriteLine("подключаюсь к релею...");

listener.PeerConnectedEvent += peer =>
    Console.WriteLine("[relay] подключён — жми C (создать) или J (войти)");

listener.PeerDisconnectedEvent += (peer, info) =>
    Console.WriteLine($"[relay] отключился: {info.Reason}");

listener.NetworkReceiveEvent += (peer, reader, channel, method) =>
{
    byte tag = reader.GetByte();

    switch (tag)
    {
        case ROOM_CREATED:
            
                amHost = true;
                string roomCode = reader.GetString();  // релей положил код сразу после тега
                Console.WriteLine($"[RoomCreated] ты хост — место 0");
                Console.WriteLine($">>> КОД КОМНАТЫ: {roomCode} <<<");
                break;
            

        case ROOM_NOT_FOUND:
            Console.WriteLine("[RoomNotFound] такой комнаты нет — проверь код.");
            break;

        case ROOM_CLOSED:
            Console.WriteLine("[RoomClosed] хост ушёл, комната закрыта.");
            break;

        case HELLO:
            {
                if (!amHost) break;
                string name = reader.GetString();
                int seat = nextSeat++;
                seats[peer] = seat;

                writer.Reset();
                writer.Put(WELCOME);
                writer.Put(seat);
                writer.Put(name);
                peer.Send(writer, DeliveryMethod.ReliableOrdered);
                Console.WriteLine($"[Hello] {name} → место {seat}");
                break;
            }

        case WELCOME:
            {
                int seat = reader.GetInt();
                string forWhom = reader.GetString();
                if (forWhom != myName)
                {
                    Console.WriteLine($"[diag] получен чужой Welcome (seat={seat}, для={forWhom})");
                    break;
                }
                Console.WriteLine($"[Welcome] моё место: {seat}");
                break;
            }
    }
};

// ===== Главный цикл: опрос сети + клавиши =====
while (true)
{
    client.PollEvents();   // <-- то, чего не хватало: выдача сетевых событий

    if (Console.KeyAvailable)
    {
        var key = Console.ReadKey(intercept: true).Key;

        if (key == ConsoleKey.C)
        {
            writer.Reset();
            writer.Put(CREATE);
            serverPeer.Send(writer, DeliveryMethod.ReliableOrdered);
            Console.WriteLine("→ CREATE");
        }
        else if (key == ConsoleKey.J)
        {
            Console.Write("код комнаты: ");
            string code = Console.ReadLine()?.Trim().ToUpper() ?? "";
            if (code.Length != 5) { Console.WriteLine("код — ровно 5 символов"); continue; }

            writer.Reset();
            writer.Put(JOIN);
            writer.Put(code);
            serverPeer.Send(writer, DeliveryMethod.ReliableOrdered);

            writer.Reset();
            writer.Put(HELLO);
            writer.Put(myName);
            serverPeer.Send(writer, DeliveryMethod.ReliableOrdered);

            Console.WriteLine($"→ JOIN {code} + HELLO");
        }
        else if (key == ConsoleKey.Q)
        {
            serverPeer.Disconnect();
            return;
        }
    }

    Thread.Sleep(15);
}