using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Il2CppScheduleOne.Delivery;
using Il2CppScheduleOne.Employees;
using Il2CppScheduleOne.Vehicles;
using GameConsole = Il2CppScheduleOne.Console;

namespace Drivers
{
    /// <summary>
    /// The player-facing surface, hung off the game's own console.
    ///
    /// Adding a real console command means subclassing an IL2CPP abstract class, which needs
    /// runtime type injection; intercepting <c>SubmitCommand</c> instead gets the same result
    /// with none of that risk. Bays are chosen by number from <c>driver bays</c>, mirroring how
    /// the game's own delivery UI addresses a bay as (property, dock index).
    /// </summary>
    internal static class Commands
    {
        private const string Verb = "driver";

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            int applied = 0;
            applied += Patch(harmony, new[] { typeof(string) }, nameof(Pre_SubmitString));
            applied += Patch(harmony, new[] { typeof(Il2CppSystem.Collections.Generic.List<string>) },
                             nameof(Pre_SubmitList));

            if (applied == 0)
                DriversMod.Warn("Console commands unavailable - 'driver' commands will not work.");
            else
                DriversMod.Log("Console commands ready. Open the console and type: driver help");
        }

        private static int Patch(HarmonyLib.Harmony harmony, Type[] args, string prefixName)
        {
            try
            {
                MethodInfo original = AccessTools.Method(typeof(GameConsole), "SubmitCommand", args);
                if (original == null) return 0;
                MethodInfo prefix = typeof(Commands).GetMethod(prefixName,
                    BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(original, prefix: new HarmonyMethod(prefix));
                return 1;
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Could not hook the console: " + ex.Message);
                return 0;
            }
        }

        // Returning false skips the game's own handler, which would otherwise report
        // "unrecognised command" over the top of our output.
        private static bool Pre_SubmitString(string args) => !TryHandle(Split(args));

        private static bool Pre_SubmitList(Il2CppSystem.Collections.Generic.List<string> args)
        {
            var managed = new List<string>();
            if (args != null)
            {
                for (int i = 0; i < args.Count; i++) managed.Add(args[i]);
            }
            return !TryHandle(managed);
        }

        /// <summary>Run a command line and return its output instead of only showing it.</summary>
        internal static List<string> RunCaptured(string line)
        {
            Feedback.BeginCapture();
            try
            {
                if (!TryHandle(Split(line))) Feedback.Say("not a driver command");
            }
            catch (Exception ex)
            {
                Feedback.Say("command failed: " + ex.Message);
            }
            return Feedback.EndCapture();
        }

        private static List<string> Split(string line)
        {
            var parts = new List<string>();
            if (string.IsNullOrEmpty(line)) return parts;
            foreach (string piece in line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                parts.Add(piece);
            return parts;
        }

        // ------------------------------------------------------------------ dispatch

        private static bool TryHandle(List<string> args)
        {
            if (args == null || args.Count == 0) return false;
            if (!string.Equals(args[0], Verb, StringComparison.OrdinalIgnoreCase)) return false;

            try
            {
                Feedback.Begin();
                Dispatch(args);
            }
            catch (Exception ex)
            {
                Say("driver: " + ex.Message);
                DriversMod.Warn("Command failed: " + ex);
            }
            return true;
        }

        private static void Dispatch(List<string> args)
        {
            string sub = args.Count > 1 ? args[1].ToLowerInvariant() : "help";
            var rest = args.GetRange(Math.Min(2, args.Count), Math.Max(0, args.Count - 2));

            switch (sub)
            {
                case "help": Help(); break;
                case "bays": Bays(); break;
                case "list": List(); break;
                case "fire": Fire(rest); break;
                case "source": SetBay(rest, true); break;
                case "dest":
                case "destination": SetBay(rest, false); break;
                case "threshold": SetThreshold(rest); break;
                case "vans": Vans(); break;
                case "van": SetVan(rest); break;
                case "addrun": AddRun(rest); break;
                case "why": Why(rest); break;
                case "go": SetEnabled(rest, true); break;
                case "stop": SetEnabled(rest, false); break;
                case "taxi": Taxi(rest); break;
                case "come": Come(rest); break;
                default: Say("driver: unknown subcommand '" + sub + "'. Try: driver help"); break;
            }
        }

        private static void Help()
        {
            Say("driver - employees who drive loaded vans between loading bays.");
            Say("Hire drivers from Manny the fixer. Handlers still do the loading:");
            Say("give one a clipboard route into the bay.");
            Say("  driver bays                  number every loading bay you own");
            Say("  driver list                  your drivers and their runs");
            Say("  driver source [d] <bay>      bay to collect from");
            Say("  driver dest [d] <bay>        bay to deliver to");
            Say("  driver threshold [d] <n>     cargo aboard before setting off");
            Say("  driver vans                  number every vehicle you own");
            Say("  driver van [d] <n|none>      assign a vehicle to the driver");
            Say("  driver go [d] / stop [d]     start or pause the run");
            Say("  driver why [d]               explain exactly what a driver is doing");
            Say("  driver addrun [d]            add a second run to alternate with");
            Say("  driver taxi [d] <bay>        ride along: stand by the van, arrive at that bay");
            Say("  driver come [d]              bring the van to the bay nearest you");
            Say("  driver fire [d]              back to normal duties, at their old wage");
            Say("[d] is the driver number from 'driver list'; omit it when you have only one.");
        }

        // ------------------------------------------------------------------ bays

        private static void Bays()
        {
            List<BayEntry> bays = BayIndex.All();
            if (bays.Count == 0)
            {
                Say("No loading bays on any property you own.");
                return;
            }

            for (int i = 0; i < bays.Count; i++)
            {
                BayEntry bay = bays[i];
                LandVehicle van = DockTransitAccess.Occupant(bay.Dock);
                Say("[" + i + "] " + bay.Label + (van != null ? "  - " + van.VehicleName + " parked" : ""));
            }
        }

        private static void SetBay(List<string> args, bool source)
        {
            if (!Resolve(args, out DriverRecord record, out string valueText)) return;

            List<BayEntry> bays = BayIndex.All();
            if (!int.TryParse(valueText, out int index) || index < 0 || index >= bays.Count)
            {
                Say("Give a bay number from 'driver bays' (0 to " + Math.Max(0, bays.Count - 1) + ").");
                return;
            }

            DriverRun run = EnsureRun(record);
            BayRef picked = bays[index].Ref;
            BayRef other = source ? run.Destination : run.Source;

            if (other.IsSet && other.Equals(picked))
            {
                Say("Source and destination have to be different bays.");
                return;
            }

            // A driver collects from home: the source bay must be on their own property.
            // The destination may be any other bay - that is the whole point of a driver.
            if (source)
            {
                string home = Roster.AssignedPropertyCode(record);
                if (!string.IsNullOrEmpty(home) &&
                    !string.Equals(picked.PropertyCode, home, StringComparison.OrdinalIgnoreCase))
                {
                    Say(record.DisplayName + " collects from their assigned property only - " +
                        "pick a bay there, or transfer them first.");
                    return;
                }
            }

            if (source) run.Source = picked; else run.Destination = picked;
            Roster.MarkDirty();
            Roster.Save();

            Say((source ? "Collecting from " : "Delivering to ") + bays[index].Label + ".");
            if (run.IsComplete && !run.Enabled)
                Say("Ready. Run 'driver go" + IndexSuffix(record) + "' to start.");
        }

        private static void SetThreshold(List<string> args)
        {
            if (!Resolve(args, out DriverRecord record, out string valueText)) return;
            if (!int.TryParse(valueText, out int count) || count <= 0)
            {
                Say("Give a positive number, e.g. driver threshold 20");
                return;
            }
            DriverRun run = EnsureRun(record);
            run.DepartThreshold = count;
            Roster.MarkDirty();
            Roster.Save();
            Say(record.DisplayName + " will set off once the van holds " + count + ".");
        }

        // ------------------------------------------------------------------ roster

        private static void List()
        {
            List<DriverRecord> drivers = Roster.Current.Drivers;
            if (drivers.Count == 0)
            {
                Say("No drivers yet. Hire one from Manny the fixer.");
                return;
            }

            for (int i = 0; i < drivers.Count; i++)
            {
                DriverRecord d = drivers[i];
                bool present = Roster.ResolveEmployee(d.EmployeeGuid) != null;
                Say("[" + i + "] " + d.DisplayName + (present ? "" : "  (not in the world)") +
                    "  - " + DriveEngine.Describe(d.EmployeeGuid));

                for (int r = 0; r < d.Runs.Count; r++)
                {
                    DriverRun run = d.Runs[r];
                    Say("      " + (r == d.ActiveRun ? "*" : " ") + r + ": " +
                        BayIndex.Label(run.Source) + "  ->  " + BayIndex.Label(run.Destination) +
                        "   at " + run.DepartThreshold + (run.Enabled ? "" : "   (stopped)"));
                }
            }
        }

        private static void Fire(List<string> args)
        {
            DriverRecord record = RecordFrom(args, 0);
            if (record == null) return;
            string name = record.DisplayName;
            if (Roster.Demote(record.EmployeeGuid)) Say(name + " is back on normal duties.");
        }

        private static void AddRun(List<string> args)
        {
            DriverRecord record = RecordFrom(args, 0);
            if (record == null) return;
            if (record.Runs.Count >= Prefs.MaxRoutesPerDriver.Value)
            {
                Say("That driver already has the maximum of " + Prefs.MaxRoutesPerDriver.Value + " runs.");
                return;
            }
            record.Runs.Add(new DriverRun { DepartThreshold = Prefs.MaxItemsPerTrip.Value, Enabled = false });
            record.ActiveRun = record.Runs.Count - 1;
            Roster.MarkDirty();
            Roster.Save();
            Say("Added run " + record.ActiveRun + ". Set its source and destination next.");
        }

        private static void SetEnabled(List<string> args, bool enabled)
        {
            DriverRecord record = RecordFrom(args, 0);
            if (record == null) return;
            DriverRun run = EnsureRun(record);

            if (enabled && !run.IsComplete)
            {
                Say("That run still needs a source and a destination bay. Try 'driver bays'.");
                return;
            }

            // 'driver go' with any trip underway must not touch it: Restart is a hard
            // interrupt (it tears down an in-flight leg for taxis and fault recovery),
            // and calling it on a healthy mid-street drive was watched cancelling the
            // leg and stranding the van. This includes a live TAXI - its run is paused,
            // and the advertised "driver go to resume after" would otherwise cancel the
            // very ride it refers to. Enable the run now; it resumes when the trip ends.
            if (enabled && DriveEngine.IsOnTrip(record.EmployeeGuid))
            {
                bool taxiActive = record.TaxiTarget.IsSet;
                if (!run.Enabled)
                {
                    run.Enabled = true;
                    Roster.MarkDirty();
                    Roster.Save();
                }
                Say(taxiActive
                    ? record.DisplayName + " finishes the taxi first - the run resumes after it."
                    : record.DisplayName + " is already on it: " +
                      DriveEngine.Describe(record.EmployeeGuid));
                return;
            }

            // 'driver stop' stops everything, a pending or rolling taxi included -
            // it is also the documented way to cancel a taxi whose van went missing.
            if (!enabled && record.TaxiTarget.IsSet)
            {
                record.ClearTaxi();
                DriveEngine.Restart(record.EmployeeGuid);
                Say("The taxi is cancelled.");
            }

            run.Enabled = enabled;
            if (enabled) DriveEngine.Restart(record.EmployeeGuid);
            Roster.MarkDirty();
            Roster.Save();
            Say(record.DisplayName + (enabled ? " is on the road." : " has stopped."));
        }

        /// <summary>
        /// Everything standing between a driver and a delivery, in one place. The first live
        /// test produced 260 identical "cannot work" lines with no way to see which of several
        /// preconditions was the failing one; this is the answer to that.
        /// </summary>
        private static void Why(List<string> args)
        {
            DriverRecord record = RecordFrom(args, 0);
            if (record == null) return;

            Employee employee = Roster.ResolveEmployee(record.EmployeeGuid);
            if (employee == null)
            {
                Say(record.DisplayName + " is not in the world right now.");
                return;
            }

            Say("--- " + record.DisplayName + " ---");
            Say("  trip: " + DriveEngine.Describe(record.EmployeeGuid));

            try
            {
                Say("  canWork=" + employee.CanWork() +
                    "  fired=" + employee.Fired +
                    "  paidToday=" + employee.PaidForToday +
                    "  waitingOutside=" + employee.IsWaitingOutside +
                    "  bed=" + (employee.GetHome() != null ? "assigned" : "NONE - assign one"));
            }
            catch (Exception ex)
            {
                Say("  could not read work state: " + ex.Message);
            }

            DriverRun run = record.CurrentRun();
            if (run == null)
            {
                Say("  no run configured. 'driver bays', then source and dest.");
                return;
            }

            Say("  run: " + BayIndex.Label(run.Source) + " -> " + BayIndex.Label(run.Destination) +
                "  departAt=" + run.DepartThreshold + (run.Enabled ? "" : "  (stopped)"));

            LoadingDock source = BayIndex.Resolve(run.Source);
            LoadingDock dest = BayIndex.Resolve(run.Destination);
            Describe("source", run.Source, source);
            Describe("dest  ", run.Destination, dest);

            LandVehicle van = DriveEngine.VehicleFor(record);
            if (van == null)
            {
                Say(string.IsNullOrEmpty(record.VehicleGuid)
                    ? "  van: none assigned. 'driver vans' then 'driver van [d] <n>', or the clipboard."
                    : "  van: assigned but not found in the world (sold or missing?).");
                return;
            }

            try
            {
                Say("  van: " + van.VehicleName + "  owned=" + van.IsPlayerOwned +
                    "  parked=" + van.isParked + "  cargo=" + Cargo(van) +
                    "  at=" + WhereIs(van));
            }
            catch (Exception ex)
            {
                Say("  van: could not read (" + ex.Message + ")");
            }
        }

        /// <summary>
        /// Every property names its bays "Loading Dock 1", "Loading Dock 2" - the names repeat,
        /// so printing one on its own is actively misleading. Always lead with the bay label.
        /// </summary>
        private static void Describe(string which, BayRef reference, LoadingDock dock)
        {
            if (dock == null)
            {
                Say("  " + which + ": " + BayIndex.Label(reference) +
                    " - not resolvable; is that property still owned?");
                return;
            }
            try
            {
                LandVehicle van = DockTransitAccess.Occupant(dock);
                Say("  " + which + ": " + BayIndex.Label(reference) +
                    "  accepting=" + dock.IsAcceptingItems +
                    "  inSlots=" + (dock.InputSlots != null ? dock.InputSlots.Count : 0) +
                    "  outSlots=" + (dock.OutputSlots != null ? dock.OutputSlots.Count : 0) +
                    "  van=" + (van != null ? van.VehicleName : "<none>"));
            }
            catch (Exception ex)
            {
                Say("  " + which + ": could not read (" + ex.Message + ")");
            }
        }

        /// <summary>Which bay a vehicle is sitting in, or how far it is from anywhere useful.</summary>
        private static string WhereIs(LandVehicle van)
        {
            try
            {
                foreach (BayEntry bay in BayIndex.All())
                {
                    LandVehicle occupant = DockTransitAccess.Occupant(bay.Dock);
                    if (occupant != null && occupant == van) return bay.Label;
                }
                return "not at any bay";
            }
            catch
            {
                return "unknown";
            }
        }

        private static int Cargo(LandVehicle van)
        {
            try
            {
                var storage = van.Storage;
                var slots = storage != null ? storage.ItemSlots : null;
                if (slots == null) return 0;
                int total = 0;
                for (int i = 0; i < slots.Count; i++)
                {
                    if (slots[i] != null && slots[i].ItemInstance != null) total += slots[i].Quantity;
                }
                return total;
            }
            catch
            {
                return 0;
            }
        }

        // ------------------------------------------------------------------ taxi

        /// <summary>
        /// Ride along: the van the player is standing next to is driven to the chosen bay,
        /// and the player arrives with it. The active run pauses so it cannot immediately
        /// reclaim the van.
        /// </summary>
        /// <summary>Every vehicle the player owns, numbered for 'driver van'.</summary>
        private static void Vans()
        {
            var vehicles = DriveEngine.OwnedVehicles();
            if (vehicles.Count == 0)
            {
                Say("You own no vehicles.");
                return;
            }

            for (int i = 0; i < vehicles.Count; i++)
            {
                LandVehicle van = vehicles[i].Value;
                string assignee = "";
                foreach (DriverRecord d in Roster.Current.Drivers)
                {
                    if (d != null && string.Equals(d.VehicleGuid, vehicles[i].Key,
                                                   StringComparison.OrdinalIgnoreCase))
                    {
                        assignee = "  - assigned to " + d.DisplayName;
                        break;
                    }
                }
                Say("[" + i + "] " + SafeVanName(van) + "  - " + WhereIs(van) + assignee);
            }
        }

        /// <summary>Assign a vehicle (from 'driver vans') to a driver, or 'none' to clear.</summary>
        private static void SetVan(List<string> args)
        {
            if (!Resolve(args, out DriverRecord record, out string valueText)) return;

            if (string.Equals(valueText, "none", StringComparison.OrdinalIgnoreCase))
            {
                record.VehicleGuid = string.Empty;
                Roster.MarkDirty();
                Roster.Save();
                Say(record.DisplayName + " no longer has a van assigned.");
                return;
            }

            var vehicles = DriveEngine.OwnedVehicles();
            if (!int.TryParse(valueText, out int index) || index < 0 || index >= vehicles.Count)
            {
                Say("Give a vehicle number from 'driver vans' (0 to " +
                    Math.Max(0, vehicles.Count - 1) + "), or 'none'.");
                return;
            }

            string guid = vehicles[index].Key;
            foreach (DriverRecord other in Roster.Current.Drivers)
            {
                if (other == null || other == record) continue;
                if (string.Equals(other.VehicleGuid, guid, StringComparison.OrdinalIgnoreCase))
                {
                    other.VehicleGuid = string.Empty;
                    Say("Taken from " + other.DisplayName + ".");
                }
            }

            record.VehicleGuid = guid;
            Roster.MarkDirty();
            Roster.Save();
            Say(record.DisplayName + " now drives the " + SafeVanName(vehicles[index].Value) + ".");
        }

        private static void Taxi(List<string> args)
        {
            if (!Resolve(args, out DriverRecord record, out string valueText)) return;

            List<BayEntry> bays = BayIndex.All();
            if (!int.TryParse(valueText, out int index) || index < 0 || index >= bays.Count)
            {
                Say("Give a bay number from 'driver bays' (0 to " + Math.Max(0, bays.Count - 1) + ").");
                return;
            }

            Vector3? player = PlayerPosition();
            if (player == null)
            {
                Say("Cannot find you in the world.");
                return;
            }

            // The taxi is the driver's own assigned van, which must be parked in a bay
            // with the player standing beside it.
            LandVehicle van = DriveEngine.AssignedVehicle(record);
            if (van == null)
            {
                Say(record.DisplayName + " has no van assigned - 'driver van' or the clipboard.");
                return;
            }

            BayEntry from = BayOf(van);
            if (from == null)
            {
                Say("Their van (" + SafeVanName(van) + ") is not parked in a loading bay.");
                return;
            }

            float distance;
            try { distance = Vector3.Distance(van.transform.position, player.Value); }
            catch { distance = float.MaxValue; }
            if (distance > 15f)
            {
                Say("Stand next to their van (" + SafeVanName(van) + " at " + from.Label + ").");
                return;
            }

            if (from.Ref.Equals(bays[index].Ref))
            {
                Say("You are already at " + bays[index].Label + ".");
                return;
            }

            StartTaxi(record, from, bays[index], rideAlong: true,
                "Hop in - " + record.DisplayName + " is taking you to " + bays[index].Label +
                ". You will arrive with the van.");
        }

        /// <summary>The bay a vehicle currently occupies, if any.</summary>
        private static BayEntry BayOf(LandVehicle van)
        {
            if (van == null) return null;
            foreach (BayEntry bay in BayIndex.All())
            {
                if (DockTransitAccess.Occupant(bay.Dock) == van) return bay;
            }
            return null;
        }

        /// <summary>Bring the van to the bay nearest the player, without the ride.</summary>
        private static void Come(List<string> args)
        {
            DriverRecord record = RecordFrom(args, 0);
            if (record == null) return;

            Vector3? player = PlayerPosition();
            if (player == null)
            {
                Say("Cannot find you in the world.");
                return;
            }

            List<BayEntry> bays = BayIndex.All();
            LandVehicle van = DriveEngine.AssignedVehicle(record);
            if (van == null)
            {
                Say(record.DisplayName + " has no van assigned - 'driver van' or the clipboard.");
                return;
            }

            // A van in a bay is collected from that bay. A van anywhere else - left
            // mid-street by an interrupted drive, or abandoned after a borrow - is
            // fetched from where it stands: the player asked, so this is not the
            // forbidden "draft a van the player parked deliberately" case.
            BayEntry from = BayOf(van);
            bool fetchInPlace = from == null;

            BayEntry target = null;
            float best = float.MaxValue;
            foreach (BayEntry bay in bays)
            {
                if (from != null && bay.Ref.Equals(from.Ref)) continue;
                try
                {
                    var lot = bay.Dock.Parking;
                    Transform anchor = lot != null && lot.EntryPoint != null
                        ? lot.EntryPoint
                        : bay.Dock.transform;
                    float d = Vector3.Distance(anchor.position, player.Value);
                    if (d < best)
                    {
                        best = d;
                        target = bay;
                    }
                }
                catch
                {
                    // skip
                }
            }
            if (target == null)
            {
                Say("No other bay to bring the van to.");
                return;
            }

            if (fetchInPlace)
            {
                StartTaxiFromAnywhere(record, target,
                    record.DisplayName + " is fetching the " + SafeVanName(van) +
                    " from where it stands and bringing it to " + target.Label + ".");
                return;
            }

            StartTaxi(record, from, target, rideAlong: false,
                record.DisplayName + " is bringing the " + SafeVanName(van) + " from " +
                from.Label + " to " + target.Label + ".");
        }

        private static void StartTaxi(DriverRecord record, BayEntry from, BayEntry target,
                                      bool rideAlong, string message)
        {
            WarnIfTripInterrupted(record);
            PauseRunForTaxi(record);
            record.TaxiFrom = from.Ref;
            record.TaxiTarget = target.Ref;
            record.TaxiRideAlong = rideAlong;
            DriveEngine.Restart(record.EmployeeGuid);
            Say(message);
        }

        /// <summary>The stranded-van recovery: collect the van wherever it stands.</summary>
        private static void StartTaxiFromAnywhere(DriverRecord record, BayEntry target, string message)
        {
            WarnIfTripInterrupted(record);
            PauseRunForTaxi(record);
            record.TaxiFrom = new BayRef(DriveEngine.AnywhereBayCode, 0);
            record.TaxiTarget = target.Ref;
            record.TaxiRideAlong = false;
            DriveEngine.Restart(record.EmployeeGuid);
            Say(message);
        }

        /// <summary>A taxi request wins over a trip in progress - but say so, out loud,
        /// rather than silently calling off a delivery leg with cargo aboard.</summary>
        private static void WarnIfTripInterrupted(DriverRecord record)
        {
            if (DriveEngine.IsOnTrip(record.EmployeeGuid))
                Say("Their current trip is called off - the taxi comes first.");
        }

        private static void PauseRunForTaxi(DriverRecord record)
        {
            DriverRun active = record.CurrentRun();
            if (active != null && active.Enabled)
            {
                active.Enabled = false;
                Roster.MarkDirty();
                Roster.Save();
                Say("Their run is paused - 'driver go" + IndexSuffix(record) + "' to resume it after.");
            }
        }

        private static Vector3? PlayerPosition()
        {
            try
            {
                var movement = UnityEngine.Object.FindObjectOfType<
                    Il2CppScheduleOne.PlayerScripts.PlayerMovement>();
                return movement != null ? movement.transform.position : (Vector3?)null;
            }
            catch
            {
                return null;
            }
        }

        private static string SafeVanName(LandVehicle van)
        {
            try { return van.VehicleName ?? "van"; }
            catch { return "van"; }
        }

        // ------------------------------------------------------------------ arg plumbing

        /// <summary>
        /// Accepts "&lt;value&gt;" when there is only one driver, or "&lt;driver&gt; &lt;value&gt;"
        /// otherwise - typing an index you do not need is friction for the common case.
        /// </summary>
        private static bool Resolve(List<string> args, out DriverRecord record, out string value)
        {
            record = null;
            value = null;

            if (args.Count >= 2)
            {
                record = RecordFrom(args, 0);
                value = args[1];
            }
            else if (args.Count == 1)
            {
                record = RecordFrom(new List<string>(), 0);
                value = args[0];
            }
            else
            {
                Say("Missing a value. Try 'driver help'.");
                return false;
            }
            return record != null && value != null;
        }

        private static DriverRecord RecordFrom(List<string> args, int index)
        {
            List<DriverRecord> drivers = Roster.Current.Drivers;
            if (drivers.Count == 0)
            {
                Say("No drivers yet. Hire one from Manny the fixer.");
                return null;
            }

            if (args.Count <= index)
            {
                if (drivers.Count == 1) return drivers[0];
                Say("Which driver? Run 'driver list' and pass the number.");
                return null;
            }

            string text = args[index];
            if (!int.TryParse(text, out int n) || n < 0 || n >= drivers.Count)
            {
                Say("No driver numbered '" + text + "'. Run 'driver list'.");
                return null;
            }
            return drivers[n];
        }

        private static string IndexSuffix(DriverRecord record)
        {
            int i = Roster.Current.Drivers.IndexOf(record);
            return Roster.Current.Drivers.Count > 1 ? " " + i : string.Empty;
        }

        private static DriverRun EnsureRun(DriverRecord record)
        {
            DriverRun run = record.CurrentRun();
            if (run != null) return run;

            run = new DriverRun { DepartThreshold = Prefs.MaxItemsPerTrip.Value, Enabled = false };
            record.Runs.Add(run);
            record.ActiveRun = record.Runs.Count - 1;
            return run;
        }

        /// <summary>
        /// Print a line of command output.
        ///
        /// This goes to the mod's own on-screen overlay, not the game console: the game's
        /// console has no output area at all, so anything sent there is invisible.
        /// </summary>
        private static void Say(string message) => Feedback.Say(message);
    }
}
