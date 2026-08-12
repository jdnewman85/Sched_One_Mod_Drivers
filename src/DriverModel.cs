using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Drivers
{
    /// <summary>
    /// Points at one loading bay as (property code, dock index).
    ///
    /// That is the game's own convention rather than a compromise: its delivery saves record
    /// <c>"DestinationCode": "storageunit", "LoadingDockIndex": 0</c>, and the delivery UI is
    /// built on the same pair. A dock's <c>GUID</c> is deliberately not used - nothing in the
    /// game persists it, and <c>BakedGUID</c> can be empty, in which case every dock would
    /// compare equal to every other.
    /// </summary>
    public struct BayRef : IEquatable<BayRef>
    {
        public string PropertyCode;
        public int DockIndex;

        public BayRef(string propertyCode, int dockIndex)
        {
            PropertyCode = propertyCode ?? string.Empty;
            DockIndex = dockIndex;
        }

        public bool IsSet => !string.IsNullOrEmpty(PropertyCode) && DockIndex >= 0;

        public bool Equals(BayRef other)
            => DockIndex == other.DockIndex &&
               string.Equals(PropertyCode ?? string.Empty, other.PropertyCode ?? string.Empty,
                             StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object obj) => obj is BayRef other && Equals(other);

        public override int GetHashCode()
            => ((PropertyCode ?? string.Empty).ToLowerInvariant().GetHashCode() * 397) ^ DockIndex;

        public override string ToString()
            => IsSet ? PropertyCode + "/" + DockIndex : "<unset>";
    }

    /// <summary>
    /// One assignment: shuttle a vehicle between two bays. Nothing here names an item - a
    /// driver only drives, and handlers do the loading at both ends.
    /// </summary>
    public sealed class DriverRun
    {
        public BayRef Source;
        public BayRef Destination;

        /// <summary>Cargo units aboard before the driver sets off.</summary>
        public int DepartThreshold = 20;

        /// <summary>Cargo units at or below which the driver heads home. Normally zero.</summary>
        public int ReturnThreshold;

        public bool Enabled;

        public bool IsComplete => Source.IsSet && Destination.IsSet && !Source.Equals(Destination);

        public DriverRun Clone() => new DriverRun
        {
            Source = Source,
            Destination = Destination,
            DepartThreshold = DepartThreshold,
            ReturnThreshold = ReturnThreshold,
            Enabled = Enabled,
        };
    }

    /// <summary>
    /// A hired driver. The employee itself is a stock game employee - this is only the extra
    /// state the base game has nowhere to keep.
    /// </summary>
    public sealed class DriverRecord
    {
        /// <summary>NPC GUID of the underlying employee, as written by the game's own save.</summary>
        public string EmployeeGuid = string.Empty;

        public string PropertyCode = string.Empty;
        public string DisplayName = string.Empty;

        /// <summary>
        /// The wage this employee had before being put on driver duty, so demoting them puts
        /// the books back exactly as they were rather than leaving a driver's rate behind.
        /// </summary>
        public float OriginalDailyWage;

        /// <summary>
        /// The vehicle this driver is assigned, by the game's own vehicle GUID (which its
        /// save persists, like employee GUIDs). Empty means none: the driver says so and
        /// waits. An earlier design had no vehicle field at all - the source bay chose the
        /// van - but a van you parked in a bay for your own reasons kept getting drafted.
        /// </summary>
        public string VehicleGuid = string.Empty;

        public List<DriverRun> Runs = new List<DriverRun>();
        public int ActiveRun;

        /// <summary>
        /// A one-shot "drive the van to this bay" request - the player taxi. Deliberately not
        /// serialized: a taxi interrupted by a reload simply never happened, and the ordinary
        /// recovery rows take the van home.
        /// </summary>
        public BayRef TaxiTarget;

        /// <summary>The bay the van stood in when the taxi was requested.</summary>
        public BayRef TaxiFrom;

        /// <summary>Bring the player along (teleported on arrival) rather than just the van.</summary>
        public bool TaxiRideAlong;

        public void ClearTaxi()
        {
            TaxiTarget = default;
            TaxiFrom = default;
            TaxiRideAlong = false;
        }

        public DriverRun CurrentRun()
        {
            if (Runs == null || Runs.Count == 0) return null;
            if (ActiveRun < 0 || ActiveRun >= Runs.Count) return null;
            return Runs[ActiveRun];
        }

        /// <summary>
        /// Advance to the next enabled, fully specified run. Returns false when the driver has
        /// nothing to do at all, which is the caller's cue to idle rather than spin.
        /// </summary>
        public bool AdvanceRun()
        {
            if (Runs == null || Runs.Count == 0) return false;
            for (int step = 1; step <= Runs.Count; step++)
            {
                int candidate = (ActiveRun + step) % Runs.Count;
                DriverRun run = Runs[candidate];
                if (run != null && run.Enabled && run.IsComplete)
                {
                    ActiveRun = candidate;
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>The whole mod-side payload for one save.</summary>
    public sealed class DriverRoster
    {
        public const int CurrentVersion = 2;

        public List<DriverRecord> Drivers = new List<DriverRecord>();

        /// <summary>Drivers carried over from a v1 file, whose runs could not be migrated.</summary>
        public int MigratedFromV1;

        /// <summary>How many introductory-quest steps this save has completed (never regresses).</summary>
        public int IntroStep;

        /// <summary>The introductory quest has been finished (or was finished before) on this save.</summary>
        public bool IntroDone;

        public DriverRecord Find(string employeeGuid)
        {
            if (string.IsNullOrEmpty(employeeGuid) || Drivers == null) return null;
            for (int i = 0; i < Drivers.Count; i++)
            {
                DriverRecord d = Drivers[i];
                if (d != null && string.Equals(d.EmployeeGuid, employeeGuid, StringComparison.OrdinalIgnoreCase))
                    return d;
            }
            return null;
        }

        public bool Remove(string employeeGuid)
        {
            DriverRecord existing = Find(employeeGuid);
            return existing != null && Drivers.Remove(existing);
        }

        // ------------------------------------------------------------------ json

        public string ToJson()
        {
            var sb = new StringBuilder();
            sb.Append("{\"version\":").Append(CurrentVersion)
              .Append(",\"introStep\":").Append(IntroStep.ToString(CultureInfo.InvariantCulture))
              .Append(",\"introDone\":").Append(IntroDone ? "true" : "false")
              .Append(",\"drivers\":[");
            bool first = true;
            foreach (DriverRecord d in Drivers)
            {
                if (d == null) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"guid\":\"").Append(MiniJson.Escape(d.EmployeeGuid)).Append('"')
                  .Append(",\"property\":\"").Append(MiniJson.Escape(d.PropertyCode)).Append('"')
                  .Append(",\"name\":\"").Append(MiniJson.Escape(d.DisplayName)).Append('"')
                  .Append(",\"vehicle\":\"").Append(MiniJson.Escape(d.VehicleGuid)).Append('"')
                  .Append(",\"activeRun\":").Append(d.ActiveRun.ToString(CultureInfo.InvariantCulture))
                  .Append(",\"originalWage\":").Append(d.OriginalDailyWage.ToString("R", CultureInfo.InvariantCulture))
                  .Append(",\"runs\":[");
                bool firstRun = true;
                foreach (DriverRun run in d.Runs)
                {
                    if (run == null) continue;
                    if (!firstRun) sb.Append(',');
                    firstRun = false;
                    sb.Append("{\"srcProperty\":\"").Append(MiniJson.Escape(run.Source.PropertyCode)).Append('"')
                      .Append(",\"srcDock\":").Append(run.Source.DockIndex.ToString(CultureInfo.InvariantCulture))
                      .Append(",\"dstProperty\":\"").Append(MiniJson.Escape(run.Destination.PropertyCode)).Append('"')
                      .Append(",\"dstDock\":").Append(run.Destination.DockIndex.ToString(CultureInfo.InvariantCulture))
                      .Append(",\"departThreshold\":").Append(run.DepartThreshold.ToString(CultureInfo.InvariantCulture))
                      .Append(",\"returnThreshold\":").Append(run.ReturnThreshold.ToString(CultureInfo.InvariantCulture))
                      .Append(",\"enabled\":").Append(run.Enabled ? "true" : "false")
                      .Append('}');
                }
                sb.Append("]}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        public static DriverRoster FromJson(string json)
        {
            var roster = new DriverRoster();
            Dictionary<string, object> root = MiniJson.ParseObject(json);
            if (root == null) return roster;

            int version = AsInt(Value(root, "version"), 1);
            roster.IntroStep = AsInt(Value(root, "introStep"), 0);
            roster.IntroDone = MiniJson.GetBool(root, "introDone");
            List<object> drivers = MiniJson.GetArray(root, "drivers");
            if (drivers == null) return roster;

            foreach (object entry in drivers)
            {
                if (!(entry is Dictionary<string, object> d)) continue;

                var record = new DriverRecord
                {
                    EmployeeGuid = MiniJson.GetString(d, "guid") ?? string.Empty,
                    PropertyCode = MiniJson.GetString(d, "property") ?? string.Empty,
                    DisplayName = MiniJson.GetString(d, "name") ?? string.Empty,
                    VehicleGuid = MiniJson.GetString(d, "vehicle") ?? string.Empty,
                    OriginalDailyWage = AsFloat(Value(d, "originalWage"), 0f),
                    ActiveRun = AsInt(Value(d, "activeRun"), 0),
                };

                List<object> runs = MiniJson.GetArray(d, "runs");
                if (runs != null)
                {
                    foreach (object runEntry in runs)
                    {
                        if (!(runEntry is Dictionary<string, object> r)) continue;
                        record.Runs.Add(new DriverRun
                        {
                            Source = new BayRef(MiniJson.GetString(r, "srcProperty"),
                                                AsInt(Value(r, "srcDock"), -1)),
                            Destination = new BayRef(MiniJson.GetString(r, "dstProperty"),
                                                     AsInt(Value(r, "dstDock"), -1)),
                            DepartThreshold = AsInt(Value(r, "departThreshold"), 20),
                            ReturnThreshold = AsInt(Value(r, "returnThreshold"), 0),
                            Enabled = MiniJson.GetBool(r, "enabled"),
                        });
                    }
                }
                else if (version < CurrentVersion)
                {
                    // A v1 file addressed endpoints by arbitrary transit-entity GUID, which has
                    // no meaning now that a run is bay-to-bay. The hire itself is worth keeping
                    // - the player paid for it and the wage swap has to be reversible - so the
                    // driver survives and only the routes are dropped.
                    roster.MigratedFromV1++;
                }

                if (!string.IsNullOrEmpty(record.EmployeeGuid)) roster.Drivers.Add(record);
            }

            return roster;
        }

        private static object Value(Dictionary<string, object> obj, string key)
            => obj != null && obj.TryGetValue(key, out object v) ? v : null;

        private static float AsFloat(object value, float fallback)
        {
            switch (value)
            {
                case null: return fallback;
                case double d: return (float)d;
                case float f: return f;
                case int i: return i;
                case long l: return l;
                case string s:
                    return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
                        ? parsed : fallback;
                default: return fallback;
            }
        }

        private static int AsInt(object value, int fallback)
        {
            switch (value)
            {
                case null: return fallback;
                case int i: return i;
                case long l: return (int)l;
                case double d: return (int)Math.Round(d);
                case float f: return (int)Math.Round(f);
                case string s:
                    return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                        ? parsed : fallback;
                default: return fallback;
            }
        }
    }
}
