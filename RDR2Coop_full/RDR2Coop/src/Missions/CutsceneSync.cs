using System;
using RDR2;
using RDR2.Math;
using RDR2.Native;
using RDR2Coop.Net;
using RDR2Coop.Sync;

namespace RDR2Coop.Missions
{
    // =====================================================================
    //  CutsceneSync — "make the cutscenes happen for BOTH characters."
    // ---------------------------------------------------------------------
    //  READ THIS FIRST — what is and isn't possible.
    //
    //  RDR2's campaign cutscenes are *authored single-camera scenes*. Each one
    //  is baked with a fixed camera path and a fixed cast of scripted actors,
    //  driven by the mission's compiled YSC script which assumes exactly ONE
    //  protagonist. There is no second-protagonist slot in those scenes, and
    //  there is no "second viewport" — when a cutscene runs, the engine takes
    //  over rendering completely.
    //
    //  So the fully faithful dream — both players standing in the cinematic as
    //  first-class characters, with the mission LOGIC tracking two heroes — is
    //  NOT something a mod can switch on. That is exactly what Rockstar did by
    //  hand for Red Dead Online's story co-op missions: they wrote brand-new
    //  *multiplayer* mission scripts. Reproducing it for the whole single-player
    //  campaign means rewriting every mission script from scratch. No community
    //  project has done that for RDR2, and this mod does not pretend to.
    //
    //  What this module DOES do — and it's a big step up from "the client stares
    //  at a black screen while the host plays a scene" — is make both players go
    //  through each cutscene *together, at the same time*:
    //
    //    SPECTATE  (default, robust): when the host enters a cutscene, the client
    //              is locked safely in place, the screen letterboxes, and the
    //              client's camera frames the host's character so they watch the
    //              same beat play out in the world. Always works, because it does
    //              not depend on the client owning the mission script's state.
    //
    //    REPLAY    (opt-in, experimental): the client tries to PLAY the same
    //              authored cutscene locally, started in sync with the host. This
    //              shows the real cinematic cameras when it works — but most named
    //              campaign cutscenes refuse to load correctly without their
    //              mission script set up around them, and there is no clean native
    //              to even read the active cutscene's NAME on the host. So Replay
    //              degrades to Spectate whenever we can't get a usable name.
    //
    //  Detection is automatic: the host watches the cutscene / screen-fade /
    //  control-lock natives every frame and broadcasts the state, so nobody has
    //  to press a key for cutscenes (the F11 mission toggle still exists for the
    //  coarse "I'm in a mission" lock in MissionHandler).
    //
    //  NATIVE NAMES: as everywhere in this project, every Function.Call(Hash.X)
    //  uses a community native NAME that exists in the RDR2 list, but you must
    //  confirm the exact Hash member/value against your ScriptHookRDR2DotNet
    //  build and alloc8or's reference. Treat this as a working skeleton.
    // =====================================================================

    public enum SeqState : byte
    {
        None        = 0, // normal gameplay
        Cutscene    = 1, // an authored cutscene is playing on the host
        ScriptedFade= 2, // host is faded out / control removed (teleport, scripted beat)
    }

    public sealed class CutsceneSync
    {
        private readonly Config      _cfg;
        private readonly NetworkCore _net;
        private readonly PlayerSync  _players; // to find the host's ghost ped to frame

        // ---- Host side ----
        private SeqState _hostLast = SeqState.None;
        private long     _hostLastBroadcastMs;

        // ---- Client side ----
        private SeqState _clientState = SeqState.None;
        private uint     _focusPlayerId;           // whose ghost we frame (the host)
        private long     _clientLastPacketMs;      // for the "host vanished" safety timeout
        private bool     _spectating;
        private int      _camHandle;               // 0 == none
        private bool     _replayRequested;
        private string   _replayName = string.Empty;

        public CutsceneSync(Config cfg, NetworkCore net, PlayerSync players)
        {
            _cfg     = cfg;
            _net     = net;
            _players = players;
        }

        public bool IsSpectating => _spectating;

        // =================================================================
        //  HOST: detect the current scripted state and broadcast changes.
        // =================================================================
        public void HostUpdate()
        {
            if (!_net.IsHost || !_cfg.SyncCutscenes) return;

            SeqState now = DetectHostState();

            long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool changed = now != _hostLast;

            // Broadcast on every change immediately, and otherwise re-send a few
            // times a second while a sequence is active. The periodic re-send
            // keeps clients converged (and carries the cutscene playback time so
            // Replay mode can stay roughly in step) and acts as a heartbeat so a
            // client can tell the difference between "still in the scene" and
            // "host crashed mid-scene".
            if (changed || (now != SeqState.None && ms - _hostLastBroadcastMs > 500))
            {
                int cutsceneTime = 0;
                try
                {
                    if (now == SeqState.Cutscene)
                        cutsceneTime = Function.Call<int>(Hash.GET_CUTSCENE_TIME);
                }
                catch { }

                Broadcast(now, _net.LocalId, cutsceneTime, GetActiveCutsceneName());
                _hostLastBroadcastMs = ms;

                if (changed && now == SeqState.None)
                    Notify("Scene over — back to free roam.");
                else if (changed && now == SeqState.Cutscene)
                    Notify("Cutscene — your friend is watching along.");
            }

            _hostLast = now;
        }

