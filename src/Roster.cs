using System;
using System.Collections.Generic;
using System.IO;
using MelonLoader.Utils;
using Il2CppScheduleOne.Employees;
using Il2CppScheduleOne.Persistence;
using Il2CppProperty = Il2CppScheduleOne.Property.Property;

namespace Drivers
{
    /// <summary>
    /// Owns the mod's side of the save: which employees are drivers and what runs they have.
    ///
    /// The file lives under <c>UserData/Drivers/</c> rather than inside the game's own save
    /// folder on purpose - <c>Property.DeleteUnapprovedFiles</c> prunes anything it does not
    /// recognise from there, which would quietly eat the roster.
    /// </summary>
    internal static class Roster
    {
        internal static DriverRoster Current { get; private set; } = new DriverRoster();

        private static string _loadedKey;
        private static bool _dirty;

        private static readonly Dictionary<string, Employee> EmployeeCache =
            new Dictionary<string, Employee>(StringComparer.OrdinalIgnoreCase);
        private static float _employeesIndexedAt = float.NegativeInfinity;
        private const float EmployeeIndexTtlSeconds = 15f;

        internal static void ResetSceneState()
        {
            EmployeeCache.Clear();
            _employeesIndexedAt = float.NegativeInfinity;
        }

        internal static void MarkDirty() => _dirty = true;

        // ------------------------------------------------------------------ persistence

        private static string StoreDirectory
            => Path.Combine(MelonEnvironment.UserDataDirectory, "Drivers");

        /// <summary>
        /// A stable per-save key. Falls back to a shared file when the save path cannot be
        /// read, which is worse than nothing only if someone runs several saves at once.
        /// </summary>
        private static string SaveKey()
        {
            try
            {
                LoadManager manager = UnityEngine.Object.FindObjectOfType<LoadManager>();
                string folder = manager != null ? manager.LoadedGameFolderPath : null;
                if (!string.IsNullOrEmpty(folder))
                {
                    string name = new DirectoryInfo(folder.TrimEnd('\\', '/')).Name;
                    if (!string.IsNullOrEmpty(name)) return Sanitize(name);
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not read the save folder: " + ex.Message);
            }
            return "default";
        }

        private static string Sanitize(string name)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var chars = name.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (Array.IndexOf(invalid, chars[i]) >= 0) chars[i] = '_';
            }
            return new string(chars);
        }

