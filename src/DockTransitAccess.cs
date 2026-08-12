using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppScheduleOne.Delivery;
using Il2CppScheduleOne.ItemFramework;
using Il2CppScheduleOne.Map;
using Il2CppScheduleOne.Management;
using Il2CppScheduleOne.NPCs.Behaviour;
using Il2CppScheduleOne.Storage;
using Il2CppScheduleOne.UI.Management;
using Il2CppScheduleOne.Vehicles;
using SlotList = Il2CppSystem.Collections.Generic.List<Il2CppScheduleOne.ItemFramework.ItemSlot>;

namespace Drivers
{
    /// <summary>
    /// Opens <see cref="LoadingDock"/> up as an ordinary transit endpoint.
    ///
    /// A dock already implements <c>ITransitEntity</c> in the base game - it has the slots,
    /// access points and outline plumbing that a storage rack has. What it does not have is
    /// permission: the route pickers refuse to select it, and the handler's move-item
    /// behaviour refuses to path to it. Those refusals are all that stand between vanilla
    /// and "load the van automatically", so this class overturns exactly those and nothing
    /// else.
    ///
    /// Every patch here is a postfix that only ever flips a *no* into a *yes*. If a future
    /// game build starts allowing docks on its own, these become silent no-ops rather than
    /// fighting it.
    /// </summary>
    internal static class DockTransitAccess
    {
        /// <summary>
        /// Docks whose slot list we filled in ourselves, and the vehicle we filled it from.
        /// Input and output are tracked separately - they are two distinct lists on the dock,
        /// and a single shared ledger would let the first one bridged mask the second.
        /// </summary>
        private static readonly Dictionary<IntPtr, IntPtr> BridgedInputs = new Dictionary<IntPtr, IntPtr>();
        private static readonly Dictionary<IntPtr, IntPtr> BridgedOutputs = new Dictionary<IntPtr, IntPtr>();

        /// <summary>Docks whose "accepting items" flag we raised, so we only lower our own.</summary>
        private static readonly HashSet<IntPtr> AcceptingGranted = new HashSet<IntPtr>();

        private static int _grantCount;
        private static bool _grantLogged;

        private static float _nextSweepAt;
        private const float SweepIntervalSeconds = 2f;

        internal static bool Active => Prefs.Enabled.Value && Prefs.DockAccess.Value;

        internal static void ResetSceneState()
        {
            BridgedInputs.Clear();
            BridgedOutputs.Clear();
            AcceptingGranted.Clear();
            OccupantCache.Clear();
            _occupantsCachedAt = float.NegativeInfinity;
            _nextSweepAt = 0f;
            _grantCount = 0;
            _grantLogged = false;
        }

        // ------------------------------------------------------------------ wiring

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            // Each patch is applied on its own so that a signature drift in one game update
            // costs us that single capability instead of the whole mod.
            int applied = 0;
            int attempted = 0;

            if (Prefs.PatchDockPermissions.Value)
            {
                attempted += 5;
                applied += TryPatch(harmony, typeof(TransitEntitySelector), "IsObjectTypeValid",
                    new[] { typeof(ITransitEntity), typeof(string).MakeByRefType() },
                    nameof(Post_SelectorTypeValid));

                applied += TryPatch(harmony, typeof(RouteEntryUI), "ObjectValid",
                    new[] { typeof(ITransitEntity), typeof(string).MakeByRefType() },
                    nameof(Post_RouteEntryObjectValid));

                applied += TryPatch(harmony, typeof(MoveItemBehaviour), "IsDestinationValid",
                    new[] { typeof(TransitRoute), typeof(ItemInstance), typeof(string).MakeByRefType() },
                    nameof(Post_IsDestinationValidReason));

                applied += TryPatch(harmony, typeof(MoveItemBehaviour), "IsDestinationValid",
                    new[] { typeof(TransitRoute), typeof(ItemInstance) },
                    nameof(Post_IsDestinationValid));

                applied += TryPatch(harmony, typeof(MoveItemBehaviour), "IsTransitRouteValid",
                    new[] { typeof(TransitRoute), typeof(ItemInstance), typeof(string).MakeByRefType() },
                    nameof(Post_IsTransitRouteValidTemplate));
            }

            DriversMod.Log("Loading dock access: " + applied + " of " + attempted + " patches applied.");
        }

