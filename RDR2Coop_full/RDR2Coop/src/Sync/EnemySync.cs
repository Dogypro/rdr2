using System;
using System.Collections.Generic;
using RDR2;            // Ped, Entity, World, Model, Game
using RDR2.Math;       // Vector3
using RDR2.Native;     // PED, ENTITY, STREAMING
using RDR2Coop.Net;

namespace RDR2Coop.Sync
{
    // =====================================================================
    //  EnemySync — FIRST-PASS synced enemies for co-op shootouts.
    // ---------------------------------------------------------------------
    //  Host-authoritative. The HOST spawns and owns the enemy peds and is the
    //  single source of truth for their position / health / death. It
    //  broadcasts each enemy's state ~10x/sec. CLIENTS render puppet peds at
    //  those positions, and when their player shoots a puppet they report the
    //  damage back to the host, which applies it for real. The result then
    //  syncs back to everyone, so a kill shows up on both screens.
    //
    //  Deliberately minimal v1: enemies are PASSIVE (no fight-back AI yet) so
    //  we can confirm the *sync* itself — spawn, see, shoot, die together —
    //  before layering combat on top. Position is snapped, not interpolated.
    //  Expect jank; this is a skeleton to iterate on, not a finished feature.
    // =====================================================================
    public sealed class EnemySync
    {
        private readonly NetworkCore _net;

        // Host: the real enemy peds we own, keyed by an id we assign.
        private readonly Dictionary<uint, Ped> _hostEnemies = new Dictionary<uint, Ped>();
        private uint _nextEnemyId = 1;
        private long _lastBroadcastMs;

        // Client: puppet peds mirroring the host's enemies, keyed by enemy id.
        private readonly Dictionary<uint, Ped> _puppets = new Dictionary<uint, Ped>();
        // Client: the last authoritative health we were told per enemy, so we
        // can tell when OUR bullets lowered a puppet's health locally.
        private readonly Dictionary<uint, int> _authHealth = new Dictionary<uint, int>();

        public EnemySync(Config cfg, NetworkCore net)
        {
            _net = net;
        }

        // ----------------------- shared spawn helper ----------------------
        private static Ped SpawnBody(Vector3 pos, float heading)
        {
            // Try a gang model; fall back to Arthur's model (always loaded
            // during gameplay) if that name doesn't resolve on this build.
            Model model = new Model("G_M_M_UniDuster_01");
            model.Request(1000);
            if (!model.IsLoaded) { model = new Model("Player_Zero"); model.Request(1000); }
            if (!model.IsLoaded) return null;

            Ped p = World.CreatePed(model, pos, heading);
            STREAMING.SET_MODEL_AS_NO_LONGER_NEEDED((uint)model.Hash);
            if (p == null) return null;

            p.BlockPermanentEvents = true;                        // passive (no fleeing) for v1
            PED.SET_BLOCKING_OF_NON_TEMPORARY_EVENTS(p.Handle, true);
            ENTITY.SET_ENTITY_AS_MISSION_ENTITY(p.Handle, true, true);
            p.IsInvincible = false;                               // must be shootable
            return p;
        }

        // ============================== HOST ==============================

        // Host: drop a wave of enemies a few metres in front of the host.
        // Bound to a key in CoopMain. No-op on clients (host owns enemies).
        public void SpawnWave(int count)
        {
            if (!_net.IsHost) return;
            Ped me = Game.Player.Character;
            if (me == null || !me.Exists()) return;

            double rad    = me.Heading * Math.PI / 180.0;
            Vector3 fwd   = new Vector3(-(float)Math.Sin(rad), (float)Math.Cos(rad), 0f);
            Vector3 right = new Vector3((float)Math.Cos(rad),  (float)Math.Sin(rad), 0f);
            Vector3 basePos = me.Position + fwd * 8f;

            for (int i = 0; i < count; i++)
            {
                Vector3 pos = basePos + right * ((i - count / 2) * 1.5f);
                Ped p = SpawnBody(pos, me.Heading + 180f);
                if (p == null) continue;
                _hostEnemies[_nextEnemyId++] = p;
            }
        }

        // Host: broadcast every enemy's state at a steady rate, and retire
        // enemies once they're dead.
        public void HostUpdate()
        {
            if (!_net.IsHost) return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastBroadcastMs < 100) return; // ~10 Hz
            _lastBroadcastMs = now;

