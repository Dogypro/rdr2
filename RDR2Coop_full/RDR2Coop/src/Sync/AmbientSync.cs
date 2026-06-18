using System;
using System.Collections.Generic;
using RDR2;            // Ped, Entity, World, Model, Game
using RDR2.Math;       // Vector3
using RDR2.Native;     // ENTITY, PED, STREAMING
using RDR2Coop.Net;

namespace RDR2Coop.Sync
{
    // =====================================================================
    //  AmbientSync — suppress / scrub / recreate ambient-world mirror.
    // ---------------------------------------------------------------------
    //  The host's game runs normally and is the single source of truth for the
    //  ambient crowd. Each pass the HOST scans its nearby ambient peds and
    //  broadcasts their model + transform. Each CLIENT has already starved its
    //  own crowd-maker (PopulationControl) and now (a) SCRUBS any stray ambient
    //  ped the engine still spawned, and (b) RECREATES the host's peds as
    //  script-owned puppets via CreatePed — the exact same path F7 uses, so the
    //  scrubber leaves them alone.
    //
    //  This is host-authoritative and one-directional for the ambient crowd
    //  (host -> clients). Client-side damage to ambient puppets is NOT synced
    //  back in v1 (only ENEMY peds do the hit-report round-trip). Ambient
    //  puppets are passive scenery that mirror where the host's crowd is.
    //
    //  ----------------------------------------------------------------------
    //  HONEST LIMITS baked into this file — do not expect more than these:
    //   * Puppets get MODEL + POSITION + HEADING only. No walk-cycle, scenario,
    //     task or animation transfers, so they SLIDE / T-pose rather than live.
    //   * GetAllPeds() is the historically crash-prone pool call. We throttle it
    //     (ScanIntervalMs) and wrap it, but AccessViolation CTDs are possible.
    //     Requires SHRDR2DotNet V2 2.2.0+ (older builds crash on it).
    //   * The scrubber protects the player, the player's mount, mission entities
    //     and our own puppets. If a native name below is wrong on your build it
    //     could delete something it shouldn't — TEST IN AN EMPTY FIELD FIRST and
    //     NEVER run during a story mission.
    //   * Dense towns (Saint Denis) will swamp this on a home connection.
    //
    //  NATIVE-NAME WARNING: ENTITY.IS_ENTITY_A_MISSION_ENTITY,
    //  ENTITY.GET_ENTITY_MODEL and PED.GET_MOUNT are used as guards. If any
    //  fails to compile, find the real name in RDR2/Native/NativeDecl.cs or at
    //  https://alloc8or.re/rdr3/nativedb/ and fix the one call. World.GetAllPeds
    //  is confirmed to exist in V2 2.2.0.
    // =====================================================================
    public sealed class AmbientSync
    {
        private readonly NetworkCore _net;

        // How often either side is allowed to walk the ped pool. GetAllPeds is
        // expensive and historically crashy, so we keep this well above frame
        // rate. ~6-7 Hz.
        private const long ScanIntervalMs = 150;

        // Host: only mirror ambient peds within this radius, capped in count, to
        // bound bandwidth. Clients scrub within a slightly larger radius.
        private const float HostScanRadius  = 80f;
        private const int   HostMaxPeds     = 40;
        private const float ClientScrubRadius = 120f;

        // ---- HOST state ----
        private readonly Dictionary<int, uint> _handleToId = new Dictionary<int, uint>();
        private uint _nextId = 1;
        private long _lastScanMs;

        // ---- CLIENT state ----
        private readonly Dictionary<uint, Ped>  _puppets    = new Dictionary<uint, Ped>();
        private readonly Dictionary<uint, uint> _puppetModel = new Dictionary<uint, uint>();
        private long _lastScrubMs;

        public AmbientSync(Config cfg, NetworkCore net)
        {
            _net = net;
        }

        // ============================== HOST ==============================

        // Host: scan nearby ambient peds, broadcast them, and emit "gone"
        // packets for peds that left. No-op on clients.
        public void HostUpdate()
        {
            if (!_net.IsHost) return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastScanMs < ScanIntervalMs) return;
            _lastScanMs = now;

            Ped me = Game.Player.Character;
            if (me == null || !me.Exists()) return;
            Vector3 origin = me.Position;
            int myMount = SafeGetMount(me.Handle);

            Ped[] all = SafeGetAllPeds();
            if (all == null) return;

            var seen = new HashSet<int>();
            int sent = 0;

            foreach (Ped p in all)
            {
                if (sent >= HostMaxPeds) break;
                if (p == null || !p.Exists()) continue;

                int h = p.Handle;
                if (h == me.Handle || h == myMount) continue;      // never us / our horse
                if (IsProtected(h)) continue;                      // mission / important NPCs, our own spawns
                if (Dist(origin, p.Position) > HostScanRadius) continue;

                uint id;
                if (!_handleToId.TryGetValue(h, out id))
                {
                    id = _nextId++;
                    _handleToId[h] = id;
                }
                seen.Add(h);
                sent++;

                _net.BroadcastAmbientPed(new AmbientPedData
                {
                    Id        = id,
                    ModelHash = (uint)ENTITY.GET_ENTITY_MODEL(h),
                    X = p.Position.X, Y = p.Position.Y, Z = p.Position.Z,
                    Heading   = p.Heading,
                    Health    = p.Health,
                    Dead      = false,
                });
            }

