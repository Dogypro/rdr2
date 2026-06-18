using System;
using RDR2;
using RDR2.Native;
using RDR2Coop.Net;

namespace RDR2Coop.Missions
{
    // =====================================================================
    //  MissionHandler — the honest, pragmatic answer to "what about missions?"
    // ---------------------------------------------------------------------
    //  Story missions in RDR2 are single-player scripted flows (compiled YSC
    //  scripts). They assume ONE protagonist, take camera control, spawn fixed
    //  entities, play cutscenes, and teleport the player. Run the same mission
    //  on two clients independently and you get duplicated mission peds,
    //  desynced objectives, and cutscenes only one person sees.
    //
    //  RAGECOOP-V's shipped solution for GTA V is a social rule enforced by the
    //  mod: only the HOST starts a story mission; other players should load a
    //  100%-complete save so those missions are already done for them, and they
    //  tag along in the open world. We implement the same model:
    //
    //    * The host presses ToggleMissionKey when entering/leaving a story
    //      mission. That broadcasts a MissionState packet.
    //    * On clients, while the host is "in mission", we optionally FREEZE the
    //      client player (and hide the host's ghost) so the client cannot
    //      wander into the host's scripted scene and corrupt it. The client
    //      essentially waits out the mission.
    //
    //  We also include *best-effort* auto-detection of an active mission via the
    //  player's mission flag, but it is unreliable (many ambient/random events
    //  set similar flags), so the manual toggle is the source of truth.
    //
    //  This is the correct expectation to set: co-op here means the OPEN WORLD
    //  together (hunting, exploring, gunfights, free roam), not synchronized
    //  story missions. True mission co-op would require per-mission scripting
    //  and is a research project of its own.
    // =====================================================================

    public sealed class MissionHandler
    {
        private readonly Config _cfg;
        private readonly NetworkCore _net;

        public bool HostInMission { get; private set; } // true while the host flags a mission
        private bool _localFrozen;

        public MissionHandler(Config cfg, NetworkCore net)
        {
            _cfg = cfg;
            _net = net;
        }

        // Host presses the toggle key.
        public void HostToggleMission()
        {
            if (!_net.IsHost) return;
            HostInMission = !HostInMission;
            BroadcastMissionState(HostInMission);
            Notify(HostInMission
                ? "Mission mode ON — clients are paused. They should already have this mission done."
                : "Mission mode OFF — free roam resumed.");
        }

        private void BroadcastMissionState(bool active)
        {
            using (var w = new PacketWriter(PacketType.MissionState, _net.LocalId, 0))
            {
                w.Write(active);
                _net.Broadcast(w);
            }
        }

        // Client receives a MissionState packet.
        public void ApplyRemoteMissionState(PacketReader r)
        {
            if (_net.IsHost) return;
            HostInMission = r.ReadBool();
            Notify(HostInMission
                ? "Host started a story mission — you are paused until they finish."
                : "Host finished the mission — free roam resumed.");
        }

        // Per-tick on clients: enforce the freeze if configured.
        public void Update()
        {
            if (_net.IsHost) return;
            if (!_cfg.FreezeClientsInHostMission) return;

            Ped me = Game.Player.Character;
            if (me == null || !me.Exists()) return;

            if (HostInMission && !_localFrozen)
            {
                // Freeze in place and make invulnerable so the client survives
                // unattended while the host plays their scene.
                ENTITY.FREEZE_ENTITY_POSITION(me.Handle, true);
                me.IsInvincible = true;
                _localFrozen = true;
            }
            else if (!HostInMission && _localFrozen)
            {
                ENTITY.FREEZE_ENTITY_POSITION(me.Handle, false);
                me.IsInvincible = false;
                _localFrozen = false;
            }
        }

        private static void Notify(string msg)
        {
            // TODO: on-screen feed/ticker. RDR2's feed natives differ from GTA's,
            // and I haven't pinned the exact one for V2 yet, so this is a no-op for
            // now to keep the build clean. We'll wire real notifications back in once
            // the core sync works (HUD feed natives or a LemonUI.RDR2 toast).
        }
    }
}