        private static int TryPatch(HarmonyLib.Harmony harmony, Type target, string method,
                                    Type[] args, string postfixName)
        {
            try
            {
                MethodInfo original = AccessTools.Method(target, method, args);
                if (original == null)
                {
                    DriversMod.Warn("Could not find " + target.Name + "." + method +
                                    " - that capability is off. The game may have changed.");
                    return 0;
                }

                MethodInfo postfix = typeof(DockTransitAccess).GetMethod(
                    postfixName, BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(original, postfix: new HarmonyMethod(postfix));
                return 1;
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Patching " + target.Name + "." + method + " failed: " + ex.Message);
                return 0;
            }
        }

        // ------------------------------------------------------------------ permission

        private static void Grant(string site)
        {
            _grantCount++;
            if (!_grantLogged)
            {
                _grantLogged = true;
                DriversMod.Log("Loading docks are now selectable as route endpoints (first grant at " +
                               site + ").");
            }
            DriversMod.Verbose("Dock allowed at " + site + " (" + _grantCount + " total).");
        }

        private static void Post_SelectorTypeValid(ITransitEntity obj, ref string reason, ref bool __result)
        {
            if (__result || !Active || !IsDock(obj)) return;
            __result = true;
            reason = string.Empty;
            Grant("TransitEntitySelector");
        }

        private static void Post_RouteEntryObjectValid(ITransitEntity obj, ref string reason, ref bool __result)
        {
            if (__result || !Active || !IsDock(obj)) return;
            __result = true;
            reason = string.Empty;
            Grant("RouteEntryUI");
        }

        private static void Post_IsDestinationValidReason(TransitRoute route, ItemInstance item,
                                                          ref string invalidReason, ref bool __result)
        {
            if (__result || !Active || !RouteTouchesUsableDock(route, true, item)) return;
            __result = true;
            invalidReason = string.Empty;
            Grant("IsDestinationValid");
        }

        private static void Post_IsDestinationValid(TransitRoute route, ItemInstance item, ref bool __result)
        {
            if (__result || !Active || !RouteTouchesUsableDock(route, true, item)) return;
            __result = true;
            Grant("IsDestinationValid(2)");
        }

        private static void Post_IsTransitRouteValidTemplate(TransitRoute route, ItemInstance templateItem,
                                                             ref string invalidReason, ref bool __result)
        {
            if (__result || !Active) return;
            // Either end may be the dock here: loading the van *and* emptying it are both valid.
            if (!RouteTouchesUsableDock(route, true, templateItem) &&
                !RouteTouchesUsableDock(route, false, templateItem)) return;
            __result = true;
            invalidReason = string.Empty;
            Grant("IsTransitRouteValid");
        }

        // ------------------------------------------------------------------ slot bridging

        /// <summary>
        /// Mirror each occupied dock's slot lists onto the storage of the vehicle parked in it.
        ///
        /// This used to be a Harmony postfix on <c>LoadingDock.get_InputSlots</c>. Do not go
        /// back to that: detouring an IL2CPP property getter that returns a generic collection
        /// and is called from native code throughout <c>Awake</c> crashes the process with an
        /// access violation inside <c>coreclr.dll</c> before the first scene finishes loading.
        /// Bisected and confirmed - those two postfixes alone reproduce it, and every other
        /// patch in this mod is fine. Reading and writing the same properties from our own
        /// tick is ordinary interop and carries none of that risk.
        /// </summary>
        internal static void SyncOccupiedDocks()
        {
            if (!Active || !Prefs.BridgeDockSlots.Value) return;

            // Slot lists and accepting flags are server state; a joining client that
            // bridged them locally would only ever diverge from what the host syncs.
            if (!Net.IsAuthority) return;

            // Dock occupancy changes on the order of minutes, and the one latency-sensitive
            // transition - a driver pulling out - goes through ReleaseBay synchronously. A
            // slow sweep over only the bays that can ever be bridged (owned properties)
            // replaces what used to be an interop-heavy walk of every dock in the world
            // twice a second.
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _nextSweepAt) return;
            _nextSweepAt = now + SweepIntervalSeconds;

            foreach (BayEntry bay in BayIndex.All())
            {
                LoadingDock dock = bay.Dock;
                if (dock == null) continue;
                try
                {
                    LandVehicle vehicle = Occupant(dock);
                    if (vehicle == null)
                    {
                        Unbridge(dock, BridgedInputs, false);
                        Unbridge(dock, BridgedOutputs, true);
                        Revoke(dock);
                        continue;
                    }

                    StorageEntity storage = vehicle.Storage;
                    SlotList source = storage != null ? storage.ItemSlots : null;
                    if (source == null) continue;

                    // A delivery van's cargo may be taken out (so a handler route can empty a
                    // delivery), but nothing may be loaded into it and the bay is not marked
                    // as accepting - the delivery system decides when that van is empty and
                    // leaves, and stray incoming stock would hold it hostage.
                    bool owned;
                    try { owned = vehicle.IsPlayerOwned; }
                    catch { owned = false; }

                    Bridge(dock, vehicle, source, BridgedOutputs, true);
                    if (owned)
                    {
                        Bridge(dock, vehicle, source, BridgedInputs, false);
                        Accept(dock);
                    }
                    else
                    {
                        Unbridge(dock, BridgedInputs, false);
                        Revoke(dock);
                    }
                }
                catch (Exception ex)
                {
                    DriversMod.Verbose("Dock sync failed: " + ex.Message);
                }
            }
        }

