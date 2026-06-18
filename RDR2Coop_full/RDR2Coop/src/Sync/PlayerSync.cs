using System;
using System.Collections.Generic;
using RDR2;            // ScriptHookRDR2DotNet API (Ped, Entity, World, Model, Game, ...)
using RDR2.Math;       // Vector3
using RDR2.Native;     // category native classes: PED, ENTITY, TASK, PLAYER, STREAMING, ...
using RDR2Coop.Net;

namespace RDR2Coop.Sync
{
    // =====================================================================
    //  PORTED TO ScriptHookRDR2DotNet V2 (Halen84 fork).
    // ---------------------------------------------------------------------
    //  V2 removed the old `Function.Call(Hash.X, ...)` style. Natives are now
    //  static methods grouped by category, e.g. PED.SET_PED_CAN_RAGDOLL(...),
    //  ENTITY.SET_ENTITY_AS_MISSION_ENTITY(...). Entities are passed by their
    //  integer .Handle. A few RDR2-specific natives (the mount one especially)
    //  and the current-weapon out-param are flagged below; if any of these
    //  category names is wrong it'll be an easy one-line fix.
    // =====================================================================

    public sealed class PlayerSync
    {
        private readonly Config _cfg;
        private readonly NetworkCore _net;

        // All remote players, keyed by their network id.
        private readonly Dictionary<uint, NetPlayer> _remotes = new Dictionary<uint, NetPlayer>();
        public IReadOnlyDictionary<uint, NetPlayer> Remotes => _remotes;

        // Outbound send pacing.
        private long _lastSendMs;

        // DEBUG: handle of the test ghost spawned by ToggleDebugGhost (0 = none).
        private int _debugGhostHandle;

        public PlayerSync(Config cfg, NetworkCore net)
        {
            _cfg = cfg;
            _net = net;
        }

        // -----------------------------------------------------------------
        //  Inbound: a PlayerState packet arrived for some remote player.
        // -----------------------------------------------------------------
        public void OnRemoteState(in PlayerStateData data)
        {
            if (data.Id == _net.LocalId) return; // never ghost ourselves

            if (!_remotes.TryGetValue(data.Id, out var np))
            {
                np = new NetPlayer(data.Id, $"Player{data.Id}");
                _remotes[data.Id] = np;
            }
            np.PushSnapshot(data);
        }

        public void RemoveRemote(uint id)
        {
            if (_remotes.TryGetValue(id, out var np))
            {
                DeleteGhost(np);
                _remotes.Remove(id);
            }
        }

        // -----------------------------------------------------------------
        //  Per-tick: (1) broadcast our own state at the configured rate,
        //            (2) drive every remote ghost toward its interpolated pose.
        // -----------------------------------------------------------------
        public void Update()
        {
            SendLocalState();
            DriveGhosts();
        }

        // ---- (1) Local player -> network -------------------------------
        private void SendLocalState()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int periodMs = 1000 / Math.Max(1, _cfg.PlayerSyncRateHz);
            if (now - _lastSendMs < periodMs) return;
            _lastSendMs = now;

            Ped me = Game.Player.Character;
            if (me == null || !me.Exists()) return;

            Vector3 pos = me.Position;
            Vector3 vel = me.Velocity;

            var data = new PlayerStateData
            {
                Id         = _net.LocalId,
                X = pos.X, Y = pos.Y, Z = pos.Z,
                Heading    = me.Heading,
                VX = vel.X, VY = vel.Y, VZ = vel.Z,
                Health     = me.Health,
                MaxHealth  = me.MaxHealth,
                ModelHash  = (uint)me.Model.Hash,
                WeaponHash = GetCurrentWeapon(me),
                MoveState  = (byte)ClassifyMovement(vel, me),
                OnMount    = IsOnMount(me),
                MountModelHash = (uint)GetMountModel(me),
                IsAiming   = IsAiming(),
                IsRagdoll  = me.IsRagdoll,
                IsDead     = me.IsDead,
            };

            _net.SendPlayerState(data);
        }

