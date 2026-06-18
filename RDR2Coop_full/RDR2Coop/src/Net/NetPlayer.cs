using System;
using System.Collections.Generic;

namespace RDR2Coop.Net
{
    // ---------------------------------------------------------------------
    //  NetPlayer — everything we know about one *remote* player.
    // ---------------------------------------------------------------------
    //  Two halves:
    //    1) The interpolation buffer (pure data, lives here).
    //    2) A handle to the in-world "ghost" ped + horse that visually
    //       represents them. We store the ScriptHookRDR2DotNet entity handles
    //       as ints so this file has no hard dependency on the game API and
    //       stays unit-testable; PlayerSync owns the actual spawn/despawn.
    //
    //  Why interpolate? Packets arrive ~20–30x/sec with jitter. If we slammed
    //  the ghost to each raw position it would teleport and stutter. Instead we
    //  render the ghost slightly in the PAST (InterpolationDelayMs) and smoothly
    //  blend between the two snapshots that bracket "render time". This is the
    //  standard Source-engine-style entity interpolation and it hides a lot of
    //  network ugliness for very little code.
    // ---------------------------------------------------------------------

    public sealed class Snapshot
    {
        public long  RecvLocalMs;   // when WE received it (our clock) — used for interp timing
        public PlayerStateData Data;
    }

    public sealed class NetPlayer
    {
        public uint   Id   { get; }
        public string Name { get; set; }

        // In-world handles, owned/maintained by PlayerSync. 0 == not spawned.
        public int GhostPedHandle   { get; set; }
        public int GhostMountHandle { get; set; }
        public int BlipHandle       { get; set; }

        // Last applied values so PlayerSync can avoid redundant native calls.
        public uint  LastModelHash   { get; set; }
        public uint  LastMountModel  { get; set; }
        public uint  LastWeaponHash  { get; set; }
        public bool  WasRagdoll      { get; set; }
        public bool  WasDead         { get; set; }

        private readonly List<Snapshot> _buffer = new List<Snapshot>(32);
        private const int MaxBuffered = 24; // ~1s at 24Hz; plenty for interp

        public NetPlayer(uint id, string name)
        {
            Id   = id;
            Name = string.IsNullOrEmpty(name) ? $"Player{id}" : name;
        }

        // Called whenever a PlayerState for this player arrives.
        public void PushSnapshot(in PlayerStateData data)
        {
            var snap = new Snapshot
            {
                RecvLocalMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Data = data
            };
            _buffer.Add(snap);
            if (_buffer.Count > MaxBuffered) _buffer.RemoveAt(0);
        }

        public bool HasData => _buffer.Count > 0;

        // Produce the position/heading to draw THIS frame, given how far back
        // in time we want to render. Falls back to the newest snapshot if we
        // do not yet have two to interpolate between.
        public bool TryGetInterpolated(int delayMs,
                                       out float x, out float y, out float z,
                                       out float heading,
                                       out PlayerStateData latest)
        {
            x = y = z = heading = 0f;
            latest = default;

            if (_buffer.Count == 0) return false;
            latest = _buffer[_buffer.Count - 1].Data;

            long renderTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - delayMs;

            // Find the two snapshots that straddle renderTime.
            Snapshot older = null, newer = null;
            for (int i = _buffer.Count - 1; i >= 0; i--)
            {
                if (_buffer[i].RecvLocalMs <= renderTime)
                {
                    older = _buffer[i];
                    newer = (i + 1 < _buffer.Count) ? _buffer[i + 1] : null;
                    break;
                }
            }

            if (older == null)
            {
                // renderTime is before everything we have — use the oldest as-is.
                var d = _buffer[0].Data;
                x = d.X; y = d.Y; z = d.Z; heading = d.Heading;
                return true;
            }

            if (newer == null)
            {
                // renderTime is past our newest snapshot. Extrapolate a little
                // using velocity so fast movement doesn't visibly lag, but clamp
                // the extrapolation window so a stalled sender doesn't fly off.
                var d = older.Data;
                float dt = Math.Min((renderTime - older.RecvLocalMs) / 1000f, 0.25f);
                x = d.X + d.VX * dt;
                y = d.Y + d.VY * dt;
                z = d.Z + d.VZ * dt;
                heading = d.Heading;
                return true;
            }

            // Normal case: lerp between older and newer.
            float span = newer.RecvLocalMs - older.RecvLocalMs;
            float t = span > 0 ? (renderTime - older.RecvLocalMs) / span : 0f;
            t = Clamp01(t);

            x = Lerp(older.Data.X, newer.Data.X, t);
            y = Lerp(older.Data.Y, newer.Data.Y, t);
            z = Lerp(older.Data.Z, newer.Data.Z, t);
            heading = LerpAngle(older.Data.Heading, newer.Data.Heading, t);
            return true;
        }

        private static float Lerp(float a, float b, float t) => a + (b - a) * t;
        private static float Clamp01(float v) => v < 0 ? 0 : (v > 1 ? 1 : v);

        // Angles wrap at 360; interpolate the short way around the circle.
        private static float LerpAngle(float a, float b, float t)
        {
            float diff = ((b - a + 540f) % 360f) - 180f;
            return (a + diff * t + 360f) % 360f;
        }
    }
}