        internal static void Load()
        {
            _loadedKey = SaveKey();
            string path = Path.Combine(StoreDirectory, _loadedKey + ".json");
            _dirty = false;

            try
            {
                if (!File.Exists(path))
                {
                    Current = new DriverRoster();
                    DriversMod.Verbose("No driver roster for save '" + _loadedKey + "' yet.");
                    return;
                }

                string text = File.ReadAllText(path);
                Current = DriverRoster.FromJson(text);

                // A file whose content clearly held drivers but yielded none is set
                // aside, not overwritten: the mod saves over this path on quit, and a
                // truncated or mangled file would otherwise be silently replaced by an
                // empty roster with no trace to recover from. "Clearly held drivers" is
                // judged by the raw text, not the parse result - MiniJson is lenient
                // enough to return a partial object for truncated JSON.
                if (Current.Drivers.Count == 0 && text != null &&
                    text.IndexOf("\"guid\"", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Quarantine(path, "held driver entries that could not be read");
                    return;
                }

                DriversMod.Log("Loaded " + Current.Drivers.Count + " driver(s) for save '" + _loadedKey + "'.");
            }
            catch (Exception ex)
            {
                // A broken roster must never stop the save from loading - but the file
                // is preserved: this catch is also reached by transient read failures,
                // and the quit-time save would otherwise overwrite the only good copy.
                Current = new DriverRoster();
                DriversMod.Warn("Could not read the driver roster (" + ex.Message + "). Starting empty.");
                Quarantine(path, "could not be read");
            }
        }

        /// <summary>Keep a copy of a roster file the loader could not use.</summary>
        private static void Quarantine(string path, string why)
        {
            try
            {
                if (!File.Exists(path)) return;
                string quarantine = path + ".unreadable";
                File.Copy(path, quarantine, true);
                DriversMod.Warn("The driver roster at " + path + " " + why + ". A copy " +
                                "was kept at " + quarantine + "; starting empty.");
            }
            catch
            {
                DriversMod.Warn("The driver roster " + why + " and no backup copy could " +
                                "be written. Starting empty.");
            }
        }

        internal static void Save(bool force = false)
        {
            if (!force && !_dirty) return;
            if (string.IsNullOrEmpty(_loadedKey)) _loadedKey = SaveKey();

            try
            {
                Directory.CreateDirectory(StoreDirectory);
                string path = Path.Combine(StoreDirectory, _loadedKey + ".json");

                // Write beside the target and swap, so a crash mid-write cannot leave a
                // half-written roster where a good one used to be.
                string temp = path + ".tmp";
                File.WriteAllText(temp, Current.ToJson());
                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);

                _dirty = false;
                DriversMod.Verbose("Saved " + Current.Drivers.Count + " driver(s) to " + path);
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Could not save the driver roster: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ employees

        /// <summary>
        /// Find the live employee behind a record, or null if they are gone. Pass
        /// <paramref name="forceRefresh"/> when the employee may have spawned within the last
        /// few seconds - a fixer hire, for instance - as the index is otherwise trusted for
        /// its TTL and would miss them.
        /// </summary>
        internal static Employee ResolveEmployee(string guid, bool forceRefresh = false)
        {
            if (string.IsNullOrEmpty(guid)) return null;

            if (!forceRefresh &&
                EmployeeCache.TryGetValue(guid, out Employee cached) && Alive(cached)) return cached;

            if (forceRefresh ||
                UnityEngine.Time.realtimeSinceStartup - _employeesIndexedAt > EmployeeIndexTtlSeconds)
                IndexEmployees();

            return EmployeeCache.TryGetValue(guid, out Employee found) && Alive(found) ? found : null;
        }

        private static bool Alive(Employee employee)
        {
            try
            {
                return employee != null && employee.Pointer != IntPtr.Zero && !employee.Fired;
            }
            catch
            {
                return false;
            }
        }

        private static void IndexEmployees()
        {
            EmployeeCache.Clear();
            _employeesIndexedAt = UnityEngine.Time.realtimeSinceStartup;

            try
            {
                var found = UnityEngine.Object.FindObjectsOfType<Employee>();
                if (found == null) return;
                for (int i = 0; i < found.Length; i++)
                {
                    Employee e = found[i];
                    if (e == null) continue;
                    string guid = e.GUID.ToString();
                    if (!string.IsNullOrEmpty(guid)) EmployeeCache[guid] = e;
                }
                DriversMod.Verbose("Indexed " + EmployeeCache.Count + " employees.");
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Indexing employees failed: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ roster edits

        /// <summary>
        /// Flag a just-hired employee as a driver. The underlying employee stays a stock game
        /// employee - that is what keeps wages, beds, firing, dialogue and the game's own
        /// save working untouched; injecting a networked NPC subclass into IL2CPP would give
        /// all of it up. The fixer's dialogue already charged the signing fee.
        /// </summary>
        internal static DriverRecord Promote(Employee employee, out string problem)
        {
            problem = null;
            if (employee == null)
            {
                problem = "No employee to promote.";
                return null;
            }

            string guid = employee.GUID.ToString();
            DriverRecord existing = Current.Find(guid);
            if (existing != null) return existing;

            float previousWage = SafeWage(employee);

            var record = new DriverRecord
            {
                EmployeeGuid = guid,
                DisplayName = SafeName(employee),
                PropertyCode = SafePropertyCode(employee),
                OriginalDailyWage = previousWage,
            };

            SetWage(employee, Prefs.DriverDailyWage.Value);

            Current.Drivers.Add(record);
            MarkDirty();
            Save();

            DriversMod.Log(record.DisplayName + " is now a driver (wage $" +
                           Prefs.DriverDailyWage.Value.ToString("0") + "/day).");
            return record;
        }

        internal static bool Demote(string guid)
        {
            DriverRecord record = Current.Find(guid);
            if (record == null) return false;

            // Put their old rate back. A driver's wage outliving driver duty would be a slow
            // leak the player has no way to see, let alone undo.
            Employee employee = ResolveEmployee(guid);
            if (employee != null && record.OriginalDailyWage > 0f) SetWage(employee, record.OriginalDailyWage);

            // Tear the trip down while the record still exists: once it is removed the
            // engine never ticks this guid again, so a mid-trip fire would leave the van
            // hidden forever and its claim held by a ghost.
            DriveEngine.AbortTrip(record, employee);

            Current.Remove(guid);
            MarkDirty();
            Save();
            return true;
        }

        private static float SafeWage(Employee employee)
        {
            try { return employee.DailyWage; }
            catch { return 0f; }
        }

        private static void SetWage(Employee employee, float wage)
        {
            try { employee.DailyWage = wage; }
            catch (Exception ex) { DriversMod.Verbose("Could not set the wage: " + ex.Message); }
        }

        private static string SafeName(Employee employee)
        {
            try { return employee.FullName ?? "Driver"; }
            catch { return "Driver"; }
        }

        internal static string SafePropertyCode(Employee employee)
        {
            try
            {
                Il2CppProperty property = employee.AssignedProperty;
                return property != null ? property.PropertyCode ?? string.Empty : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>
        /// The property a driver works from - live if the employee is resolvable (transfers
        /// happen), the recorded one otherwise. A run's source bay must be on this property;
        /// the destination may be anywhere else.
        /// </summary>
        internal static string AssignedPropertyCode(DriverRecord record)
        {
            if (record == null) return string.Empty;

            Employee employee = ResolveEmployee(record.EmployeeGuid);
            if (employee != null)
            {
                string live = SafePropertyCode(employee);
                if (!string.IsNullOrEmpty(live))
                {
                    if (!string.Equals(live, record.PropertyCode, StringComparison.OrdinalIgnoreCase))
                    {
                        record.PropertyCode = live;
                        MarkDirty();
                    }
                    return live;
                }
            }
            return record.PropertyCode ?? string.Empty;
        }
    }
}