            // Anything we were tracking but didn't see this pass has left our
            // radius or despawned: tell clients to drop its puppet.
            List<int> gone = null;
            foreach (var kv in _handleToId)
            {
                if (seen.Contains(kv.Key)) continue;
                if (gone == null) gone = new List<int>();
                gone.Add(kv.Key);
                _net.BroadcastAmbientPed(new AmbientPedData { Id = kv.Value, Dead = true });
            }
            if (gone != null)
                foreach (int h in gone) _handleToId.Remove(h);
        }

        // ============================= CLIENT =============================

        // Client: an ambient-ped snapshot arrived from the host.
        public void OnAmbientState(in AmbientPedData data)
        {
            if (_net.IsHost) return;

            if (data.Dead)
            {
                if (_puppets.TryGetValue(data.Id, out var dp))
                {
                    if (dp != null && dp.Exists()) dp.Delete();
                    _puppets.Remove(data.Id);
                }
                _puppetModel.Remove(data.Id);
                return;
            }

            // Recreate (or re-create on model change) then snap to transform.
            bool haveModel = _puppetModel.TryGetValue(data.Id, out var curModel);
            bool exists = _puppets.TryGetValue(data.Id, out var p) && p != null && p.Exists();

            if (!exists || !haveModel || curModel != data.ModelHash)
            {
                if (exists && p != null && p.Exists()) p.Delete();   // model changed -> respawn
                p = SpawnPuppet(data.ModelHash, new Vector3(data.X, data.Y, data.Z), data.Heading);
                if (p == null) return;
                _puppets[data.Id]     = p;
                _puppetModel[data.Id] = data.ModelHash;
            }

            p.Position = new Vector3(data.X, data.Y, data.Z);
            p.Heading  = data.Heading;
            if (data.Health > 0 && p.Health != data.Health) p.Health = data.Health;
        }

        // Client: delete stray ambient peds the engine spawned despite the
        // population limiters. Protects the player, the mount, mission entities,
        // and every puppet we own. No-op on the host.
        public void ClientScrub()
        {
            if (_net.IsHost) return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastScrubMs < ScanIntervalMs) return;
            _lastScrubMs = now;

            Ped me = Game.Player.Character;
            if (me == null || !me.Exists()) return;
            Vector3 origin = me.Position;
            int myMount = SafeGetMount(me.Handle);

            // Build the set of handles we must never delete (our puppets).
            var ours = new HashSet<int>();
            foreach (var kv in _puppets)
                if (kv.Value != null && kv.Value.Exists()) ours.Add(kv.Value.Handle);

            Ped[] all = SafeGetAllPeds();
            if (all == null) return;

            foreach (Ped p in all)
            {
                if (p == null || !p.Exists()) continue;
                int h = p.Handle;

                if (h == me.Handle || h == myMount) continue;   // player / horse
                if (ours.Contains(h)) continue;                  // our puppets
                if (IsProtected(h)) continue;                    // mission / important NPCs
                if (Dist(origin, p.Position) > ClientScrubRadius) continue;

                // Everything left is a stray ambient ped: erase it before it's
                // really visible. The host's crowd is shown via our puppets.
                p.Delete();
            }
        }

        // ============================ helpers =============================

        // A ped we must not touch: mission/important NPCs and our own
        // script-spawned peds (enemies, ghosts, ambient puppets) which are all
        // flagged as mission entities when created.
        private static bool IsProtected(int handle)
        {
            try { return ENTITY.IS_ENTITY_A_MISSION_ENTITY(handle); }
            catch { return true; } // if we can't tell, assume protected (safe)
        }

        // Player's current mount (horse), 0 if none. Wrapped because the native
        // name is the most likely to differ between V2 builds.
        private static int SafeGetMount(int playerHandle)
        {
            try { return PED.GET_MOUNT(playerHandle); }
            catch { return 0; }
        }

        // GetAllPeds is the crash-prone pool call. Wrap it; on any fault return
        // null so the caller simply skips this pass instead of dying.
        private static Ped[] SafeGetAllPeds()
        {
            try { return World.GetAllPeds(); }
            catch { return null; }
        }

        private static Ped SpawnPuppet(uint modelHash, Vector3 pos, float heading)
        {
            Model model = new Model(unchecked((int)modelHash));  // API Hash is int-based; cast from our uint
            model.Request(800);
            if (!model.IsLoaded) return null;

            Ped p = World.CreatePed(model, pos, heading);
            STREAMING.SET_MODEL_AS_NO_LONGER_NEEDED(modelHash);
            if (p == null) return null;

            // Make it inert scenery: no AI, no wandering, and flag it as a
            // mission entity so OUR OWN scrubber (mission-entity guard) spares it.
            p.BlockPermanentEvents = true;
            PED.SET_BLOCKING_OF_NON_TEMPORARY_EVENTS(p.Handle, true);
            ENTITY.SET_ENTITY_AS_MISSION_ENTITY(p.Handle, true, true);
            p.IsInvincible = true;   // ambient puppets aren't part of combat in v1
            return p;
        }

        private static float Dist(Vector3 a, Vector3 b)
        {
            float dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
            return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        public void Cleanup()
        {
            foreach (var kv in _puppets)
                if (kv.Value != null && kv.Value.Exists()) kv.Value.Delete();
            _puppets.Clear();
            _puppetModel.Clear();
            _handleToId.Clear();
        }
    }
}
