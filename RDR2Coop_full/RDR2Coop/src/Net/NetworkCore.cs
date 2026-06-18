using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace RDR2Coop.Net
{
    // ---------------------------------------------------------------------
    //  NetworkCore — the transport layer.
    // ---------------------------------------------------------------------
    //  Topology: star / listen-server. ONE machine is the host. It is also a
    //  player. Clients send their state to the host; the host relays each
    //  client's state to every other client and adds its own. The host is the
    //  authority for world state (time/weather) and for "is a story mission
    //  running". This is the same shape RAGECOOP-V uses for GTA V and is by
    //  far the most practical for 2–4 friends.
    //
    //  We use UDP because gameplay state is the classic "newest wins, drop the
    //  rest" case — a 40ms-old position is useless, so retransmitting it would
    //  only add latency. Control packets (join/disconnect) are sent a few
    //  times to paper over loss; if you need true reliability later, add an
    //  ack/sequence layer on top of this class rather than switching to TCP.
    //
    //  Threading: the game runs our script logic on its own tick thread. We do
    //  NOT block that thread on sockets. Instead a dedicated receive thread
    //  drains the socket into a concurrent queue, and the game thread pulls
    //  from that queue each frame. Sends happen inline (they are non-blocking
    //  for UDP) but could be queued the same way if needed.
    // ---------------------------------------------------------------------

    public sealed class NetworkCore : IDisposable
    {
        public bool   IsHost   { get; private set; }
        public uint   LocalId  { get; private set; }
        public bool   Running  { get; private set; }
        public string LocalName{ get; private set; }

        private UdpClient _socket;
        private Thread    _recvThread;
        private volatile bool _shutdown;

        private uint _sendSequence;

        // Inbound packets parked here by the recv thread, consumed on the game thread.
        private readonly ConcurrentQueue<(IPEndPoint from, byte[] data, int len)> _inbox
            = new ConcurrentQueue<(IPEndPoint, byte[], int)>();

        // Host-only: the set of connected clients we relay to, keyed by id.
        private readonly ConcurrentDictionary<uint, IPEndPoint> _clients
            = new ConcurrentDictionary<uint, IPEndPoint>();
        private readonly ConcurrentDictionary<uint, long> _lastSeen
            = new ConcurrentDictionary<uint, long>();

        // Client-only: where the host lives.
        private IPEndPoint _hostEndpoint;

        private readonly int _maxPlayers;
        private uint _nextClientId = 2; // host is always id 1

        public NetworkCore(int maxPlayers)
        {
            _maxPlayers = Math.Max(2, maxPlayers);
        }

        // -----------------------------------------------------------------
        //  Start as HOST: bind the listen port and wait for JoinRequests.
        // -----------------------------------------------------------------
        public void StartHost(int listenPort, string displayName)
        {
            IsHost    = true;
            LocalId   = 1;
            LocalName = displayName;

            _socket = new UdpClient(listenPort);
            _socket.Client.ReceiveBufferSize = 1 << 20;
            BeginReceiveLoop();
            Running = true;
        }

        // -----------------------------------------------------------------
        //  Start as CLIENT: bind an ephemeral port and send a JoinRequest.
        //  The host replies with JoinAccept carrying our assigned id.
        // -----------------------------------------------------------------
        public void StartClient(string hostAddress, int hostPort, string displayName)
        {
            IsHost    = false;
            LocalId   = 0; // unknown until JoinAccept
            LocalName = displayName;

            _hostEndpoint = new IPEndPoint(ResolveAddress(hostAddress), hostPort);
            _socket = new UdpClient(0); // OS picks a free local port
            _socket.Client.ReceiveBufferSize = 1 << 20;
            BeginReceiveLoop();
            Running = true;

            // Fire the join a few times in case the first datagram is dropped.
            for (int i = 0; i < 3; i++) SendJoinRequest();
        }

        private static IPAddress ResolveAddress(string host)
        {
            if (IPAddress.TryParse(host, out var ip)) return ip;
            // Allow "my-friend.example.com" style hosts too.
            var entries = Dns.GetHostAddresses(host);
            foreach (var e in entries)
                if (e.AddressFamily == AddressFamily.InterNetwork) return e;
            return entries.Length > 0 ? entries[0] : IPAddress.Loopback;
        }

        private void BeginReceiveLoop()
        {
            _recvThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "RDR2Coop-Recv" };
            _recvThread.Start();
        }

        private void ReceiveLoop()
        {
            var any = new IPEndPoint(IPAddress.Any, 0);
            while (!_shutdown)
            {
                try
                {
                    // Blocking receive on this background thread only.
                    byte[] data = _socket.Receive(ref any);
                    _inbox.Enqueue((new IPEndPoint(any.Address, any.Port), data, data.Length));
                }
                catch (SocketException)
                {
                    // Socket closed during shutdown, or a transient ICMP
                    // "port unreachable". Either is fine to ignore here.
                    if (_shutdown) break;
                }
                catch (ObjectDisposedException) { break; }
            }
        }

        // -----------------------------------------------------------------
        //  Called once per game tick. Returns every packet received since the
        //  last call, already parsed. The caller (CoopMain) dispatches them.
        // -----------------------------------------------------------------
        public IEnumerable<(PacketReader reader, IPEndPoint from)> Poll()
        {
            while (_inbox.TryDequeue(out var item))
            {
                var reader = new PacketReader(item.data, item.len);
                if (!reader.IsValid) continue;

                // The host transparently learns/refreshes client endpoints and
                // handles the join handshake here so the rest of the code only
                // ever sees "real" gameplay packets.
                if (IsHost) HandleHostBookkeeping(reader, item.from);
                else        HandleClientBookkeeping(reader);

                yield return (reader, item.from);
            }

            // Liveness: drop clients we have not heard from in a while.
            if (IsHost) ReapDeadClients();
        }

        // ---------------- Host-side handshake / relay plumbing ------------

        private void HandleHostBookkeeping(PacketReader r, IPEndPoint from)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            switch (r.Type)
            {
                case PacketType.JoinRequest:
                {
                    string name = r.ReadString();
                    // Already known endpoint? Re-accept idempotently.
                    uint existing = FindClientByEndpoint(from);
                    if (existing != 0)
                    {
                        SendJoinAccept(from, existing);
                        _lastSeen[existing] = now;
                        return;
                    }
                    if (_clients.Count + 1 >= _maxPlayers) // +1 for the host
                    {
                        SendRaw(new PacketWriter(PacketType.JoinReject, LocalId, NextSeq()), from);
                        return;
                    }
                    uint id = _nextClientId++;
                    _clients[id]  = from;
                    _lastSeen[id] = now;
                    SendJoinAccept(from, id);
                    break;
                }

                case PacketType.Disconnect:
                {
                    uint id = FindClientByEndpoint(from);
                    if (id != 0) RemoveClient(id);
                    break;
                }

                default:
                {
                    // Any other packet refreshes liveness and, for state/chat,
                    // gets relayed to the other clients (the host echoes the
                    // mesh so clients only need to know about the host).
                    uint id = FindClientByEndpoint(from);
                    if (id != 0) _lastSeen[id] = now;
                    if (r.Type == PacketType.PlayerState || r.Type == PacketType.Chat)
                        RelayToOthers(r, except: id, from);
                    break;
                }
            }
        }

        // Re-broadcast a received packet to every client except its origin.
        // We forward the *raw* bytes unchanged so sequence/timestamp survive.
        private void RelayToOthers(PacketReader r, uint except, IPEndPoint origin)
        {
            // PacketReader does not retain raw bytes after parsing, so the
            // caller is expected to relay via Broadcast() with reconstructed
            // data. To keep this simple and allocation-light, CoopMain calls
            // Host_RelayPlayerState(...) instead; see that method below.
        }

        // Called by CoopMain after it parses an inbound PlayerState on the host,
        // passing the already-decoded struct so we can re-emit it to peers.
        public void Host_RelayPlayerState(in PlayerStateData data, uint exceptId)
        {
            if (!IsHost) return;
            foreach (var kv in _clients)
            {
                if (kv.Key == exceptId) continue;
                using (var w = new PacketWriter(PacketType.PlayerState, exceptId, NextSeq()))
                {
                    w.WritePlayerState(data);
                    SendRaw(w, kv.Value);
                }
            }
        }

        private void ReapDeadClients()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var kv in _lastSeen)
            {
                if (now - kv.Value > 8000) // 8s without a packet => gone
                {
                    RemoveClient(kv.Key);
                    OnClientTimedOut?.Invoke(kv.Key);
                }
            }
        }

        private void RemoveClient(uint id)
        {
            _clients.TryRemove(id, out _);
            _lastSeen.TryRemove(id, out _);
        }

        private uint FindClientByEndpoint(IPEndPoint ep)
        {
            foreach (var kv in _clients)
                if (kv.Value.Address.Equals(ep.Address) && kv.Value.Port == ep.Port)
                    return kv.Key;
            return 0;
        }

        // ---------------- Client-side handshake plumbing ------------------

        private void HandleClientBookkeeping(PacketReader r)
        {
            switch (r.Type)
            {
                case PacketType.JoinAccept:
                    if (LocalId == 0)
                    {
                        LocalId = r.ReadUInt(); // host told us our id
                        OnJoined?.Invoke(LocalId);
                    }
                    break;
                case PacketType.JoinReject:
                    OnJoinRejected?.Invoke();
                    break;
            }
        }

        // ----------------------- Outbound helpers -------------------------

        private uint NextSeq() => unchecked(_sendSequence++);

        public void SendJoinRequest()
        {
            if (_hostEndpoint == null) return;
            using (var w = new PacketWriter(PacketType.JoinRequest, 0, NextSeq()))
            {
                w.Write(LocalName);
                SendRaw(w, _hostEndpoint);
            }
        }

        private void SendJoinAccept(IPEndPoint to, uint assignedId)
        {
            using (var w = new PacketWriter(PacketType.JoinAccept, LocalId, NextSeq()))
            {
                w.Write(assignedId);
                SendRaw(w, to);
            }
        }

        // Send our own player state. On a client this goes to the host (which
        // relays it). On the host this goes directly to every client.
        public void SendPlayerState(in PlayerStateData data)
        {
            using (var w = new PacketWriter(PacketType.PlayerState, LocalId, NextSeq()))
            {
                w.WritePlayerState(data);
                if (IsHost) Broadcast(w);
                else        SendRaw(w, _hostEndpoint);
            }
        }

        // Host -> all clients: one enemy's authoritative state.
        public void BroadcastEnemyState(in EnemyStateData data)
        {
            if (!IsHost) return;
            using (var w = new PacketWriter(PacketType.EnemyState, LocalId, NextSeq()))
            {
                w.WriteEnemyState(data);
                Broadcast(w);
            }
        }

        // Host -> all clients: one ambient ped snapshot for the suppress/scrub/
        // recreate mirror. Host-only, same as enemy state.
        public void BroadcastAmbientPed(in AmbientPedData data)
        {
            if (!IsHost) return;
            using (var w = new PacketWriter(PacketType.AmbientPedState, LocalId, NextSeq()))
            {
                w.WriteAmbientPed(data);
                Broadcast(w);
            }
        }

        // Client -> host: "my player damaged enemy N for X". No-op on the host
        // (it applies its own hits directly).
        public void SendEnemyHit(uint enemyId, int damage)
        {
            if (IsHost || _hostEndpoint == null) return;
            using (var w = new PacketWriter(PacketType.EnemyHit, LocalId, NextSeq()))
            {
                w.Write(enemyId);
                w.Write(damage);
                SendRaw(w, _hostEndpoint);
            }
        }

        // Host -> all clients (world state, mission state, host chat).
        public void Broadcast(PacketWriter w)
        {
            byte[] bytes = w.ToArray();
            if (IsHost)
            {
                foreach (var ep in _clients.Values) SendBytes(bytes, ep);
            }
            else if (_hostEndpoint != null)
            {
                SendBytes(bytes, _hostEndpoint);
            }
        }

        public void SendKeepAlive()
        {
            using (var w = new PacketWriter(PacketType.KeepAlive, LocalId, NextSeq()))
            {
                if (IsHost) Broadcast(w);
                else if (_hostEndpoint != null) SendRaw(w, _hostEndpoint);
            }
        }

        public void SendDisconnect()
        {
            using (var w = new PacketWriter(PacketType.Disconnect, LocalId, NextSeq()))
            {
                if (IsHost) Broadcast(w);
                else if (_hostEndpoint != null) SendRaw(w, _hostEndpoint);
            }
        }

        private void SendRaw(PacketWriter w, IPEndPoint to) => SendBytes(w.ToArray(), to);

        private void SendBytes(byte[] bytes, IPEndPoint to)
        {
            try { _socket.Send(bytes, bytes.Length, to); }
            catch (SocketException) { /* transient; UDP, just drop */ }
            catch (ObjectDisposedException) { }
        }

        public int  ConnectedCount => IsHost ? _clients.Count : (LocalId != 0 ? 1 : 0);

        // Events so CoopMain can react without polling.
        public event Action<uint> OnJoined;        // client: we got our id
        public event Action       OnJoinRejected;  // client: host full / mismatch
        public event Action<uint> OnClientTimedOut;// host: a client went silent

        public void Dispose()
        {
            _shutdown = true;
            Running   = false;
            try { _socket?.Close(); } catch { }
            try { _recvThread?.Join(500); } catch { }
            _socket?.Dispose();
        }
    }
}
