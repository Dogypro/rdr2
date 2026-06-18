using System;
using RDR2;            // Game
using RDR2.Native;     // POPULATION / MISC (native namespaces)

namespace RDR2Coop.Sync
{
    // =====================================================================
    //  PopulationControl — CLIENT-SIDE ambient population suppression.
    // ---------------------------------------------------------------------
    //  Step 1 of the suppress / scrub / recreate plan. On the CLIENT we starve
    //  the engine's own crowd-maker every frame so it spawns as little as
    //  possible on its own. Whatever still slips through is removed by the
    //  PedScrubber (see AmbientSync.cs). The host's real crowd is then mirrored
    //  in as script-owned puppets.
    //
    //  IMPORTANT — this runs on the CLIENT ONLY. The HOST keeps its crowd-maker
    //  ON (its world is the source of truth). Never call Apply() on the host.
    //
    //  ----------------------------------------------------------------------
    //  !!! NATIVE-NAME WARNING — READ THIS IF THE BUILD FAILS HERE !!!
    //  ----------------------------------------------------------------------
    //  These are RDR2 POPULATION-namespace natives. The exact method names and
    //  the class they live in depend on the EXACT ScriptHookRDR2DotNet V2 build
    //  you compiled against (they are generated into RDR2/Native/NativeDecl.cs).
    //  If the compiler says e.g. "POPULATION does not contain a definition for
    //  SET_PED_DENSITY_MULTIPLIER_THIS_FRAME" or "the name POPULATION does not
    //  exist", then for THAT native:
    //     1. Open RDR2/Native/NativeDecl.cs in your SHRDR2DotNet source / DLL
    //        ref, or search https://alloc8or.re/rdr3/nativedb/ (POPULATION),
    //        and find the real name (it may be _PREFIXED or under MISC).
    //     2. Fix the call below to match.
    //  Each call is on its own line and wrapped in TryCall() so the build can be
    //  reduced one native at a time. The RedM/FiveM equivalent name is given in
    //  a comment next to each so you can map it in the native DB.
    //
    //  AND REMEMBER: these limiters are only an OPTIMISATION. The PedScrubber is
    //  what actually enforces the empty world. If you can't get a single one of
    //  these to resolve, you can disable this whole class (CoopMain wires it
    //  behind the same F6 toggle) and the scrubber alone will still clear the
    //  crowd — just less efficiently (it has more to delete each pass).
    // =====================================================================
    public sealed class PopulationControl
    {
        // 0.0 = "spawn nothing", 1.0 = normal. We push everything to the floor.
        private const float Zero = 0.0f;

        // Call once per frame on the CLIENT, before/around the scrubber.
        public void Apply()
        {
            // --- ped crowds -------------------------------------------------
            // RedM: SetPedDensityMultiplierThisFrame
            TryCall(() => POPULATION.SET_PED_DENSITY_MULTIPLIER_THIS_FRAME(Zero));

            // RedM: SetScenarioPedDensityMultiplierThisFrame (takes 2 floats in V)
            TryCall(() => POPULATION.SET_SCENARIO_PED_DENSITY_MULTIPLIER_THIS_FRAME(Zero, Zero));

            // --- wagons / carriages / mounts spawned as "vehicles" ----------
            // RedM: SetVehicleDensityMultiplierThisFrame
            TryCall(() => POPULATION.SET_VEHICLE_DENSITY_MULTIPLIER_THIS_FRAME(Zero));
            // RedM: SetRandomVehicleDensityMultiplierThisFrame
            TryCall(() => POPULATION.SET_RANDOM_VEHICLE_DENSITY_MULTIPLIER_THIS_FRAME(Zero));
            // RedM: SetParkedVehicleDensityMultiplierThisFrame
            TryCall(() => POPULATION.SET_PARKED_VEHICLE_DENSITY_MULTIPLIER_THIS_FRAME(Zero));

            // --- hard budgets (persist, but cheap to set every frame) -------
            // RedM: SetPedPopulationBudget(0..3) — 0 is the leanest
            TryCall(() => POPULATION.SET_PED_POPULATION_BUDGET(0));
            // RedM: SetVehiclePopulationBudget(0..3)
            TryCall(() => POPULATION.SET_VEHICLE_POPULATION_BUDGET(0));
        }

        // Restore normal population when the experiment is toggled OFF, so the
        // player's solo world fills back in. Call once on disable (CLIENT).
        public void Restore()
        {
            TryCall(() => POPULATION.SET_PED_DENSITY_MULTIPLIER_THIS_FRAME(1.0f));
            TryCall(() => POPULATION.SET_SCENARIO_PED_DENSITY_MULTIPLIER_THIS_FRAME(1.0f, 1.0f));
            TryCall(() => POPULATION.SET_VEHICLE_DENSITY_MULTIPLIER_THIS_FRAME(1.0f));
            TryCall(() => POPULATION.SET_RANDOM_VEHICLE_DENSITY_MULTIPLIER_THIS_FRAME(1.0f));
            TryCall(() => POPULATION.SET_PARKED_VEHICLE_DENSITY_MULTIPLIER_THIS_FRAME(1.0f));
            TryCall(() => POPULATION.SET_PED_POPULATION_BUDGET(3));
            TryCall(() => POPULATION.SET_VEHICLE_POPULATION_BUDGET(3));
        }

        // Swallow a single bad native call so one wrong name / signature can't
        // kill the whole frame. NOTE: this catches RUNTIME faults only — a wrong
        // METHOD NAME is a COMPILE error and must be fixed above, not here.
        private static void TryCall(Action native)
        {
            try { native(); } catch { /* native unavailable on this build */ }
        }
    }
}
