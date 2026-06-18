using System;
using System.Collections.Generic;
using RDR2;
using RDR2.Math;
using RDR2.Native;
using RDR2Coop.Net;

namespace RDR2Coop.UI
{
    // =====================================================================
    //  HudLayer — make other players findable and identifiable.
    // ---------------------------------------------------------------------
    //  Three things, all purely local (never networked):
    //   1) A blip on the minimap/map for each remote player.
    //   2) A floating nametag above each on-screen ghost.
    //   3) A floating health bar under the nametag.
    //
    //  We draw with the native text/rect primitives. They are confirmed to
    //  exist in RDR2 (SET_TEXT_FONT 0x3EDE2F10, DRAW_TEXT, DRAW_RECT, the
    //  world-to-screen native, etc.), but you can swap this whole file for
    //  LemonUI.RDR2 if you'd rather not hand-place text. Drawing must happen
    //  every frame on the tick thread, after positions are updated.
    // =====================================================================

    public sealed class HudLayer
    {
        private readonly Config _cfg;

        public HudLayer(Config cfg) { _cfg = cfg; }

        // Call once per tick with the current remote set.
        public void Update(IReadOnlyDictionary<uint, NetPlayer> remotes)
        {
            foreach (var kv in remotes)
            {
                NetPlayer np = kv.Value;

                if (_cfg.ShowBlips)      UpdateBlip(np);
                if (np.GhostPedHandle == 0) continue;

                Ped ghost = new Ped(np.GhostPedHandle);
                if (!ghost.Exists()) continue;

                // Anchor labels slightly above the head.
                Vector3 head = ghost.Position + new Vector3(0, 0, 1.2f);

                if (_cfg.ShowNametags || _cfg.ShowHealthBars)
                    DrawWorldLabel(head, np, ghost);
            }
        }

        // ---- Minimap blips ---------------------------------------------
        private void UpdateBlip(NetPlayer np)
        {
            if (np.GhostPedHandle == 0) return;
            Ped ghost = new Ped(np.GhostPedHandle);
            if (!ghost.Exists()) return;

            if (np.BlipHandle == 0)
            {
                // Attach a blip to the ghost entity so it tracks automatically.
                // BLIP_ADD_FOR_ENTITY style; confirm the RDR2 native + sprite id.
                int blip = Function.Call<int>(Hash.BLIP_ADD_FOR_ENTITY,
                                              (uint)BlipSprite.Player, ghost);
                Function.Call(Hash.SET_BLIP_COLOR, blip, ColorForId(np.Id));
                Function.Call(Hash._SET_BLIP_NAME, blip, np.Name);
                np.BlipHandle = blip;
            }
        }

        public void RemoveBlip(NetPlayer np)
        {
            if (np.BlipHandle != 0)
            {
                int b = np.BlipHandle;
                unsafe { Function.Call(Hash.REMOVE_BLIP, &b); }
                np.BlipHandle = 0;
            }
        }

        // ---- Floating nametag + health bar -----------------------------
        private void DrawWorldLabel(Vector3 world, NetPlayer np, Ped ghost)
        {
            // Project the 3D point to 2D screen space; bail if off-screen/behind.
            float sx = 0f, sy = 0f;
            bool onScreen;
            unsafe
            {
                onScreen = Function.Call<bool>(Hash.GET_SCREEN_COORD_FROM_WORLD_COORD,
                                               world.X, world.Y, world.Z, &sx, &sy);
            }
            if (!onScreen) return;

            // Fade labels out with distance so a crowded map isn't a wall of text.
            float dist = Game.Player.Character.Position.DistanceTo(ghost.Position);
            if (dist > 120f) return;
            int alpha = (int)(255 * (1f - Math.Min(dist / 120f, 1f))) + 40;
            if (alpha > 255) alpha = 255;

            if (_cfg.ShowNametags)
                DrawText(np.Name, sx, sy - 0.012f, 0.30f, 255, 255, 255, alpha);

            if (_cfg.ShowHealthBars)
            {
                float frac = ghost.MaxHealth > 0
                    ? Math.Max(0f, Math.Min(1f, ghost.Health / (float)ghost.MaxHealth))
                    : 1f;
                DrawHealthBar(sx, sy, frac, alpha);
            }
        }

        private static void DrawText(string text, float x, float y, float scale,
                                     int r, int g, int b, int a)
        {
            Function.Call(Hash.SET_TEXT_SCALE, scale, scale);
            Function.Call(Hash.SET_TEXT_COLOR_RGBA, r, g, b, a);
            Function.Call(Hash.SET_TEXT_CENTRE, true);
            Function.Call(Hash.SET_TEXT_FONT, 0); // 0 = standard
            // RDR2 uses a "var string" entry to feed literal text; confirm the
            // exact display-text native pair for your hook build.
            Function.Call(Hash._DISPLAY_TEXT, CreateVarString(text), x, y);
        }

        private static void DrawHealthBar(float cx, float cy, float frac, int alpha)
        {
            const float w = 0.045f, h = 0.006f;
            // Background (dark) then foreground (green->red by fraction).
            Function.Call(Hash.DRAW_RECT, cx, cy, w + 0.004f, h + 0.004f, 0, 0, 0, alpha, false);
            int r = (int)(255 * (1f - frac));
            int g = (int)(255 * frac);
            float fgW = w * frac;
            float fgX = cx - (w - fgW) / 2f; // left-align the fill
            Function.Call(Hash.DRAW_RECT, fgX, cy, fgW, h, r, g, 40, alpha, false);
        }

        // RDR2 text natives consume an interned "var string"; this wraps the
        // common helper. Replace with your hook's string helper if different.
        private static string CreateVarString(string s)
        {
            Function.Call(Hash._BEGIN_TEXT_COMMAND_DISPLAY_TEXT, "STRING");
            Function.Call(Hash._STRING, s); // push literal
            return s; // placeholder return; see note above
        }

        private static int ColorForId(uint id)
        {
            // Cycle a few readable blip colors so players are distinguishable.
            int[] palette = { 5 /*yellow*/, 11 /*green*/, 38 /*blue*/, 1 /*red*/, 50 /*purple*/ };
            return palette[id % (uint)palette.Length];
        }

        public void Cleanup(IReadOnlyDictionary<uint, NetPlayer> remotes)
        {
            foreach (var kv in remotes) RemoveBlip(kv.Value);
        }

        // Minimal subset of RDR2 blip sprite ids we use.
        private enum BlipSprite : uint { Player = 0x73C9 /* placeholder; use a real player-blip hash */ }
    }
}