        private SeqState DetectHostState()
        {
            try
            {
                // A real authored cutscene is the strongest signal.
                bool cutscene = Function.Call<bool>(Hash.IS_CUTSCENE_PLAYING)
                              || Function.Call<bool>(Hash.IS_CUTSCENE_ACTIVE);
                if (cutscene) return SeqState.Cutscene;

                // Otherwise, a faded-out screen with player control removed is the
                // engine's tell that a scripted beat (teleport, staged moment) is
                // happening. We mirror it so the client doesn't wander off or sit
                // on a mismatched screen.
                bool faded     = Function.Call<bool>(Hash.IS_SCREEN_FADED_OUT);
                bool controlOn = Function.Call<bool>(Hash.IS_PLAYER_CONTROL_ON, Game.Player);
                if (faded && !controlOn) return SeqState.ScriptedFade;
            }
            catch { /* native mismatch — fail safe to None */ }

            return SeqState.None;
        }

        // There is no reliable native to read the *name* of the cutscene that is
        // currently playing, and the name is what Replay mode needs. If you have
        // a way to know it (e.g. you maintain a mission->cutscene table, or you
        // hook the mission script), inject it here. By default we return empty,
        // which makes clients fall back to Spectate.
        private string GetActiveCutsceneName() => string.Empty;

        private void Broadcast(SeqState state, uint focusId, int cutsceneTimeMs, string name)
        {
            using (var w = new PacketWriter(PacketType.ScriptedSequenceState, _net.LocalId, 0))
            {
                w.Write((byte)state);
                w.Write(focusId);
                w.Write(cutsceneTimeMs);
                w.Write(name ?? string.Empty);
                _net.Broadcast(w);
            }
        }

        // =================================================================
        //  CLIENT: receive the host's scripted-state packets.
        // =================================================================
        public void ApplyRemote(PacketReader r)
        {
            if (_net.IsHost) return;

            SeqState state = (SeqState)r.ReadByte();
            uint focusId   = r.ReadUInt();
            int  cutMs     = r.ReadInt();
            string name    = r.ReadString();

            _clientState        = state;
            _focusPlayerId      = focusId;
            _clientLastPacketMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // Remember a replay name only if the host actually gave us one.
            if (!string.IsNullOrEmpty(name)) _replayName = name;
        }

        // =================================================================
        //  CLIENT: per-tick enforcement of the current scripted state.
        // =================================================================
        public void Update()
        {
            if (_net.IsHost || !_cfg.SyncCutscenes) return;

            // Safety: if the host stops reporting a live sequence for a few
            // seconds (crash / disconnect mid-scene), release the client rather
            // than leaving them frozen behind black bars forever.
            long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (_clientState != SeqState.None && ms - _clientLastPacketMs > 3000)
                _clientState = SeqState.None;

            bool wantSpectate = _clientState != SeqState.None;

            if (wantSpectate && !_spectating) EnterSpectate();
            else if (!wantSpectate && _spectating) ExitSpectate();

            if (_spectating) DriveSpectate();
        }

        // ---- Enter / drive / exit the spectate experience ----------------
        private void EnterSpectate()
        {
            _spectating = true;

            Ped me = Game.Player.Character;
            if (me != null && me.Exists())
            {
                // Park the client safely: no movement, no damage, no control, so
                // they can't blunder into the host's scene or die unattended.
                Function.Call(Hash.FREEZE_ENTITY_POSITION, me, true);
                me.IsInvincible = true;
                Function.Call(Hash.SET_PLAYER_CONTROL, Game.Player, false, 0);
            }

            // Experimental: try to actually play the cutscene locally.
            _replayRequested = false;
            if (ModeIsReplay() && !string.IsNullOrEmpty(_replayName))
            {
                try
                {
                    // flags '8' = the common "play synced scene" request flag in
                    // the GTA/RDR cutscene system; confirm against your natives.
                    Function.Call(Hash.REQUEST_CUTSCENE, _replayName, 8);
                    _replayRequested = true;
                }
                catch { _replayRequested = false; }
            }

            Notify(_replayRequested
                ? "Playing cutscene..."
                : "Cutscene (spectating your friend)...");
        }

