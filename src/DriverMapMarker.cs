using System;
using System.Collections.Generic;
using UnityEngine;
using Il2CppScheduleOne.Map;

namespace Drivers
{
    /// <summary>
    /// A map marker per driver while their van is en route.
    ///
    /// The game's phone map is fed by <see cref="POI"/> components sitting on world
    /// objects; the map projects each one's world position into map space every frame
    /// when <c>AutoUpdatePosition</c> is on. So a driver marker is just an empty world
    /// object carrying a stock POI, borrowing the UI prefab from whichever POI already
    /// exists in the scene, and moved by the engine: on the van during a visible drive,
    /// interpolated along the leg while the van travels off-screen - the marker crosses
    /// the map either way.
    ///
    /// Markers are pooled per driver and deactivated rather than destroyed between legs;
    /// the POI unregisters itself from the map in OnDisable.
    /// </summary>
    internal static class DriverMapMarker
    {
        private static readonly Dictionary<string, GameObject> Markers =
            new Dictionary<string, GameObject>(StringComparer.OrdinalIgnoreCase);

        private static GameObject _uiPrefab;
        private static bool _prefabSearched;

        internal static void ResetSceneState()
        {
            // Scene teardown destroys the marker objects themselves.
            Markers.Clear();
            _uiPrefab = null;
            _prefabSearched = false;
        }

        /// <summary>Show (or move) the marker for this driver.</summary>
        internal static void Show(DriverRecord record, Vector3 worldPosition)
        {
            if (!Prefs.MapMarkers.Value || record == null) return;

            try
            {
                if (!Markers.TryGetValue(record.EmployeeGuid, out GameObject marker) ||
                    marker == null)
                {
                    marker = Build(record);
                    if (marker == null) return;
                    Markers[record.EmployeeGuid] = marker;
                }

                marker.transform.position = worldPosition;
                if (!marker.activeSelf) marker.SetActive(true);
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Map marker update failed: " + ex.Message);
            }
        }

        /// <summary>Hide this driver's marker (leg over, or trip died).</summary>
        internal static void Hide(string employeeGuid)
        {
            if (string.IsNullOrEmpty(employeeGuid)) return;
            try
            {
                if (Markers.TryGetValue(employeeGuid, out GameObject marker) &&
                    marker != null && marker.activeSelf)
                    marker.SetActive(false);
            }
            catch
            {
                // a dead scene already took it
            }
        }

        private static GameObject Build(DriverRecord record)
        {
            GameObject uiPrefab = FindUiPrefab();
            if (uiPrefab == null) return null;

            // Built inactive so the POI's OnEnable - which registers it with the map -
            // only runs once the prefab and label are in place.
            var marker = new GameObject("Drivers_MapMarker_" + record.EmployeeGuid);
            marker.SetActive(false);

            POI poi = marker.AddComponent<POI>();
            poi.UIPrefab = uiPrefab;
            poi.AutoUpdatePosition = true;
            poi.DefaultMainText = record.DisplayName + " (driving)";
            try { poi.SetMainText(record.DisplayName + " (driving)"); } catch { }

            return marker;
        }

        /// <summary>
        /// Any live POI's UI prefab will do - the marker inherits the map's native look.
        /// Plain POIs (properties, businesses) are preferred over NPC ones, whose prefab
        /// expects a mugshot to be filled in.
        /// </summary>
        private static GameObject FindUiPrefab()
        {
            if (_uiPrefab != null) return _uiPrefab;
            if (_prefabSearched) return null;
            _prefabSearched = true;

            try
            {
                var pois = UnityEngine.Object.FindObjectsOfType<POI>();
                if (pois == null) return null;

                GameObject fallback = null;
                for (int i = 0; i < pois.Length; i++)
                {
                    POI poi = pois[i];
                    if (poi == null || poi.UIPrefab == null) continue;

                    bool plain = false;
                    try { plain = poi.TryCast<NPCPoI>() == null; } catch { }
                    if (plain)
                    {
                        _uiPrefab = poi.UIPrefab;
                        return _uiPrefab;
                    }
                    if (fallback == null) fallback = poi.UIPrefab;
                }

                _uiPrefab = fallback;
                if (_uiPrefab == null)
                    DriversMod.Verbose("No POI prefab found - driver map markers unavailable.");
                return _uiPrefab;
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("POI prefab search failed: " + ex.Message);
                return null;
            }
        }
    }
}