            List<uint> retire = null;
            foreach (var kv in _hostEnemies)
            {
                Ped p     = kv.Value;
                bool gone = p == null || !p.Exists();
                bool dead = gone || p.IsDead || p.Health <= 0;

                _net.BroadcastEnemyState(new EnemyStateData
                {
                    Id        = kv.Key,
                    X         = gone ? 0f  : p.Position.X,
                    Y         = gone ? 0f  : p.Position.Y,
                    Z         = gone ? 0f  : p.Position.Z,
                    Heading   = gone ? 0f  : p.Heading,
                    Health    = gone ? 0   : p.Health,
                    MaxHealth = gone ? 100 : p.MaxHealth,
                    Dead      = dead,
                });

                if (dead)
                {
                    if (retire == null) retire = new List<uint>();
                    retire.Add(kv.Key);
                }
            }

            if (retire != null)
            {
                foreach (var id in retire)
                {
                    if (_hostEnemies.TryGetValue(id, out var p) && p != null && p.Exists() && p.IsDead)
                        p.Delete();
                    _hostEnemies.Remove(id);
                }
            }
        }

        // Host: a client reported it dealt damage to an enemy. Apply it for real.
        public void ApplyHit(uint enemyId, int damage)
        {
            if (!_net.IsHost) return;
            if (!_hostEnemies.TryGetValue(enemyId, out var p)) return;
            if (p == null || !p.Exists()) return;

            int h = p.Health - Math.Max(0, damage);
            p.Health = h > 0 ? h : 0; // 0 kills the ped
        }

        // ============================= CLIENT =============================

        // Client: a fresh authoritative snapshot for one enemy arrived.
        public void OnEnemyState(in EnemyStateData data)
        {
            if (_net.IsHost) return;

            if (data.Dead)
            {
                if (_puppets.TryGetValue(data.Id, out var dp))
                {
                    if (dp != null && dp.Exists()) dp.Delete();
                    _puppets.Remove(data.Id);
                }
                _authHealth.Remove(data.Id);
                return;
            }

            if (!_puppets.TryGetValue(data.Id, out var p) || p == null || !p.Exists())
            {
                p = SpawnBody(new Vector3(data.X, data.Y, data.Z), data.Heading);
                if (p == null) return;
                _puppets[data.Id] = p;
            }

            // Snap to the authoritative transform (v1: no interpolation yet).
            p.Position = new Vector3(data.X, data.Y, data.Z);
            p.Heading  = data.Heading;

            // Remember authoritative health, and pin local health to it so an
            // earlier frame's local hit doesn't linger.
            _authHealth[data.Id] = data.Health;
            if (p.Health > data.Health) p.Health = data.Health;
        }

        // Client: detect damage our player dealt to puppets and report it home.
        public void ClientUpdate()
        {
            if (_net.IsHost) return;
            if (_puppets.Count == 0) return;

            // Collect first, send after, so we don't mutate while enumerating.
            List<KeyValuePair<uint, int>> hits = null;
            foreach (var kv in _puppets)
            {
                Ped p = kv.Value;
                if (p == null) continue;

                int auth = _authHealth.TryGetValue(kv.Key, out var a) ? a : 100;

                if (!p.Exists() || p.IsDead || p.Health <= 0)
                {
                    // We dropped it locally before the host confirmed — report a
                    // lethal hit; the host makes the death official.
                    if (hits == null) hits = new List<KeyValuePair<uint, int>>();
                    hits.Add(new KeyValuePair<uint, int>(kv.Key, Math.Max(auth, 1)));
                    continue;
                }

                if (p.Health < auth)
                {
                    if (hits == null) hits = new List<KeyValuePair<uint, int>>();
                    hits.Add(new KeyValuePair<uint, int>(kv.Key, auth - p.Health));
                    // Reset to authoritative so we don't double-report this drop.
                    p.Health = auth;
                }
            }

            if (hits != null)
                foreach (var kv in hits)
                    _net.SendEnemyHit(kv.Key, kv.Value);
        }

        public void Cleanup()
        {
            foreach (var kv in _hostEnemies)
                if (kv.Value != null && kv.Value.Exists()) kv.Value.Delete();
            _hostEnemies.Clear();

            foreach (var kv in _puppets)
                if (kv.Value != null && kv.Value.Exists()) kv.Value.Delete();
            _puppets.Clear();
            _authHealth.Clear();
        }
    }
}