        /// <summary>
        /// A dock is a doorway, not a container - the storage it stands for is whatever is
        /// parked in it. If the game already reports slots of its own we leave them completely
        /// alone; we only step in when a dock is occupied yet reports nothing, which is the
        /// state that makes a route to it useless.
        /// </summary>
        private static void Bridge(LoadingDock dock, LandVehicle vehicle, SlotList source,
                                   Dictionary<IntPtr, IntPtr> ledger, bool output)
        {
            IntPtr dockKey = dock.Pointer;
            IntPtr vehicleKey = vehicle.Pointer;
            if (ledger.TryGetValue(dockKey, out IntPtr lent) && lent == vehicleKey)
            {
                // The game rebuilds a dock's slot lists at its own pace (occupant refreshes,
                // the distance-gated vehicle detector waking up) - observed live as a bridge
                // laid at load and empty again minutes later, which starves every route into
                // the bay. The ledger alone is therefore not proof; if the lent slots are
                // gone, lay them again.
                SlotList check = output ? dock.OutputSlots : dock.InputSlots;
                if (check != null && check.Count == source.Count) return;
                ledger.Remove(dockKey);
            }

            SlotList current = output ? dock.OutputSlots : dock.InputSlots;

            if (current != null && current.Count > 0 && !ledger.ContainsKey(dockKey))
            {
                // The base game populates this dock itself - nothing for us to do, ever.
                DriversMod.Verbose("Dock " + dock.Name + " already exposes " + current.Count +
                                   (output ? " output" : " input") + " slots; leaving them as-is.");
                ledger[dockKey] = vehicleKey;
                return;
            }

            if (current == null)
            {
                current = new SlotList();
                if (output) dock.OutputSlots = current; else dock.InputSlots = current;
            }

            current.Clear();
            for (int i = 0; i < source.Count; i++) current.Add(source[i]);
            ledger[dockKey] = vehicleKey;

            DriversMod.Verbose("Bridged " + source.Count + (output ? " output" : " input") +
                               " slots from " + vehicle.VehicleName + " into dock " + dock.Name + ".");
        }

        /// <summary>
        /// A bay reports <c>IsAcceptingItems == false</c> at all times in the base game - probed
        /// on a real save, every dock on every property. That flag is what the interface's
        /// default <c>GetInputCapacityForItem</c> consults, so without flipping it a route to a
        /// bay would report "destination full" forever no matter how many permission checks we
        /// overturn. Granted only while a vehicle is actually parked there.
        /// </summary>
        private static void Accept(LoadingDock dock)
        {
            if (dock.IsAcceptingItems) return;
            dock.IsAcceptingItems = true;
            AcceptingGranted.Add(dock.Pointer);
            DriversMod.Verbose("Dock " + dock.Name + " is now accepting items.");
        }

        /// <summary>
        /// Take the flag back when the vehicle leaves - but only if we were the ones who set
        /// it. Clearing a flag the base game raised for its own delivery would break deliveries.
        /// </summary>
        private static void Revoke(LoadingDock dock)
        {
            if (!AcceptingGranted.Remove(dock.Pointer)) return;
            dock.IsAcceptingItems = false;
        }

        /// <summary>
        /// Hand a bay back immediately, rather than waiting for the next sweep to notice.
        /// Called as a driver pulls out, so the bay stops advertising slots belonging to a van
        /// that is already leaving.
        /// </summary>
        internal static void ReleaseBay(LoadingDock dock)
        {
            if (dock == null) return;
            try
            {
                OccupantCache.Remove(dock.Pointer);
                Unbridge(dock, BridgedInputs, false);
                Unbridge(dock, BridgedOutputs, true);
                Revoke(dock);
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Releasing bay failed: " + ex.Message);
            }
        }

        /// <summary>Drop the slots we lent a dock once its vehicle has driven away.</summary>
        private static void Unbridge(LoadingDock dock, Dictionary<IntPtr, IntPtr> ledger, bool output)
        {
            if (!ledger.Remove(dock.Pointer)) return;
            SlotList current = output ? dock.OutputSlots : dock.InputSlots;
            if (current != null) current.Clear();
        }

        // ------------------------------------------------------------------ helpers

        internal static bool IsDock(ITransitEntity entity)
            => entity != null && entity.Pointer != IntPtr.Zero && entity.TryCast<LoadingDock>() != null;