        private void DriveSpectate()
        {
            // Letterbox every frame so it reads as a cinematic, not a freeze bug.
            if (_cfg.SpectateLetterbox) DrawLetterbox();

            // If we asked the engine to replay the real cutscene, start it as
            // soon as it has streamed in and then let the engine own the camera.
            if (_replayRequested)
            {
                try
                {
                    if (Function.Call<bool>(Hash.HAS_CUTSCENE_LOADED)
                        && !Function.Call<bool>(Hash.IS_CUTSCENE_PLAYING))
                    {
                        Function.Call(Hash.START_CUTSCENE, 0);
                    }
                }
                catch { }
                return; // engine drives its own cutscene camera
            }

            // Otherwise: point a scripted camera at the host's ghost so the client
            // watches the same moment unfold in the open world.
            FrameHostGhost();
        }

        private void FrameHostGhost()
        {
            // Find the host's ghost ped (PlayerSync owns it; we only read it).
            if (!_players.Remotes.TryGetValue(_focusPlayerId, out NetPlayer host)
                || host.GhostPedHandle == 0)
            {
                // No ghost yet — keep the letterbox/freeze, but we have nothing to
                // point a camera at, so leave the default camera alone this frame.
                return;
            }

            var ghost = new Ped(host.GhostPedHandle);
            if (!ghost.Exists()) return;

            Vector3 gp = ghost.Position;

            // Place the camera a few metres behind and above the ghost, looking at
            // roughly chest height. Heading 0 faces +Y, so forward = (-sin,cos).
            double rad = ghost.Heading * Math.PI / 180.0;
            Vector3 fwd = new Vector3(-(float)Math.Sin(rad), (float)Math.Cos(rad), 0f);
            Vector3 camPos = gp - fwd * 3.5f + new Vector3(0f, 0f, 1.6f);
            Vector3 lookAt = gp + new Vector3(0f, 0f, 0.4f);

            try
            {
                if (_camHandle == 0)
                {
                    _camHandle = Function.Call<int>(Hash.CREATE_CAM, "DEFAULT_SCRIPTED_CAMERA", true);
                    Function.Call(Hash.SET_CAM_ACTIVE, _camHandle, true);
                    Function.Call(Hash.RENDER_SCRIPT_CAMS, true, false, 0, true, false);
                }

                Function.Call(Hash.SET_CAM_COORD, _camHandle, camPos.X, camPos.Y, camPos.Z);
                Function.Call(Hash.POINT_CAM_AT_COORD, _camHandle, lookAt.X, lookAt.Y, lookAt.Z);
            }
            catch { /* camera natives mismatch — letterbox/freeze still apply */ }
        }

        private void ExitSpectate()
        {
            _spectating = false;

            // Tear down whichever path we took.
            try
            {
                if (_replayRequested && Function.Call<bool>(Hash.IS_CUTSCENE_ACTIVE))
                    Function.Call(Hash.STOP_CUTSCENE_IMMEDIATELY);
            }
            catch { }
            _replayRequested = false;

            try
            {
                if (_camHandle != 0)
                {
                    Function.Call(Hash.RENDER_SCRIPT_CAMS, false, false, 0, true, false);
                    Function.Call(Hash.DESTROY_CAM, _camHandle, false);
                    _camHandle = 0;
                }
            }
            catch { _camHandle = 0; }

            // Hand control back to the player.
            Ped me = Game.Player.Character;
            if (me != null && me.Exists())
            {
                Function.Call(Hash.FREEZE_ENTITY_POSITION, me, false);
                me.IsInvincible = false;
                Function.Call(Hash.SET_PLAYER_CONTROL, Game.Player, true, 0);
            }
        }

        // Two solid black bars, top and bottom. DRAW_RECT takes normalised
        // screen coords (0..1) and an RGBA colour and must be issued every frame.
        private static void DrawLetterbox()
        {
            try
            {
                Function.Call(Hash.DRAW_RECT, 0.5f, 0.06f, 1.0f, 0.12f, 0, 0, 0, 255);
                Function.Call(Hash.DRAW_RECT, 0.5f, 0.94f, 1.0f, 0.12f, 0, 0, 0, 255);
            }
            catch { }
        }

        private bool ModeIsReplay()
            => string.Equals(_cfg.CutsceneMode, "Replay", StringComparison.OrdinalIgnoreCase);

        // Called on shutdown so we never leave a player frozen behind black bars.
        public void Cleanup()
        {
            if (_spectating) { try { ExitSpectate(); } catch { } }
        }

        private static void Notify(string msg)
        {
            try { Function.Call(Hash._UI_FEED_POST_TICKER, msg, false, true); } catch { }
        }
    }
}
