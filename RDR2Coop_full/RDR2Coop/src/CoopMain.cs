using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using RDR2;             // Script, Game, World, Native...
using RDR2.Native;
using RDR2Coop.Net;
using RDR2Coop.Sync;
using RDR2Coop.Missions;

namespace RDR2Coop
{
    // =====================================================================
    //  CoopMain — the mod entry point.
    // ---------------------------------------------------------------------
    //  ScriptHookRDR2DotNet discovers any public class deriving from `Script`,
    //  instantiates it once, and raises Tick / KeyDown / Aborted events. We use
    //  the constructor to load config and start networking, Tick to run the
    //  per-frame loop, KeyDown for the menu + host mission toggle, and Aborted
    //  to clean up the world and sockets when the mod is unloaded or the game
    //  closes.
    //
    //  Tick loop order each frame:
    //     1. Drain the network inbox and dispatch packets to the right module.
    //     2. PlayerSync.Update()  -> send our state, drive remote ghosts.
    //     3. WorldSync.HostUpdate() -> (host only) broadcast time/weather.
    //     4. MissionHandler.Update() -> (client only) enforce mission freeze.
    //     5. HudLayer.Update()    -> draw blips/nametags/health bars.
    //     6. Keep-alive heartbeat.
    // =====================================================================

    public class CoopMain : Script
    {
        private readonly Config         _cfg;
        private readonly NetworkCore    _net;
        private readonly PlayerSync     _players;
        private readonly MissionHandler _missions;
        private readonly EnemySync      _enemies;
        private readonly AmbientSync       _ambient;
        private readonly PopulationControl _popControl;
        // Ambient-world mirror (suppress/scrub/recreate) is EXPERIMENTAL and
        // OFF by default. F6 toggles it. While off it never touches the world,
        // so it can't disturb the working core sync.
        private bool _ambientEnabled;
        // NOTE: WorldSync, CutsceneSync and HudLayer are temporarily benched
        // (removed from the build) so we can get the core "see and move your
        // friend" sync compiling and running first. We re-add them one at a time.

        private long _lastKeepAliveMs;
        private bool _started;

        public CoopMain()
        {
            // The .ini lives next to this assembly.
            string dir  = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string path = Path.Combine(dir ?? ".", "RDR2Coop.ini");
            _cfg = Config.Load(path);

            _net      = new NetworkCore(_cfg.MaxPlayers);
            _players  = new PlayerSync(_cfg, _net);
            _missions = new MissionHandler(_cfg, _net);
            _enemies  = new EnemySync(_cfg, _net);
            _ambient    = new AmbientSync(_cfg, _net);
            _popControl = new PopulationControl();

            // React to network lifecycle events.
            _net.OnJoined         += id => Toast($"Connected to host. You are player {id}.");
            _net.OnJoinRejected   += () => Toast("Host rejected the connection (full or version mismatch).");
            _net.OnClientTimedOut += id => { _players.RemoveRemote(id); Toast($"Player {id} timed out."); };

            // Run our tick as often as the engine will let us; we pace sends
            // ourselves via the config rate, so a 0 interval is fine.
            Interval = 0;
            Tick    += OnTick;
            KeyDown += OnKeyDown;
            Aborted += OnAborted;

            StartNetworking();
        }

        private void StartNetworking()
        {
            try
            {
                if (_cfg.IsHost)
                {
                    _net.StartHost(_cfg.ListenPort, _cfg.DisplayName);
                    Toast($"Hosting on UDP {_cfg.ListenPort}. Tell friends your IP.");
                }
                else
                {
                    _net.StartClient(_cfg.HostAddress, _cfg.HostPort, _cfg.DisplayName);
                    Toast($"Connecting to {_cfg.HostAddress}:{_cfg.HostPort} ...");
                }
                _started = true;
            }
            catch (Exception ex)
            {
                Toast("RDR2Coop failed to start networking: " + ex.Message);
            }
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (!_started || !_net.Running) return;

            // 1) Pump inbound packets.
            foreach (var (reader, from) in _net.Poll())
                Dispatch(reader);

            // 2) Players (send local + drive ghosts). This is the core.
            _players.Update();

            // 3) Client mission freeze enforcement.
            _missions.Update();

            // 3b) Synced enemies: host broadcasts their state, clients report
            //     the damage their player dealt.
            _enemies.HostUpdate();
            _enemies.ClientUpdate();

            // 3c) EXPERIMENTAL ambient-world mirror (F6). While enabled:
            //   - clients starve their crowd-maker then scrub strays,
            //   - the host scans its real crowd and broadcasts it,
            //   - recreation is driven by Dispatch(AmbientPedState) below.
            if (_ambientEnabled)
            {
                if (_net.IsHost)
                {
                    _ambient.HostUpdate();
                }
                else
                {
                    _popControl.Apply();   // suppress this frame
                    _ambient.ClientScrub(); // delete what slipped through
                }
            }

            // (WorldSync / CutsceneSync / HudLayer benched — re-added later.)

            // 4) Heartbeat so idle players don't get reaped.
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastKeepAliveMs > _cfg.KeepAliveMs)
            {
                _net.SendKeepAlive();
                _lastKeepAliveMs = now;
            }
        }

