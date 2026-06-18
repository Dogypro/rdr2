using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows.Forms; // for Keys enum parsing

namespace RDR2Coop
{
    // ---------------------------------------------------------------------
    //  Config — tiny, dependency-free INI reader.
    // ---------------------------------------------------------------------
    //  ScriptHookRDR2DotNet exposes a ScriptSettings helper, but rolling our
    //  own keeps the mod portable across hook versions and lets us document
    //  every option in one place. The file lives next to the compiled DLL as
    //  RDR2Coop.ini (see the shipped template).
    // ---------------------------------------------------------------------

    public sealed class Config
    {
        // [Network]
        public bool   IsHost              = false;
        public int    ListenPort          = 28960; // host: port to bind
        public string HostAddress         = "127.0.0.1";
        public int    HostPort            = 28960; // client: where the host is
        public int    MaxPlayers          = 4;
        public string DisplayName         = "Cowboy";

        // [Sync]
        public int    PlayerSyncRateHz    = 24;    // how often we send our state
        public int    WorldSyncIntervalMs = 2000;  // host: time/weather broadcast period
        public int    InterpolationDelayMs= 120;   // render remotes this far in the past
        public int    KeepAliveMs         = 2000;

        // [Gameplay]
        public bool   SyncTime            = true;
        public bool   SyncWeather         = true;
        public bool   SyncWantedLevel     = false; // off by default; see WorldSync notes
        // NOTE: default is now FALSE so clients stay active during a host mission
        // and can be pulled into cutscenes via CutsceneSync (see [Cutscenes]).
        // Set TRUE to revert to the old "client waits out the whole mission" lock.
        public bool   FreezeClientsInHostMission = false;

        // [Cutscenes]
        public bool   SyncCutscenes       = true;       // share cutscenes/scripted beats with the client
        public string CutsceneMode        = "Spectate"; // "Spectate" (robust) or "Replay" (experimental)
        public bool   SpectateLetterbox   = true;       // draw cinematic black bars while spectating

        // [UI]
        public bool   ShowBlips           = true;
        public bool   ShowNametags        = true;
        public bool   ShowHealthBars      = true;

        // [Keys]
        public Keys   MenuKey             = Keys.F10;
        public Keys   ToggleMissionKey    = Keys.F11; // host: "I'm starting/ending a mission"

        public static Config Load(string path)
        {
            var cfg = new Config();
            if (!File.Exists(path))
            {
                // First run: drop a documented default file so users have
                // something to edit, then continue with defaults.
                try { File.WriteAllText(path, DefaultIni); } catch { }
                return cfg;
            }

            var ini = ParseIni(path);

            cfg.IsHost        = GetBool (ini, "Network", "IsHost", cfg.IsHost);
            cfg.ListenPort    = GetInt  (ini, "Network", "ListenPort", cfg.ListenPort);
            cfg.HostAddress   = GetStr  (ini, "Network", "HostAddress", cfg.HostAddress);
            cfg.HostPort      = GetInt  (ini, "Network", "HostPort", cfg.HostPort);
            cfg.MaxPlayers    = GetInt  (ini, "Network", "MaxPlayers", cfg.MaxPlayers);
            cfg.DisplayName   = GetStr  (ini, "Network", "DisplayName", cfg.DisplayName);

            cfg.PlayerSyncRateHz     = GetInt(ini, "Sync", "PlayerSyncRateHz", cfg.PlayerSyncRateHz);
            cfg.WorldSyncIntervalMs  = GetInt(ini, "Sync", "WorldSyncIntervalMs", cfg.WorldSyncIntervalMs);
            cfg.InterpolationDelayMs = GetInt(ini, "Sync", "InterpolationDelayMs", cfg.InterpolationDelayMs);
            cfg.KeepAliveMs          = GetInt(ini, "Sync", "KeepAliveMs", cfg.KeepAliveMs);

            cfg.SyncTime         = GetBool(ini, "Gameplay", "SyncTime", cfg.SyncTime);
            cfg.SyncWeather      = GetBool(ini, "Gameplay", "SyncWeather", cfg.SyncWeather);
            cfg.SyncWantedLevel  = GetBool(ini, "Gameplay", "SyncWantedLevel", cfg.SyncWantedLevel);
            cfg.FreezeClientsInHostMission =
                GetBool(ini, "Gameplay", "FreezeClientsInHostMission", cfg.FreezeClientsInHostMission);

            cfg.SyncCutscenes     = GetBool(ini, "Cutscenes", "SyncCutscenes", cfg.SyncCutscenes);
            cfg.CutsceneMode      = GetStr (ini, "Cutscenes", "CutsceneMode", cfg.CutsceneMode);
            cfg.SpectateLetterbox = GetBool(ini, "Cutscenes", "SpectateLetterbox", cfg.SpectateLetterbox);

            cfg.ShowBlips      = GetBool(ini, "UI", "ShowBlips", cfg.ShowBlips);
            cfg.ShowNametags   = GetBool(ini, "UI", "ShowNametags", cfg.ShowNametags);
            cfg.ShowHealthBars = GetBool(ini, "UI", "ShowHealthBars", cfg.ShowHealthBars);

            cfg.MenuKey          = GetKey(ini, "Keys", "MenuKey", cfg.MenuKey);
            cfg.ToggleMissionKey = GetKey(ini, "Keys", "ToggleMissionKey", cfg.ToggleMissionKey);

            // Clamp anything that would misbehave.
            cfg.PlayerSyncRateHz     = Clamp(cfg.PlayerSyncRateHz, 5, 60);
            cfg.InterpolationDelayMs = Clamp(cfg.InterpolationDelayMs, 0, 500);
            cfg.MaxPlayers           = Clamp(cfg.MaxPlayers, 2, 8);
            return cfg;
        }

