using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Il2CppScheduleOne.UI.Phone.Delivery;
using Il2CppTMPro;

namespace Drivers
{
    /// <summary>
    /// Driver statuses inside the phone's deliveries app.
    ///
    /// The app's "active orders" tab lists DeliveryStatusDisplay cards in a container; this
    /// adds one card per hired driver after them - name, run, and what they are doing right
    /// now - cloned from the app's own card prefab so the styling is native. Rebuilt when
    /// the app opens and once per in-game minute while it stays open. A genuinely separate
    /// tab would mean re-wiring the phone's UITab/UIPanel state machine; a section in the
    /// orders tab gives the same information without fighting it.
    /// </summary>
    internal static class DeliveryAppDrivers
    {
        private static readonly List<GameObject> Cards = new List<GameObject>();

        internal static void ResetSceneState()
        {
            Cards.Clear();
        }

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            int applied = 0;
            applied += Patch(harmony, "SetOpen", nameof(Post_SetOpen));
            applied += Patch(harmony, "OnMinPass", nameof(Post_OnMinPass));

            if (applied == 0)
                DriversMod.Warn("Deliveries app hooks unavailable - no driver status cards.");
            else
                DriversMod.Log("Deliveries app shows driver statuses.");
        }

        private static int Patch(HarmonyLib.Harmony harmony, string method, string postfix)
        {
            try
            {
                MethodInfo original = AccessTools.Method(typeof(DeliveryApp), method);
                if (original == null) return 0;
                MethodInfo post = typeof(DeliveryAppDrivers).GetMethod(
                    postfix, BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(original, postfix: new HarmonyMethod(post));
                return 1;
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Hooking DeliveryApp." + method + " failed: " + ex.Message);
                return 0;
            }
        }

        private static void Post_SetOpen(DeliveryApp __instance, bool open)
        {
            if (open) Refresh(__instance);
        }

        private static void Post_OnMinPass(DeliveryApp __instance)
        {
            try
            {
                var container = __instance != null ? __instance.StatusDisplayContainer : null;
                if (container == null || !container.gameObject.activeInHierarchy) return;
                Refresh(__instance);
            }
            catch
            {
                // cosmetic only
            }
        }

        // ------------------------------------------------------------------ cards

        internal static void Refresh(DeliveryApp app)
        {
            try
            {
                foreach (GameObject card in Cards)
                {
                    if (card != null) UnityEngine.Object.Destroy(card);
                }
                Cards.Clear();

                var container = app != null ? app.StatusDisplayContainer : null;
                var prefab = app != null ? app.StatusDisplayPrefab : null;
                if (container == null || prefab == null) return;

                GameObject labelTemplate = FindLabelTemplate(app);

                List<DriverRecord> drivers = Roster.Current.Drivers;
                for (int i = 0; i < drivers.Count; i++)
                {
                    DriverRecord record = drivers[i];
                    if (record == null) continue;
                    GameObject card = BuildCard(prefab.gameObject, container, labelTemplate, record);
                    if (card != null) Cards.Add(card);
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Refreshing driver status cards failed: " + ex.Message);
            }
        }

        internal static int CardCount => Cards.Count;

        /// <summary>
        /// A ready-styled text object to clone: the app's own "no deliveries" indicator
        /// carries one (probed: the status card prefab itself is an empty shell whose
        /// content the game builds at runtime, so it offers nothing to write on).
        /// </summary>
        private static GameObject FindLabelTemplate(DeliveryApp app)
        {
            try
            {
                GameObject indicator = app.NoDeliveriesIndicator;
                if (indicator == null) return null;

                var tmp = indicator.GetComponentInChildren<TextMeshProUGUI>(true);
                if (tmp != null) return tmp.gameObject;
                var text = indicator.GetComponentInChildren<UnityEngine.UI.Text>(true);
                if (text != null) return text.gameObject;
                return null;
            }
            catch
            {
                return null;
            }
        }

        private static GameObject BuildCard(GameObject prefab, RectTransform container,
                                            GameObject labelTemplate, DriverRecord record)
        {
            try
            {
                GameObject card = UnityEngine.Object.Instantiate(prefab, container);
                card.name = "Drivers_Status_" + record.DisplayName;
                card.SetActive(true);

                // The stock card component drives itself from a DeliveryInstance it does not
                // have; killed immediately so it cannot overwrite the fields below.
                var display = card.GetComponent<DeliveryStatusDisplay>();
                if (display != null) UnityEngine.Object.DestroyImmediate(display);

                // The card's own labelled fields (probed: legacy UI.Text nodes named
                // StoreName / StoreDescription / Destination / LoadingDock / Text) map onto
                // driver info directly, which keeps the card pixel-identical to a real
                // delivery's. Only the ordered-items grid has no analogue.
                // Field sizes drive the layout: the description line is the only slot with
                // room for a sentence, so the full status lives there; the small stock
                // status slot ("Arrived"-sized) gets a phase word; the destination slot
                // carries the whole route in compact form.
                DriverRun run = record.CurrentRun();
                bool present = Roster.ResolveEmployee(record.EmployeeGuid) != null;

                // While a leg is underway the reason already counts down the same journey,
                // so the ETA replaces it instead of doubling it.
                string detail = DriveEngine.ReasonFor(record.EmployeeGuid);
                if (!present) detail = "not on the property";
                else if (string.IsNullOrEmpty(detail)) detail = "no trip yet";
                string eta = DriveEngine.EtaText(record.EmployeeGuid);
                if (eta.Length > 0) detail = eta;

                int cargo = DriveEngine.CargoFor(record);
                SetField(card, "StoreName", "DRIVER - " + record.DisplayName);
                SetField(card, "StoreDescription", detail);
                SetField(card, "Destination", run != null && run.IsComplete
                    ? CompactBay(run.Source) + " -> " + CompactBay(run.Destination)
                    : "no route set");
                SetField(card, "LoadingDock", cargo < 0 ? "no van" : "Cargo: " + cargo);
                SetField(card, "Text", present
                    ? DriveEngine.PhaseWord(record.EmployeeGuid) : "Away");

                FillInventory(card, record);

                return card;
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Building a driver status card failed: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// The card's ordered-items grid, repurposed as the van's inventory: one row per
        /// distinct item aboard, cloned from the grid's own (inactive) template row.
        /// </summary>
        private static void FillInventory(GameObject card, DriverRecord record)
        {
            try
            {
                Transform items = FindChild(card.transform, "Items");
                if (items == null) return;

                Transform template = null;
                for (int i = 0; i < items.childCount; i++)
                {
                    if (items.GetChild(i).name.StartsWith("ItemEntry", StringComparison.Ordinal))
                    {
                        template = items.GetChild(i);
                        break;
                    }
                }

                var contents = DriveEngine.VanContents(record);
                if (template == null || contents.Count == 0)
                {
                    items.gameObject.SetActive(false);
                    return;
                }

                items.gameObject.SetActive(true);
                template.gameObject.SetActive(false);

                const int MaxRows = 4;
                for (int i = 0; i < contents.Count && i < MaxRows; i++)
                {
                    GameObject row = UnityEngine.Object.Instantiate(template.gameObject, items);
                    row.name = "Drivers_Item_" + i;
                    row.SetActive(true);

                    // No item icon to show — the template's sprite would render as a blank.
                    Transform icon = FindChild(row.transform, "Icon");
                    if (icon != null) icon.gameObject.SetActive(false);

                    bool truncated = contents.Count > MaxRows && i == MaxRows - 1;
                    SetField(row, "Quantity", truncated ? "" : contents[i].Value + "x");
                    SetField(row, "Item", truncated
                        ? "+" + (contents.Count - MaxRows + 1) + " more kinds"
                        : contents[i].Key);
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Filling the van inventory failed: " + ex.Message);
            }
        }

        /// <summary>"Barn - bay 2" as "Barn 2" — the route has to fit one small field.</summary>
        private static string CompactBay(BayRef bay)
            => BayIndex.Label(bay).Replace(" - bay ", " ");

        private static void SetField(GameObject card, string name, string value)
        {
            try
            {
                // Match by name among the actual text components - a container can share a
                // field's name and shadow it from a plain transform search.
                var texts = card.GetComponentsInChildren<UnityEngine.UI.Text>(true);
                for (int i = 0; i < texts.Length; i++)
                {
                    if (texts[i] != null && texts[i].gameObject.name == name)
                    {
                        texts[i].text = value;
                        return;
                    }
                }
            }
            catch
            {
                // cosmetic only
            }
        }

        private static Transform FindChild(Transform root, string name)
        {
            if (root == null) return null;
            if (root.name == name) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChild(root.GetChild(i), name);
                if (found != null) return found;
            }
            return null;
        }
    }
}
