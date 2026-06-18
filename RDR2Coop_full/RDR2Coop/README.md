# RDR2 Co-op (Story Mode) — Foundation

A **listen-server / host-authoritative** co-op layer for Red Dead Redemption 2
**Story Mode** on PC. One player hosts; friends join and appear in the host's
open world as synchronized "ghost" peds. You can ride, hunt, explore, and fight
together in free roam.

> ⚠️ **This is a working *foundation/skeleton*, not a finished mod.** It
> demonstrates the real architecture (transport, interpolation, ghost peds,
> world sync, mission locking, HUD) with production-shaped code, but it depends
> on the ScriptHook SDK and on verifying RDR2 native names against your build.
> Expect to iterate in-game. No RDR2 project has reached the polish of GTA V's
> RAGECOOP-V yet — this is genuinely frontier hobbyist territory.

> 🛑 **Story Mode only. Never load this (or any ScriptHook mod) into Red Dead
> Online.** RDO runs on Rockstar's servers with anti-cheat and *will* ban
> accounts for modding. Everything here is offline and only talks to the
> machines you and your friends control.

---

## 1. Prerequisites

Install on **every** machine:

| Component | Why | Where |
|---|---|---|
| Red Dead Redemption 2 (PC) | The game | Steam / Rockstar / Epic |
| **ScriptHookRDR2** (Alexander Blade) | Native script hook + ASI loader (`dinput8.dll`) | dev-c.com |
| **ScriptHookRDR2DotNet — V2 fork (Halen84)** | Runs C# `.NET` mods in-game | GitHub: `Halen84/ScriptHookRDR2DotNet-V2` |
| **.NET Framework 4.8** | Runtime the V2 hook targets | Microsoft |
| **Visual C++ Redistributable 2019 x64** | Hook dependency | Microsoft |
| (build only) **Visual Studio 2019+** or MSBuild | Compile the mod | Microsoft |

> The original `ScriptHookRDR2DotNet` by Saltyq is **abandoned** — use the
> Halen84 **V2** fork (newer native-calling system, current-patch support).

---

## 2. Build from source

1. Drop the **ScriptHookRDR2DotNet-V2** release somewhere and copy its
   `ScriptHookRDRNetAPI.dll` into `RDR2Coop/libs/`.
2. Open `RDR2Coop.csproj` and confirm the `<HintPath>` points at that DLL, and
   that `<Private>false</Private>` is set (so it is **not** copied to output —
   the hook supplies it at runtime).
3. Build **Release | x64**:
   ```
   msbuild RDR2Coop.csproj /p:Configuration=Release /p:Platform=x64
   ```
   Output: `bin/Release/RDR2Coop.dll`.

> The code is structured to compile, but RDR2's managed API surface and native
> names vary between hook builds. If the compiler flags a missing `Hash.X` or a
> method that your API spells differently, fix that call against your SDK —
> every such spot is commented. This is normal for RDR2 scripting.

---

## 3. Install

In your RDR2 install folder (where `RDR2.exe` lives):

```
RDR2.exe
dinput8.dll                  ← ASI loader (from ScriptHookRDR2)
ScriptHookRDR2.dll           ← from ScriptHookRDR2
ScriptHookRDR2DotNet.asi     ← from the V2 fork
ScriptHookRDRNetAPI.dll      ← from the V2 fork
scripts\
    RDR2Coop.dll             ← your build
    RDR2Coop.ini             ← the config template
```

