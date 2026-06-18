using System;
using RDR2;
using RDR2.Native;
using RDR2Coop.Net;

namespace RDR2Coop.Sync
{
    // =====================================================================
    //  WorldSync — keep the shared "stage" consistent.
    // ---------------------------------------------------------------------
    //  Time of day and weather are cheap, global, and high-impact, so they are
    //  the first things worth syncing. The HOST is authoritative: it reads its
    //  own clock/weather every WorldSyncIntervalMs and broadcasts them; clients
    //  apply whatever the host sends and otherwise leave the world alone.
    //
    //  Deliberately NOT synced here (and why):
    //   * Ambient NPCs / animals — each client's engine spawns its own ambient
    //     population non-deterministically. Forcing them to match would mean
    //     puppeting hundreds of peds across the network; not worth it. Accept
    //     that background crowds differ per machine.
    //   * Wanted level — off by default. It is per-client and tangled up with
    //     local law AI; sharing it cleanly is hard. The hook is here if you
    //     want to experiment (SyncWantedLevel).
    // =====================================================================

    public sealed class WorldSync
    {
        private readonly Config _cfg;
        private readonly NetworkCore _net;
        private long _lastBroadcastMs;

        public WorldSync(Config cfg, NetworkCore net)
        {
            _cfg = cfg;
            _net = net;
        }

        // Host side: periodically push the canonical world state.
        public void HostUpdate()
        {
            if (!_net.IsHost) return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastBroadcastMs < _cfg.WorldSyncIntervalMs) return;
            _lastBroadcastMs = now;

            int hours   = Function.Call<int>(Hash.GET_CLOCK_HOURS);
            int minutes = Function.Call<int>(Hash.GET_CLOCK_MINUTES);
            int seconds = Function.Call<int>(Hash.GET_CLOCK_SECONDS);

            // Weather in RDR2 is identified by a hash. GET_PREV_WEATHER_TYPE_HASH
            // returns the currently-settled weather; confirm the native name.
            uint weather = (uint)Function.Call<int>(Hash.GET_PREV_WEATHER_TYPE_HASH_NAME);

            int wanted = _cfg.SyncWantedLevel
                ? Function.Call<int>(Hash.GET_PLAYER_WANTED_LEVEL, Game.Player)
                : 0;

            using (var w = new PacketWriter(PacketType.WorldState, _net.LocalId, 0))
            {
                w.Write((byte)hours);
                w.Write((byte)minutes);
                w.Write((byte)seconds);
                w.Write(weather);
                w.Write((byte)wanted);
                _net.Broadcast(w);
            }
        }

        // Client side: a WorldState packet arrived — apply it.
        public void ApplyRemote(PacketReader r)
        {
            if (_net.IsHost) return; // host owns the truth; ignore echoes

            int  hours   = r.ReadByte();
            int  minutes = r.ReadByte();
            int  seconds = r.ReadByte();
            uint weather = r.ReadUInt();
            int  wanted  = r.ReadByte();

            if (_cfg.SyncTime)
                Function.Call(Hash.SET_CLOCK_TIME, hours, minutes, seconds);

            if (_cfg.SyncWeather && weather != 0)
            {
                // Hard-set the weather to the host's. A nicer version would
                // TRANSITION to it over a couple seconds to avoid a visible pop.
                Function.Call(Hash.SET_CURR_WEATHER_STATE, weather, weather, 0.0f, false);
            }

            if (_cfg.SyncWantedLevel)
            {
                Function.Call(Hash.SET_PLAYER_WANTED_LEVEL, Game.Player, wanted, false);
                Function.Call(Hash.SET_PLAYER_WANTED_LEVEL_NOW, Game.Player, false);
            }
        }
    }
}
