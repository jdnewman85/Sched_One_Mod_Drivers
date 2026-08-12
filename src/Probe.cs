using System;
using System.IO;
using System.Text;
using MelonLoader.Utils;
using Il2CppScheduleOne.Delivery;
using Il2CppScheduleOne.Employees;
using Il2CppScheduleOne.Map;
using Il2CppScheduleOne.Storage;
using Il2CppScheduleOne.Vehicles;
using Il2CppProperty = Il2CppScheduleOne.Property.Property;

namespace Drivers
{
    /// <summary>
    /// Writes what the mod can actually see to <c>UserData/Drivers_probe.txt</c>.
    ///
    /// IL2CPP interop assemblies carry signatures but no method bodies, so a handful of
    /// facts about docks - chiefly whether an occupied dock reports its vehicle's slots on
    /// its own - cannot be settled by reading the assemblies. This answers them from a
    /// running game instead of guessing.
    /// </summary>
    internal static class Probe
    {
        internal static void Run()
        {
            var sb = new StringBuilder();
            sb.AppendLine("Drivers probe");
            sb.AppendLine("generated " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine(new string('=', 72));
            sb.AppendLine();

            Section(sb, "Properties and loading docks", () => DumpProperties(sb));
            Section(sb, "Land vehicles", () => DumpVehicles(sb));
            Section(sb, "Employees", () => DumpEmployees(sb));

            string path = Path.Combine(MelonEnvironment.UserDataDirectory, "Drivers_probe.txt");
            File.WriteAllText(path, sb.ToString());
            DriversMod.Log("Probe written to " + path);
        }

        private static void Section(StringBuilder sb, string title, Action body)
        {
            sb.AppendLine("## " + title);
            sb.AppendLine();
            try
            {
                body();
            }
            catch (Exception ex)
            {
                sb.AppendLine("  !! section failed: " + ex);
            }
            sb.AppendLine();
        }

        private static void DumpProperties(StringBuilder sb)
        {
            var properties = UnityEngine.Object.FindObjectsOfType<Il2CppProperty>();
            if (properties == null || properties.Length == 0)
            {
                sb.AppendLine("  none found");
                return;
            }

            for (int i = 0; i < properties.Length; i++)
            {
                Il2CppProperty p = properties[i];
                if (p == null) continue;

                sb.AppendLine("  " + Safe(() => p.PropertyName) + "  [code " + Safe(() => p.PropertyCode) +
                              "]  owned=" + Safe(() => p.IsOwned.ToString()) +
                              "  employees=" + Safe(() => p.Employees != null ? p.Employees.Count.ToString() : "?") +
                              "  docks=" + Safe(() => p.LoadingDockCount.ToString()));

                var docks = p.LoadingDocks;
                if (docks == null) continue;

                for (int d = 0; d < docks.Length; d++)
                {
                    LoadingDock dock = docks[d];
                    if (dock == null) continue;
                    DumpDock(sb, d, dock);
                }
            }
        }

        private static void DumpDock(StringBuilder sb, int index, LoadingDock dock)
        {
            LandVehicle occupant = DockTransitAccess.Occupant(dock);
            StorageEntity storage = occupant != null ? occupant.Storage : null;

            sb.AppendLine("      dock[" + index + "] " + Safe(() => dock.Name));
            sb.AppendLine("        inUse=" + Safe(() => dock.IsInUse.ToString()) +
                          "  selectable=" + Safe(() => dock.Selectable.ToString()) +
                          "  accepting=" + Safe(() => dock.IsAcceptingItems.ToString()) +
                          "  accessPoints=" + Safe(() => dock.AccessPoints != null
                              ? dock.AccessPoints.Length.ToString() : "null"));
            sb.AppendLine("        occupant=" + (occupant != null
                              ? Safe(() => occupant.VehicleName) + " (" + Safe(() => occupant.VehicleCode) + ")"
                              : "<empty>"));

            // The question this probe exists to answer: does an occupied dock expose the
            // parked vehicle's slots by itself, or is the bridge in DockTransitAccept needed?
            sb.AppendLine("        dock.InputSlots=" + Safe(() => dock.InputSlots != null
                              ? dock.InputSlots.Count.ToString() : "null") +
                          "  dock.OutputSlots=" + Safe(() => dock.OutputSlots != null
                              ? dock.OutputSlots.Count.ToString() : "null") +
                          "  vehicle.Storage.ItemSlots=" + Safe(() => storage != null && storage.ItemSlots != null
                              ? storage.ItemSlots.Count.ToString() : "n/a"));

            ParkingLot lot = Safe(() => dock.Parking, null);
            sb.AppendLine("        parking=" + (lot != null
                              ? Safe(() => lot.ParkingSpots != null ? lot.ParkingSpots.Count.ToString() : "0") + " spots"
                              : "<none>"));
        }

        private static void DumpVehicles(StringBuilder sb)
        {
            var vehicles = UnityEngine.Object.FindObjectsOfType<LandVehicle>();
            if (vehicles == null || vehicles.Length == 0)
            {
                sb.AppendLine("  none found");
                return;
            }

            for (int i = 0; i < vehicles.Length; i++)
            {
                LandVehicle v = vehicles[i];
                if (v == null) continue;
                StorageEntity s = Safe(() => v.Storage, null);
                sb.AppendLine("  " + Safe(() => v.VehicleName) + " (" + Safe(() => v.VehicleCode) + ")" +
                              "  playerOwned=" + Safe(() => v.IsPlayerOwned.ToString()) +
                              "  parked=" + Safe(() => v.isParked.ToString()) +
                              "  storageSlots=" + Safe(() => s != null && s.ItemSlots != null
                                  ? s.ItemSlots.Count.ToString() : "none") +
                              "  agent=" + Safe(() => v.Agent != null ? "yes" : "no"));
            }
        }

        private static void DumpEmployees(StringBuilder sb)
        {
            var employees = UnityEngine.Object.FindObjectsOfType<Employee>();
            if (employees == null || employees.Length == 0)
            {
                sb.AppendLine("  none found");
                return;
            }

            for (int i = 0; i < employees.Length; i++)
            {
                Employee e = employees[i];
                if (e == null) continue;
                sb.AppendLine("  " + Safe(() => e.FullName) +
                              "  type=" + Safe(() => e.EmployeeType.ToString()) +
                              "  wage=" + Safe(() => e.DailyWage.ToString()) +
                              "  fee=" + Safe(() => e.SigningFee.ToString()) +
                              "  property=" + Safe(() => e.AssignedProperty != null
                                  ? e.AssignedProperty.PropertyName : "<none>") +
                              "  moveItemBehaviour=" + Safe(() => e.MoveItemBehaviour != null ? "yes" : "no"));
            }
        }

        // Interop getters throw on half-spawned objects far more readily than managed ones,
        // and a probe that dies halfway is worse than useless.
        private static string Safe(Func<string> get)
        {
            try { return get() ?? "null"; }
            catch (Exception ex) { return "<" + ex.GetType().Name + ">"; }
        }

        private static T Safe<T>(Func<T> get, T fallback) where T : class
        {
            try { return get(); }
            catch { return fallback; }
        }
    }
}
