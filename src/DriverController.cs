using System;
using System.Collections.Generic;
using Il2CppScheduleOne.Employees;

namespace Drivers
{
    /// <summary>
    /// Ticks the roster.
    ///
    /// Almost nothing lives here any more. A driver only drives, so the decision-making sits
    /// in <see cref="TripPlanner"/> (pure, tested) and the vehicle work in
    /// <see cref="DriveEngine"/>. Moving product between shelves and bays is a handler's job,
    /// done with the game's own clipboard routes.
    /// </summary>
    internal static class DriverController
    {
        private static readonly Dictionary<string, float> LastExplained = new Dictionary<string, float>();
        private const float ExplainCooldownSeconds = 60f;

        /// <summary>When each missing employee was first noticed missing.</summary>
        private static readonly Dictionary<string, float> MissingSince = new Dictionary<string, float>();

        /// <summary>
        /// How long an employee may be continuously missing before their record is dropped.
        /// The mod's roster saves the instant a driver is hired, but the game saves on its
        /// own schedule - quit without saving and the next load has a record whose employee
        /// never existed. Long enough that a slow world load cannot trip it.
        /// </summary>
        private const float MissingGraceSeconds = 120f;

        internal static void ResetSceneState()
        {
            LastExplained.Clear();
            MissingSince.Clear();
        }

        internal static void Tick(DriverRoster roster)
        {
            if (roster == null || roster.Drivers == null) return;

            List<string> orphaned = null;
            float now = UnityEngine.Time.realtimeSinceStartup;

            for (int i = 0; i < roster.Drivers.Count; i++)
            {
                DriverRecord record = roster.Drivers[i];
                if (record == null) continue;
                try
                {
                    Employee employee = Roster.ResolveEmployee(record.EmployeeGuid);
                    if (employee == null)
                    {
                        if (!MissingSince.TryGetValue(record.EmployeeGuid, out float since))
                            MissingSince[record.EmployeeGuid] = since = now;

                        if (now - since > MissingGraceSeconds)
                            (orphaned ?? (orphaned = new List<string>())).Add(record.EmployeeGuid);
                        else
                            Explain(record, "is not in the world right now.");
                        continue;
                    }

                    MissingSince.Remove(record.EmployeeGuid);
                    MaintainAssignment(record, employee);
                    DriveEngine.Tick(record, employee);
                }
                catch (Exception ex)
                {
                    DriversMod.Warn("Driver " + record.DisplayName + " threw: " + ex.Message);
                }
            }

            if (orphaned == null) return;
            foreach (string guid in orphaned)
            {
                DriverRecord record = roster.Find(guid);
                MissingSince.Remove(guid);
                if (record == null) continue;
                DriversMod.Log(record.DisplayName + " no longer exists in this save (hired in " +
                               "an unsaved session, or fired through the game) - removing them " +
                               "from the driver roster.");
                // Restore any in-flight leg and free the vehicle claim before the record
                // disappears - after removal nothing ticks this guid again.
                DriveEngine.AbortTrip(record, null);
                roster.Remove(guid);
                Roster.MarkDirty();
                Roster.Save();
            }
        }

        /// <summary>
        /// A transferred driver keeps the job but not the runs. The rule a run lives by -
        /// its collect bay sits on the driver's own property - is checked against the LIVE
        /// assignment every tick, so however the game moves an employee (the transfer
        /// dialogue, or anything else), the stale runs are cleared, the record follows the
        /// new property, and the driver reports "no run set up" until given a new one.
        /// An in-flight trip aborts cleanly on its next tick: the run is gone, and the
        /// engine's abort path already restores a hidden or driving van.
        /// </summary>
        private static void MaintainAssignment(DriverRecord record, Employee employee)
        {
            try
            {
                string live = Roster.SafePropertyCode(employee);
                if (string.IsNullOrEmpty(live)) return;   // unreadable - never clear on a hiccup

                if (!string.Equals(record.PropertyCode, live, StringComparison.OrdinalIgnoreCase))
                {
                    record.PropertyCode = live;
                    Roster.MarkDirty();
                    // A moved driver stands down from any taxi too - this must not hide
                    // behind the runs check below, or a runless driver mid-'driver come'
                    // keeps hauling the old property's van after the transfer.
                    if (record.TaxiTarget.IsSet || record.TaxiFrom.IsSet)
                    {
                        record.ClearTaxi();
                        Roster.Save();
                        DriversMod.Log(record.DisplayName + "'s taxi was cancelled - they now " +
                                       "work from '" + live + "'.");
                    }
                }

                if (record.Runs == null || record.Runs.Count == 0) return;

                bool stale = false;
                for (int i = 0; i < record.Runs.Count; i++)
                {
                    DriverRun run = record.Runs[i];
                    if (run != null && run.Source.IsSet &&
                        !string.Equals(run.Source.PropertyCode, live, StringComparison.OrdinalIgnoreCase))
                    {
                        stale = true;
                        break;
                    }
                }
                if (!stale) return;

                record.Runs.Clear();
                record.ActiveRun = 0;
                record.ClearTaxi();
                Roster.MarkDirty();
                Roster.Save();
                DriversMod.Log(record.DisplayName + " now works from '" + live + "' - their old " +
                               "runs were cleared. Set up a new run on their clipboard.");
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Assignment upkeep failed: " + ex.Message);
            }
        }

        /// <summary>Rate-limited per-driver explanation, so a stuck driver does not flood the log.</summary>
        internal static void Explain(DriverRecord record, string message)
        {
            string key = record.EmployeeGuid + "|" + message;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (LastExplained.TryGetValue(key, out float when) && now - when < ExplainCooldownSeconds) return;
            LastExplained[key] = now;
            DriversMod.Log(record.DisplayName + " " + message);
        }
    }
}