        // ---- (2) Network -> remote ghost peds --------------------------
        private void DriveGhosts()
        {
            foreach (var kv in _remotes)
            {
                NetPlayer np = kv.Value;
                if (!np.HasData) continue;

                if (!np.TryGetInterpolated(_cfg.InterpolationDelayMs,
                        out float x, out float y, out float z,
                        out float heading, out PlayerStateData latest))
                    continue;

                EnsureGhost(np, latest);
                Ped ghost = GhostPed(np);
                if (ghost == null || !ghost.Exists()) continue;

                // --- Apply transform ---
                ghost.Position = new Vector3(x, y, z);
                ghost.Heading  = heading;

                // --- Apply vitals ---
                if (ghost.MaxHealth != latest.MaxHealth) ghost.MaxHealth = latest.MaxHealth;
                if (ghost.Health   != latest.Health)     ghost.Health    = Math.Max(0, latest.Health);

                // --- Apply pose / animation ---
                ApplyDeathAndRagdoll(np, ghost, latest);
                if (!latest.IsDead && !latest.IsRagdoll)
                    ApplyLocomotion(ghost, (MoveState)latest.MoveState, heading);

                // --- Mount handling ---
                ApplyMount(np, ghost, latest);
            }
        }

        // -----------------------------------------------------------------
        //  Ghost lifecycle
        // -----------------------------------------------------------------
        private void EnsureGhost(NetPlayer np, in PlayerStateData data)
        {
            Ped existing = GhostPed(np);
            bool needsRespawn = existing == null || !existing.Exists()
                                 || np.LastModelHash != data.ModelHash;

            if (!needsRespawn) return;

            // Model changed (or first spawn): tear down and rebuild.
            if (existing != null && existing.Exists()) DeleteGhost(np);

            // Always render remote players as Arthur Morgan (Player_Zero),
            // no matter what model their own game reported.
            var model = new Model("Player_Zero");
            model.Request(1000);
            if (!model.IsLoaded) return; // try again next tick

            // First time we're spawning this player (existing == null)? Drop them
            // right next to you so you SEE them arrive — instant confirmation the
            // connection worked. After this, normal sync moves them to wherever
            // they actually are. (If they're standing near you, they just stay.)
            Vector3 spawnPos;
            Ped me0 = Game.Player.Character;
            if (existing == null && me0 != null && me0.Exists())
            {
                double rad = me0.Heading * Math.PI / 180.0;
                Vector3 rightish = new Vector3((float)Math.Cos(rad), (float)Math.Sin(rad), 0f);
                spawnPos = me0.Position + rightish * 2f;
            }
            else
            {
                spawnPos = new Vector3(data.X, data.Y, data.Z);
            }

            Ped ped = World.CreatePed(model, spawnPos, data.Heading);
            STREAMING.SET_MODEL_AS_NO_LONGER_NEEDED((uint)model.Hash);
            if (ped == null) return;

            // Make it a passive marionette: it must never wander, react, take
            // part in the world's AI, or get culled by the population manager.
            ped.BlockPermanentEvents = true;                                  // ignore ambient stimuli
            PED.SET_PED_CAN_RAGDOLL(ped.Handle, false);                       // we drive ragdoll ourselves
            PED.SET_BLOCKING_OF_NON_TEMPORARY_EVENTS(ped.Handle, true);
            ENTITY.SET_ENTITY_AS_MISSION_ENTITY(ped.Handle, true, true);      // don't despawn
            ped.IsInvincible = false; // let them visibly take hits; flip to true if you prefer

            np.GhostPedHandle = ped.Handle;
            np.LastModelHash  = data.ModelHash;
        }

