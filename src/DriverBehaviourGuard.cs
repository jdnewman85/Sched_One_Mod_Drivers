using System;
using System.Reflection;
using HarmonyLib;
using Il2CppScheduleOne.Employees;
using Il2CppScheduleOne.NPCs.Behaviour;

namespace Drivers
{
    /// <summary>
    /// Keeps the base game from re-tasking a driver mid-trip.
    ///
    /// A driver is a stock employee, so the game keeps running its normal
    /// <c>UpdateBehaviour</c> every tick and deciding what that employee should be doing.
    /// Left alone it would notice a handler with no stations assigned, decide there is
    /// nothing to do, and idle them - cancelling the trip we just started.
    ///
    /// The guard is deliberately narrow: it only suppresses the vanilla decision while one
    /// of our trips is actually running. The moment a driver is idle, the game takes them
    /// back and handles sleeping, wages, dialogue and going home exactly as it always did.
    /// </summary>
    internal static class DriverBehaviourGuard
    {
        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            // Every employee class that overrides UpdateBehaviour needs its own hook: a patch
            // on the base declaration never runs for a subclass that overrides it. Handlers
            // are the expected drivers, but promoting any of the others has to work too.
            int applied = 0;
            applied += Patch(harmony, typeof(Packager));
            applied += Patch(harmony, typeof(Botanist));
            applied += Patch(harmony, typeof(Chemist));
            applied += Patch(harmony, typeof(Cleaner));
            applied += Patch(harmony, typeof(Employee));

            if (applied == 0)
                DriversMod.Warn("Could not guard employee behaviour - drivers may be interrupted mid-trip.");
            else
                DriversMod.Log("Behaviour guard: " + applied + " employee type(s) hooked.");
        }

        private static int Patch(HarmonyLib.Harmony harmony, Type type)
        {
            try
            {
                MethodInfo original = AccessTools.Method(type, "UpdateBehaviour", Type.EmptyTypes);
                if (original == null) return 0;

                // Declared on Employee and overridden by Packager; patching the base method
                // would not fire for the override, so both are hooked and the guard is
                // idempotent.
                if (original.DeclaringType != type) return 0;

                MethodInfo prefix = typeof(DriverBehaviourGuard).GetMethod(
                    nameof(Pre_UpdateBehaviour), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(original, prefix: new HarmonyMethod(prefix));
                return 1;
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Guarding " + type.Name + ".UpdateBehaviour failed: " + ex.Message);
                return 0;
            }
        }

        /// <summary>
        /// GUID.ToString allocates and crosses the interop boundary, and this prefix runs
        /// for every employee's every behaviour update - so the guid is memoized per native
        /// pointer, and nothing at all is read when no drivers exist.
        /// </summary>
        private static readonly System.Collections.Generic.Dictionary<IntPtr, string> GuidByPointer =
            new System.Collections.Generic.Dictionary<IntPtr, string>();

        internal static void ResetSceneState() => GuidByPointer.Clear();

        private static bool Pre_UpdateBehaviour(Employee __instance)
        {
            if (!Prefs.Enabled.Value) return true;

            try
            {
                if (Roster.Current.Drivers.Count == 0) return true;
                if (__instance == null || __instance.Pointer == IntPtr.Zero) return true;

                IntPtr key = __instance.Pointer;
                if (!GuidByPointer.TryGetValue(key, out string guid))
                {
                    guid = __instance.GUID.ToString();
                    GuidByPointer[key] = guid;
                }
                if (Roster.Current.Find(guid) == null) return true;   // not one of ours

                // A driver who cannot work right now (unpaid after a day roll, off shift)
                // needs this very update to run - it is where the game collects wages and
                // rolls the day. The engine flags them while the van is safely parked.
                if (DriveEngine.IsLifecycleReleased(guid)) return true;

                // Only while a trip is actually running. Between trips the driver is an
                // ordinary employee again and the game handles sleeping, wages and going home.
                return !DriveEngine.IsOnTrip(guid);
            }
            catch
            {
                // Never let the guard break an employee's normal update.
                return true;
            }
        }
    }
}