        internal static LoadingDock AsDock(ITransitEntity entity)
            => entity == null || entity.Pointer == IntPtr.Zero ? null : entity.TryCast<LoadingDock>();

        /// <summary>
        /// Occupant lookups cross the interop boundary several times each, and one tick asks
        /// for the same dock's occupant from half a dozen places. A quarter-second of reuse
        /// collapses those into one real read without changing what any caller can observe
        /// across ticks; the one transition that must be seen immediately - a driver pulling
        /// out - invalidates explicitly via <see cref="ReleaseBay"/>.
        /// </summary>
        private static readonly Dictionary<IntPtr, LandVehicle> OccupantCache =
            new Dictionary<IntPtr, LandVehicle>();
        private static float _occupantsCachedAt = float.NegativeInfinity;
        private const float OccupantTtlSeconds = 0.25f;

        /// <summary>The vehicle standing in the bay, preferring one that actually drove in.</summary>
        internal static LandVehicle Occupant(LoadingDock dock)
        {
            if (dock == null) return null;

            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now - _occupantsCachedAt > OccupantTtlSeconds)
            {
                _occupantsCachedAt = now;
                OccupantCache.Clear();
            }
            if (OccupantCache.TryGetValue(dock.Pointer, out LandVehicle cached)) return cached;

            LandVehicle found = OccupantUncached(dock);
            OccupantCache[dock.Pointer] = found;
            return found;
        }

        private static LandVehicle OccupantUncached(LoadingDock dock)
        {
            try
            {
                // The dock's occupant registrations go stale — StaticOccupant was observed
                // still naming a van that had left on a run, which kept the bay bridged to a
                // vehicle in transit and let handlers load "an empty bay". Only believe a
                // registration the vehicle's own parking state confirms.
                LandVehicle v = ParkedHere(dock.DynamicOccupant, dock);
                if (v != null) return v;

                v = ParkedHere(dock.StaticOccupant, dock);
                if (v != null) return v;

                // VehicleDetector looks distance-gated (it carries ACTIVATION_DISTANCE_SQ and a
                // collidersEnabled flag), so a bay the player is nowhere near may never register
                // its occupant. Both ends of a bay-to-bay run are normally off-screen, which
                // would make that failure the norm rather than the exception - so fall back to
                // asking the parking spots directly, which are always accurate.
                ParkingLot lot = dock.Parking;
                var spots = lot != null ? lot.ParkingSpots : null;
                if (spots == null) return null;

                for (int i = 0; i < spots.Count; i++)
                {
                    ParkingSpot spot = spots[i];
                    if (spot == null) continue;
                    LandVehicle occupant = spot.OccupantVehicle;
                    if (occupant != null) return occupant;
                }
            }
            catch
            {
                // A half-spawned dock is not an occupied one.
            }
            return null;
        }

        /// <summary>
        /// The candidate, if it is really here: parked in this dock's lot, or physically
        /// standing in the bay (delivery vans are placed rather than parked, so they carry
        /// no lot reference). A van in transit is hundreds of metres away and fails both.
        /// </summary>
        private static LandVehicle ParkedHere(LandVehicle candidate, LoadingDock dock)
        {
            if (candidate == null) return null;
            try
            {
                ParkingLot lot = dock.Parking;
                if (lot != null && candidate.CurrentParkingLot == lot) return candidate;

                float distance = UnityEngine.Vector3.Distance(
                    candidate.transform.position, dock.transform.position);
                return distance < 20f ? candidate : null;
            }
            catch
            {
                return null;
            }
        }

        internal static StorageEntity DockStorage(LoadingDock dock)
        {
            LandVehicle v = Occupant(dock);
            return v != null ? v.Storage : null;
        }

        /// <summary>
        /// True when the interesting end of this route is a dock we can actually deliver to -
        /// meaning something is parked there with room for <paramref name="item"/>.
        /// A dock with no van is a genuinely invalid destination, so we let the base game's
        /// "no" stand and the employee reports the real problem.
        /// </summary>
        private static bool RouteTouchesUsableDock(TransitRoute route, bool destination, ItemInstance item)
        {
            if (route == null || route.Pointer == IntPtr.Zero) return false;

            LoadingDock dock = AsDock(destination ? route.Destination : route.Source);
            if (dock == null) return false;

            StorageEntity storage = DockStorage(dock);
            if (storage == null)
            {
                DriversMod.Verbose("Route names dock " + dock.name + " but nothing is parked there.");
                return false;
            }

            if (item == null || item.Pointer == IntPtr.Zero) return true;
            return destination ? storage.HowManyCanFit(item) > 0 : true;
        }
    }
}