        private void ApplyLocomotion(Ped ghost, MoveState state, float heading)
        {
            // We are teleporting position every frame, so we only need the ped
            // to *play the matching animation in place*. Driving its desired
            // heading + a walk/run task whose target is just ahead of it gives a
            // convincing gait without the ped's own pathfinding moving it.
            PED.SET_PED_DESIRED_HEADING(ghost.Handle, heading);

            float speed;
            switch (state)
            {
                case MoveState.Walk:   speed = 1.0f; break;
                case MoveState.Run:    speed = 2.0f; break;
                case MoveState.Sprint: speed = 3.0f; break;
                default:               speed = 0.0f; break; // idle
            }

            if (speed <= 0f)
            {
                // Stand still: clear any movement task.
                TASK.CLEAR_PED_TASKS(ghost.Handle, true, true);
                return;
            }

            // Aim a short distance ahead along the heading so the locomotion
            // animation tree picks the right walk/run/sprint clip.
            double rad = (heading + 90.0) * Math.PI / 180.0;
            Vector3 ahead = ghost.Position + new Vector3(
                (float)Math.Cos(rad) * 2f, (float)Math.Sin(rad) * 2f, 0f);

            TASK.TASK_GO_STRAIGHT_TO_COORD(ghost.Handle,
                          ahead.X, ahead.Y, ahead.Z, speed,
                          -1 /*time*/, ghost.Heading, 0.1f /*targetRadius*/, 0);
        }

        private void ApplyDeathAndRagdoll(NetPlayer np, Ped ghost, in PlayerStateData data)
        {
            if (data.IsDead && !np.WasDead)
            {
                ghost.Health = 0;
                np.WasDead = true;
            }
            else if (!data.IsDead && np.WasDead)
            {
                // Remote respawned — easiest reliable path is to rebuild the ghost.
                DeleteGhost(np);
                np.WasDead = false;
            }

            if (data.IsRagdoll && !np.WasRagdoll && !data.IsDead)
            {
                PED.SET_PED_CAN_RAGDOLL(ghost.Handle, true);
                // ~10s natural ragdoll; CFG could expose the constants.
                PED.SET_PED_TO_RAGDOLL(ghost.Handle, 10000, 10000, 0, true, true, "");
            }
            np.WasRagdoll = data.IsRagdoll;
        }

        // -----------------------------------------------------------------
        //  Mount (horse) handling. In RDR2 horses are mounts, not vehicles, so
        //  we spawn a ghost horse and seat the ghost rider on it. This is the
        //  jankiest area in practice; expect to iterate on the exact natives.
        // -----------------------------------------------------------------
        private void ApplyMount(NetPlayer np, Ped ghost, in PlayerStateData data)
        {
            if (data.OnMount)
            {
                Ped mount = GhostMount(np);
                bool need = mount == null || !mount.Exists() || np.LastMountModel != data.MountModelHash;
                if (need)
                {
                    if (mount != null && mount.Exists()) DeleteMount(np);
                    var m = new Model((int)data.MountModelHash);
                    m.Request(1000);
                    if (!m.IsLoaded) return;
                    Ped horse = World.CreatePed(m, ghost.Position, data.Heading);
                    STREAMING.SET_MODEL_AS_NO_LONGER_NEEDED((uint)m.Hash);
                    if (horse == null) return;
                    horse.BlockPermanentEvents = true;
                    ENTITY.SET_ENTITY_AS_MISSION_ENTITY(horse.Handle, true, true);
                    np.GhostMountHandle = horse.Handle;
                    np.LastMountModel   = data.MountModelHash;
                    // Seat the rider. SET_PED_ONTO_MOUNT is the RDR2-specific call;
                    // FLAG: confirm the exact name/category in your native list
                    // (it may be _SET_PED_ONTO_MOUNT).
                    PED.SET_PED_ONTO_MOUNT(ghost.Handle, horse.Handle, -1, true);
                }
                // Keep horse glued under the rider (we drive the rider's coords).
                Ped h = GhostMount(np);
                if (h != null && h.Exists())
                {
                    h.Position = ghost.Position;
                    h.Heading  = data.Heading;
                }
            }
            else if (np.GhostMountHandle != 0)
            {
                DeleteMount(np); // dismounted
            }
        }

        // -----------------------------------------------------------------
        //  Local-ped state readers (these wrap the few fiddly natives).
        // -----------------------------------------------------------------
        private static uint GetCurrentWeapon(Ped p)
        {
            // FLAG: GET_CURRENT_PED_WEAPON has an out-param, and V2 removed the
            // OutputArgument class. Returning 0 (no held-weapon sync) for now so
            // the build is clean; we'll restore it once core sync works (either a
            // managed p.Weapons API or V2's out-param convention).
            return 0u;
        }