        // Route a parsed packet to the module that owns it.
        private void Dispatch(PacketReader r)
        {
            switch (r.Type)
            {
                case PacketType.PlayerState:
                {
                    PlayerStateData data = r.ReadPlayerState();
                    _players.OnRemoteState(data);
                    // If we are the host, relay this client's state to the others
                    // so the mesh stays fully connected through us.
                    if (_net.IsHost) _net.Host_RelayPlayerState(data, data.Id);
                    break;
                }
                case PacketType.MissionState:
                    _missions.ApplyRemoteMissionState(r);
                    break;
                case PacketType.EnemyState:
                    // Client: an authoritative enemy snapshot from the host.
                    _enemies.OnEnemyState(r.ReadEnemyState());
                    break;
                case PacketType.EnemyHit:
                {
                    // Host: a client says it damaged an enemy. Apply it.
                    uint eid = r.ReadUInt();
                    int  dmg = r.ReadInt();
                    _enemies.ApplyHit(eid, dmg);
                    break;
                }
                case PacketType.AmbientPedState:
                    // Client: recreate/update/remove a mirrored ambient ped.
                    _ambient.OnAmbientState(r.ReadAmbientPed());
                    break;
                // WorldState / ScriptedSequenceState handlers benched for now.
                case PacketType.Chat:
                    Toast(r.ReadString());
                    break;
                // JoinAccept/JoinReject/KeepAlive/Disconnect are handled inside
                // NetworkCore.Poll()'s bookkeeping; nothing to do here.
            }
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == _cfg.MenuKey)
            {
                // Hook a LemonUI.RDR2 menu here for connect/disconnect/player
                // list. Kept out of this skeleton to stay dependency-free.
                Toast($"RDR2Coop — {(_net.IsHost ? "HOST" : "CLIENT")}, " +
                      $"{_net.ConnectedCount} peer(s).");
            }
            else if (e.KeyCode == _cfg.ToggleMissionKey)
            {
                _missions.HostToggleMission(); // no-op on clients
            }
            else if (e.KeyCode == Keys.F9)
            {
                // DEBUG: spawn / remove a test "ghost" cowboy right in front of
                // you, using the exact same code path that draws a real remote
                // player. Press F9 once = it appears; press F9 again = it's gone.
                // This confirms the body actually shows up in-game with no second
                // player needed.
                _players.ToggleDebugGhost();
            }
            else if (e.KeyCode == Keys.F7)
            {
                // HOST: spawn a wave of synced enemies in front of you so you and
                // your friend can shoot the SAME bad guys and see them drop
                // together. No-op on clients (the host owns the enemies).
                _enemies.SpawnWave(5);
            }
            else if (e.KeyCode == Keys.F6)
            {
                // TOGGLE the EXPERIMENTAL ambient-world mirror on/off.
                //   HOST: starts/stops scanning and broadcasting its crowd.
                //   CLIENT: starts/stops suppressing + scrubbing + recreating.
                // Default OFF. Turn it on with BOTH players standing in an empty
                // field first — NOT during a story mission — to confirm nothing
                // important gets deleted before you trust it.
                _ambientEnabled = !_ambientEnabled;
                if (!_ambientEnabled)
                {
                    if (!_net.IsHost) _popControl.Restore(); // let the solo world refill
                    _ambient.Cleanup();                      // drop puppets / tracking
                }
                Toast("Ambient mirror: " + (_ambientEnabled ? "ON (experimental)" : "OFF"));
            }
        }

        private void OnAborted(object sender, EventArgs e)
        {
            // Be a good citizen: tell peers we're leaving, remove every ghost we
            // spawned, drop blips, and close the socket. Without this the world
            // would be littered with frozen peds after an unload.
            try { _net.SendDisconnect(); } catch { }
            try { _players.Cleanup(); } catch { }
            try { _enemies.Cleanup(); } catch { }
            try { _ambient.Cleanup(); } catch { }
            try { _net.Dispose(); } catch { }
        }

        // On-screen ticker helper used throughout.
        private static void Toast(string msg)
        {
            // TODO: on-screen feed/ticker. RDR2's feed natives differ from GTA's
            // and aren't pinned for V2 yet, so this is a no-op for now to keep the
            // build clean. We'll wire real notifications back in once core sync runs.
        }
    }
}