Create the `scripts\` folder if it doesn't exist. Put **both** `RDR2Coop.dll`
and `RDR2Coop.ini` inside it.

---

## 4. Host a session

1. Edit `scripts\RDR2Coop.ini`:
   ```ini
   [Network]
   IsHost     = true
   ListenPort = 28960
   DisplayName= YourName
   ```
2. Make the port reachable for friends. Easiest is a **virtual LAN**
   (Radmin VPN / ZeroTier / Tailscale / Hamachi) — everyone joins the same
   virtual network and you share your **virtual IP**. Otherwise port-forward
   UDP `28960` on your router.
3. Launch RDR2, **Story Mode**, load a save. You'll see a "Hosting on UDP …"
   ticker. Give friends your IP.

## 5. Join a session

1. Edit `scripts\RDR2Coop.ini`:
   ```ini
   [Network]
   IsHost      = false
   HostAddress = <host's IP or virtual-LAN IP>
   HostPort    = 28960
   DisplayName = YourName
   ```
2. Launch RDR2, **Story Mode**, load a save. You'll see "Connecting…" then
   "Connected to host. You are player N."

**Tip:** for the smoothest experience everyone should load a **100%-complete
save** so story missions are already done. See §7.

---

## 6. Controls (default)

| Key | Action |
|---|---|
| `F10` | Status ticker (host/client + peer count). Hook a real menu here. |
| `F11` | **Host only:** toggle "mission mode" — pauses clients while you play a story mission. |

---

## 7. Missions & cutscenes in co-op — read this

**The hard ceiling, stated plainly.** RDR2's story missions are single-protagonist
scripted flows (compiled YSC), and its cutscenes are *authored single-camera
scenes* with a fixed cast. There is no second-hero slot in either. So the dream
version — both players standing in the cinematic as real characters, with the
mission's own logic tracking two protagonists — is **not** something a mod can
toggle on. That is precisely what Red Dead **Online's** co-op story missions are:
Rockstar hand-wrote separate *multiplayer* mission scripts for them. Recreating
that for the single-player campaign means rebuilding every mission script from
scratch; no community project has done it for RDR2, and this mod doesn't fake it.

**What this mod actually does.** Two layers, and you pick the style:

*Coarse mission lock (optional, `F11`).* With
`FreezeClientsInHostMission = true`, only the host runs story missions: the host
presses `F11`, clients freeze and wait it out, then `F11` again to resume. Clients
should run a **100% save** so they aren't blocked by missions the host is doing.
This is the safest option for script integrity (same model as RAGECOOP-V).

*Shared cutscenes — "go through it together" (default).* With
`SyncCutscenes = true` (and `FreezeClientsInHostMission = false`), the host
**auto-detects** when a cutscene or scripted beat starts and tells the client, so
instead of staring at a black screen the client experiences the scene *at the same
time*. Two modes:

* **Spectate** (default, robust): the client is safely locked, the screen
  letterboxes, and the client's camera frames the host's character so they watch
  the same moment unfold in the world. Always works — it doesn't depend on the
  client owning the mission script.
* **Replay** (experimental): the client tries to *play the real authored cutscene*
  locally, started in sync with the host, so you see the true cinematic cameras.
  The catch: most named campaign cutscenes won't load without their mission script,
  and there's no clean native to even read the active cutscene's *name* on the
  host — so Replay generally falls back to Spectate. Treat it as a research toggle.

These two styles conflict by design: the lock freezes the client out of the whole
mission, while cutscene-sync keeps them present and pulls them through the scenes.
Pick one. For "play the campaign together," keep the defaults
(`FreezeClientsInHostMission = false`, `SyncCutscenes = true`, `CutsceneMode = Spectate`).

**Co-op here = the open world together** (hunting, exploring, gunfights, free
roam) plus shared cutscene *playback*, **not** two-hero scripted missions.

---

## 8. Troubleshooting

| Symptom | Fix |
|---|---|
| No ticker at all on launch | Hook not loading. Verify `dinput8.dll`, `ScriptHookRDR2.dll`, the `.asi`, and `ScriptHookRDRNetAPI.dll` are all present and match the current game patch. A game update often breaks the hook until it's updated. |
| Hook loads, mod doesn't | `RDR2Coop.dll` must be in `scripts\`, built for **x64 / .NET 4.8**. Check the hook's log for load errors and install **.NET 4.8** + **VC++ 2019 x64**. |
| "Connecting…" forever | Port not reachable. Confirm the host's `ListenPort` == client's `HostPort`, the IP is right, and UDP is forwarded or you're on the same virtual LAN. Temporarily allow RDR2 through both firewalls. |
| Ghosts teleport / rubber-band | Raise `InterpolationDelayMs` (e.g. 150–200) on a laggy link; lower `PlayerSyncRateHz` if bandwidth-limited. |
| Frozen peds left in world after exit | Should self-clean on unload via `Aborted`. If the game crashed, reload your save. |
| Crash in a busy town | Known issue in Alexander Blade's hook (pool reset). Try the alternative **ScriptHookRDR2 V2** hook on Nexus. |

---

## 9. Anti-cheat note

Story Mode has **no anti-cheat** — single-player modding with ScriptHook is the
norm and broadly tolerated. The risk is **Red Dead Online**: do not run any
ScriptHook component while RDO is or could be running, as that *can* get your
account banned. Keep this mod to Story Mode only.

(Modding also technically falls under Rockstar's EULA; single-player mods are
widely used but are at your own discretion.)

---

## 10. Credits & prior art

* **Alexander Blade** — ScriptHookRDR2.
* **Saltyq / Halen84** — ScriptHookRDR2DotNet (+ V2 fork).
* **EntenKoeniq / Sardelka9515** — RAGECOOP-V (GTA V), the reference design this
  follows; open source on GitHub.
* **crosire / kagikn** — ScriptHookVDotNet, which the RDR2 port descends from.
* **Cfx.re** — RedM (server-based RDR2 MP; different goal than this).