        private static MoveState ClassifyMovement(Vector3 vel, Ped p)
        {
            // Derive gait from horizontal speed. Cheap and good enough; a more
            // faithful version would read the ped's actual move-blend ratio.
            float speed = (float)Math.Sqrt(vel.X * vel.X + vel.Y * vel.Y);
            if (speed < 0.5f) return MoveState.Idle;
            if (speed < 2.0f) return MoveState.Walk;
            if (speed < 4.5f) return MoveState.Run;
            return MoveState.Sprint;
        }

        private static bool IsOnMount(Ped p)
            => PED.IS_PED_ON_MOUNT(p.Handle);

        private static int GetMountModel(Ped p)
        {
            if (!IsOnMount(p)) return 0;
            int mount = PED.GET_MOUNT(p.Handle);
            if (mount == 0) return 0;
            return (int)ENTITY.GET_ENTITY_MODEL(mount);
        }

        private static bool IsAiming()
            => PLAYER.IS_PLAYER_FREE_AIMING(Game.Player.Handle);

        // -----------------------------------------------------------------
        //  Handle helpers (int handle -> managed Ped wrapper).
        // -----------------------------------------------------------------
        private static Ped Wrap(int handle) => handle == 0 ? null : new Ped(handle);
        private Ped GhostPed(NetPlayer np)   => Wrap(np.GhostPedHandle);
        private Ped GhostMount(NetPlayer np) => Wrap(np.GhostMountHandle);

        private void DeleteGhost(NetPlayer np)
        {
            Ped p = GhostPed(np);
            if (p != null && p.Exists()) { p.Delete(); }
            np.GhostPedHandle = 0;
            DeleteMount(np);
        }

        private void DeleteMount(NetPlayer np)
        {
            Ped m = GhostMount(np);
            if (m != null && m.Exists()) { m.Delete(); }
            np.GhostMountHandle = 0;
            np.LastMountModel   = 0;
        }

        // -----------------------------------------------------------------
        //  DEBUG: spawn (or remove) one test ghost right in front of you, using
        //  the same spawn + setup calls a real remote ghost uses. Purely to
        //  confirm the body actually appears in-game, solo. Toggled with a key.
        // -----------------------------------------------------------------
        public void ToggleDebugGhost()
        {
            // Already up? Remove it.
            if (_debugGhostHandle != 0)
            {
                var old = new Ped(_debugGhostHandle);
                if (old.Exists()) old.Delete();
                _debugGhostHandle = 0;
                return;
            }

            Ped me = Game.Player.Character;
            if (me == null || !me.Exists()) return;

            // 3 metres in front of you, turned to face you.
            double rad = me.Heading * Math.PI / 180.0;
            Vector3 fwd = new Vector3(-(float)Math.Sin(rad), (float)Math.Cos(rad), 0f);
            Vector3 spawnPos = me.Position + fwd * 3f;

            // Reuse your own model — guaranteed already loaded.
            Model model = me.Model;
            model.Request(1000);
            if (!model.IsLoaded) return;

            Ped ghost = World.CreatePed(model, spawnPos, me.Heading + 180f);
            STREAMING.SET_MODEL_AS_NO_LONGER_NEEDED((uint)model.Hash);
            if (ghost == null) return;

            ghost.BlockPermanentEvents = true;
            PED.SET_PED_CAN_RAGDOLL(ghost.Handle, false);
            PED.SET_BLOCKING_OF_NON_TEMPORARY_EVENTS(ghost.Handle, true);
            ENTITY.SET_ENTITY_AS_MISSION_ENTITY(ghost.Handle, true, true);
            ghost.IsInvincible = true;

            _debugGhostHandle = ghost.Handle;
        }

        // Called on shutdown to clean every ghost out of the world.
        public void Cleanup()
        {
            if (_debugGhostHandle != 0)
            {
                var dbg = new Ped(_debugGhostHandle);
                if (dbg.Exists()) dbg.Delete();
                _debugGhostHandle = 0;
            }
            foreach (var kv in _remotes) DeleteGhost(kv.Value);
            _remotes.Clear();
        }
    }
}
