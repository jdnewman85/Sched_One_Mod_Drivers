using System;
using System.Collections.Generic;
using Il2CppScheduleOne.Delivery;
using Il2CppProperty = Il2CppScheduleOne.Property.Property;

namespace Drivers
{
    /// <summary>One loading bay, resolved: what it is, where it is, and what to call it.</summary>
    internal sealed class BayEntry
    {
        public BayRef Ref;
        public string Label;
        public LoadingDock Dock;
        public Il2CppProperty Property;
    }

    /// <summary>
    /// Resolves <see cref="BayRef"/> to live loading docks and back.
    ///
    /// Bays are addressed by (property code, dock index) because that is how the game itself
    /// persists a delivery destination. A dock's runtime <c>GUID</c> is never written to any
    /// save, so it cannot survive a reload; the pair always can.
    /// </summary>
    internal static class BayIndex
    {
        private static List<BayEntry> _bays;
        private static float _builtAt = float.NegativeInfinity;
        private const float TtlSeconds = 30f;

        internal static void ResetSceneState()
        {
            _bays = null;
            _builtAt = float.NegativeInfinity;
        }

        /// <summary>Every bay on a property the player owns, in stable order.</summary>
        internal static List<BayEntry> All()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (_bays != null && now - _builtAt <= TtlSeconds) return _bays;

            _builtAt = now;
            var bays = new List<BayEntry>();

            try
            {
                var properties = UnityEngine.Object.FindObjectsOfType<Il2CppProperty>();
                if (properties != null)
                {
                    // Sorted so the numbering the player sees does not shuffle between calls;
                    // FindObjectsOfType makes no ordering promise.
                    var owned = new List<Il2CppProperty>();
                    for (int i = 0; i < properties.Length; i++)
                    {
                        Il2CppProperty p = properties[i];
                        if (p == null) continue;
                        try
                        {
                            if (!p.IsOwned || p.LoadingDocks == null || p.LoadingDocks.Length == 0) continue;
                        }
                        catch { continue; }
                        owned.Add(p);
                    }
                    owned.Sort((a, b) => string.CompareOrdinal(Code(a), Code(b)));

                    foreach (Il2CppProperty p in owned)
                    {
                        var docks = p.LoadingDocks;
                        for (int d = 0; d < docks.Length; d++)
                        {
                            LoadingDock dock = docks[d];
                            if (dock == null) continue;
                            bays.Add(new BayEntry
                            {
                                Ref = new BayRef(Code(p), d),
                                Label = Name(p) + " - bay " + (d + 1),
                                Dock = dock,
                                Property = p,
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Could not index loading bays: " + ex.Message);
            }

            _bays = bays;
            DriversMod.Verbose("Indexed " + bays.Count + " loading bay(s).");
            return _bays;
        }

        internal static BayEntry Find(BayRef reference)
        {
            if (!reference.IsSet) return null;
            foreach (BayEntry bay in All())
            {
                if (bay.Ref.Equals(reference)) return bay;
            }
            return null;
        }

        internal static LoadingDock Resolve(BayRef reference)
        {
            BayEntry entry = Find(reference);
            return entry != null ? entry.Dock : null;
        }

        internal static string Label(BayRef reference)
        {
            BayEntry entry = Find(reference);
            return entry != null ? entry.Label : reference.ToString() + " (missing)";
        }

        /// <summary>The bay a dock corresponds to, or an unset ref if it is not on an owned property.</summary>
        internal static BayRef KeyFor(LoadingDock dock)
        {
            if (dock == null) return default;
            foreach (BayEntry bay in All())
            {
                if (ReferenceEquals(bay.Dock, dock) || bay.Dock == dock) return bay.Ref;
            }
            return default;
        }

        private static string Code(Il2CppProperty p)
        {
            try { return p.PropertyCode ?? string.Empty; }
            catch { return string.Empty; }
        }

        private static string Name(Il2CppProperty p)
        {
            try { return p.PropertyName ?? Code(p); }
            catch { return Code(p); }
        }
    }
}
