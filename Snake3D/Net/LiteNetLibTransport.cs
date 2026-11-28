using System;
using LiteNetLib;

namespace Snake3D.Net
{
    public sealed class LiteNetLibTransport : ITransport
    {
        private readonly NetManager _net;
        private readonly EventBasedNetListener _listener;
        private NetPeer? _server;

        public event Action? Connected;
        public event Action<string>? Disconnected;
        public event Action<byte[]>? Received;

        public bool IsConnected => _server != null && _net.IsRunning;

        public LiteNetLibTransport()
        {
            _listener = new EventBasedNetListener();
            _net = new NetManager(_listener)
            {
                AutoRecycle = true,
                IPv6Enabled = false
            };

            _listener.PeerConnectedEvent += p =>
            {
                _server = p;
                Connected?.Invoke();
            };

            _listener.PeerDisconnectedEvent += (p, info) =>
            {
                _server = null;
                Disconnected?.Invoke(info.Reason.ToString());
            };

            _listener.NetworkReceiveEvent += (p, reader, channel, method) =>
            {
                int len = reader.AvailableBytes;
                byte[] data = new byte[len];
                reader.GetBytes(data, len);
                Received?.Invoke(data);
            };
        }

        public void Connect(string host, int port, string key)
        {
            if (!_net.IsRunning) _net.Start();
            _server = _net.Connect(host, port, key);
        }

        public void Send(byte[] data, bool reliable) =>
            _server?.Send(data, reliable
                ? DeliveryMethod.ReliableOrdered
                : DeliveryMethod.Unreliable);

        public void Poll() => _net.PollEvents();

        public void Dispose() => _net.Stop();
    }
}