        // --- minimal INI parsing: section -> key -> value -----------------
        private static Dictionary<string, Dictionary<string, string>> ParseIni(string path)
        {
            var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            string section = "";
            foreach (var raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#")) continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    section = line.Substring(1, line.Length - 2).Trim();
                    if (!result.ContainsKey(section))
                        result[section] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    continue;
                }
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();
                if (!result.ContainsKey(section))
                    result[section] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                result[section][key] = val;
            }
            return result;
        }

        private static string Raw(Dictionary<string, Dictionary<string, string>> ini, string s, string k)
            => ini.TryGetValue(s, out var d) && d.TryGetValue(k, out var v) ? v : null;

        private static string GetStr (Dictionary<string, Dictionary<string, string>> ini, string s, string k, string def)
            => Raw(ini, s, k) ?? def;
        private static bool   GetBool(Dictionary<string, Dictionary<string, string>> ini, string s, string k, bool def)
            => bool.TryParse(Raw(ini, s, k), out var v) ? v : def;
        private static int    GetInt (Dictionary<string, Dictionary<string, string>> ini, string s, string k, int def)
            => int.TryParse(Raw(ini, s, k), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def;
        private static Keys   GetKey (Dictionary<string, Dictionary<string, string>> ini, string s, string k, Keys def)
            => Enum.TryParse<Keys>(Raw(ini, s, k), true, out var v) ? v : def;

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

        public const string DefaultIni =
@"; ============================================================
;  RDR2 Co-op — configuration
;  Edit, save, then (re)launch Red Dead Redemption 2.
; ============================================================

[Network]
; One machine sets IsHost = true. Everyone else points HostAddress/HostPort at it.
IsHost       = false
; Host: UDP port to listen on (forward this in your router or use a VPN/Hamachi/ZeroTier).
ListenPort   = 28960
; Client: the host's public/LAN IP and port.
HostAddress  = 127.0.0.1
HostPort     = 28960
MaxPlayers   = 4
DisplayName  = Cowboy

[Sync]
PlayerSyncRateHz     = 24
WorldSyncIntervalMs  = 2000
InterpolationDelayMs = 120
KeepAliveMs          = 2000

[Gameplay]
SyncTime                   = true
SyncWeather                = true
SyncWantedLevel            = false
; FALSE = clients stay active during the host's mission and get pulled into
; cutscenes (see [Cutscenes]). TRUE = clients are frozen for the whole mission
; and simply wait it out (the old behaviour). These two styles are mutually
; exclusive in spirit; pick one.
FreezeClientsInHostMission = false

[Cutscenes]
; Make story cutscenes / scripted beats happen for BOTH players at once instead
; of leaving the client on a black screen. See the README for what is and isn't
; possible here (true two-hero cinematics are not — that needs rewritten mission
; scripts, which is what Red Dead Online's co-op missions are).
SyncCutscenes     = true
; Spectate = lock the client, letterbox, and frame the host's character so they
;            watch the same beat in the world. Robust; always works.
; Replay   = client tries to play the real authored cutscene locally, in sync.
;            Experimental: most named campaign cutscenes won't load without their
;            mission script, so this usually falls back to Spectate.
CutsceneMode      = Spectate
SpectateLetterbox = true

[UI]
ShowBlips      = true
ShowNametags   = true
ShowHealthBars = true

[Keys]
; Windows Forms key names, e.g. F10, F11, NumPad0.
MenuKey          = F10
ToggleMissionKey = F11
";
    }
}
