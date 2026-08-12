using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using Il2CppScheduleOne.Employees;
using Il2CppScheduleOne.Management;
using Il2CppScheduleOne.UI.Management;
using Il2CppTMPro;

namespace Drivers
{
    /// <summary>
    /// The driver's own clipboard menu.
    ///
    /// A driver is a Packager underneath, so the management clipboard opens the stock
    /// Packager panel for them - stations and handler routes, none of which a driver uses.
    /// When every selected employee is a roster driver, this hides those rows and adds four
    /// of its own: the run's source bay (restricted to the driver's assigned property), the
    /// destination property, its bay, and the departure threshold. Clicking a row drops down
    /// a list of the eligible values to pick from - built from clones of the row's own
    /// button, so fonts and styling stay native, and deliberately not the world-space
    /// TransitEntitySelector, whose ObjectFilter delegate is an IL2CPP marshalling trap.
    ///
    /// The rows are clones of the panel's own bed row. Nothing is patched on the panel
    /// prefab itself: every change is made to the instance the game just created, and the
    /// next open starts from a fresh instance.
    /// </summary>
    internal static class DriverConfigPanel
    {
        private static DriverRecord _bound;
        private static TextMeshProUGUI _vehicleLabel;
        private static TextMeshProUGUI _sourceLabel;
        private static TextMeshProUGUI _destLocationLabel;
        private static TextMeshProUGUI _destBayLabel;
        private static TextMeshProUGUI _thresholdLabel;
        private static Slider _thresholdSlider;
        private static TextMeshProUGUI _thresholdValueLabel;

        /// <summary>Departure thresholds the dropdown offers.</summary>
        private static readonly int[] ThresholdSteps = { 1, 5, 10, 15, 20, 25, 30, 40, 50 };

        // The open dropdown, if any: its scrim, its panel, and what each entry does.
        private static GameObject _popupScrim;
        private static GameObject _popupRoot;
        private static TextMeshProUGUI _popupAnchor;
        private static readonly List<string> _popupLabels = new List<string>();
        private static readonly List<Action> _popupActions = new List<Action>();

        internal static void ResetSceneState()
        {
            _bound = null;
            _vehicleLabel = null;
            _sourceLabel = null;
            _destLocationLabel = null;
            _destBayLabel = null;
            _thresholdLabel = null;
            _thresholdSlider = null;
            _thresholdValueLabel = null;
            _popupScrim = null;
            _popupRoot = null;
            _popupAnchor = null;
            _popupLabels.Clear();
            _popupActions.Clear();
        }

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            try
            {
                MethodInfo original = AccessTools.Method(typeof(PackagerConfigPanel), "BindInternal");
                MethodInfo postfix = typeof(DriverConfigPanel).GetMethod(
                    nameof(Post_BindInternal), BindingFlags.Static | BindingFlags.NonPublic);
                harmony.Patch(original, postfix: new HarmonyMethod(postfix));
                DriversMod.Log("Driver clipboard menu ready.");
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Driver clipboard menu unavailable: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ bind

        private static void Post_BindInternal(PackagerConfigPanel __instance,
            Il2CppSystem.Collections.Generic.List<EntityConfiguration> configs)
        {
            try
            {
                _bound = null;
                ClosePopup();

                if (__instance == null || configs == null || configs.Count == 0) return;

                // Only a pure driver selection gets the custom menu; a mixed or multi
                // selection keeps the stock panel so ordinary handlers stay configurable.
                DriverRecord record = null;
                for (int i = 0; i < configs.Count; i++)
                {
                    var packagerConfig = configs[i] != null
                        ? configs[i].TryCast<PackagerConfiguration>() : null;
                    Packager packager = packagerConfig != null ? packagerConfig.packager : null;
                    if (packager == null) return;

                    DriverRecord found = Roster.Current.Find(packager.GUID.ToString());
                    if (found == null) return;
                    record = found;
                }
                if (record == null || configs.Count != 1) return;

                Hide(__instance.StationsUI != null ? __instance.StationsUI.gameObject : null);
                Hide(__instance.RoutesUI != null ? __instance.RoutesUI.gameObject : null);

                GameObject template = __instance.BedUI != null ? __instance.BedUI.gameObject : null;
                if (template == null)
                {
                    DriversMod.Warn("Driver clipboard menu: no bed row to clone.");
                    return;
                }

                _bound = record;
                _vehicleLabel = BuildRow(template, "Vehicle",
                    "The van this driver drives. Click to choose from your vehicles.",
                    OnVehicleClicked);
                _sourceLabel = BuildRow(template, "Collect from",
                    "The loading bay on their property the van is loaded at. Click to change.",
                    OnSourceClicked);
                _destLocationLabel = BuildRow(template, "Deliver to",
                    "Which property the run delivers to. Click to change.",
                    OnDestLocationClicked);
                _destBayLabel = BuildRow(template, "Delivery bay",
                    "Which of its loading bays. Handlers there empty the van.",
                    OnDestBayClicked);
                _thresholdLabel = BuildRow(template, "Depart at",
                    "The driver sets off once the van holds this many units.",
                    OnThresholdClicked);

                // The panel has no layout group - rows sit at fixed anchored positions, so
                // the clones must be placed by hand or they all stack on the bed row's
                // spot. Two height-steps between rows keeps each always-visible description
                // clear of the row below; the hidden Stations/Routes rows freed the space.
                int bedIndex = template.transform.GetSiblingIndex();
                var bedRect = template.GetComponent<RectTransform>();
                float rowHeight = bedRect != null ? bedRect.rect.height : 0f;
                if (rowHeight < 1f && bedRect != null) rowHeight = bedRect.sizeDelta.y;
                if (rowHeight < 1f) rowHeight = 40f;
                float step = rowHeight + 10f;

                // Five rows now; 1.8 height-steps apart instead of 2 so the stack still
                // fits the panel, descriptions included.
                var rows = new[] { _vehicleLabel, _sourceLabel, _destLocationLabel,
                                   _destBayLabel, _thresholdLabel };
                for (int i = 0; i < rows.Length; i++)
                {
                    if (rows[i] == null) continue;
                    Transform row = RowRoot(rows[i]);
                    row.SetSiblingIndex(bedIndex + 1 + i);
                    Offset(row, bedRect, -(1f + 1.8f * i) * step);
                }

                // After placement, so the slider can take over the row's final position.
                _thresholdSlider = MakeThresholdSlider(_thresholdLabel);

                RefreshLabels();
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Driver clipboard menu failed to bind: " + ex.Message);
                _bound = null;
            }
        }

        private static void Hide(GameObject go)
        {
            if (go != null) go.SetActive(false);
        }

        /// <summary>
        /// Replace the threshold row with the game's own numeric control: the slider row
        /// (<see cref="NumberFieldUI"/>) every station panel uses for quantities. A cloned
        /// TMP input field was tried first and rejected by reality - it focuses but never
        /// receives keys (the game feeds uGUI pointer events, not keyboard text). The
        /// slider is mouse-only, so it works, and it is what the game trains players on.
        /// On any failure the button row remains and falls back to the dropdown.
        /// </summary>
        private static Slider MakeThresholdSlider(TextMeshProUGUI buttonRowLabel)
        {
            try
            {
                Transform buttonRow = RowRoot(buttonRowLabel);
                var buttonRect = buttonRow.GetComponent<RectTransform>();
                if (buttonRect == null) return null;

                // Any NumberFieldUI will do as a donor - prefab assets included.
                NumberFieldUI donor = null;
                var candidates = Resources.FindObjectsOfTypeAll<NumberFieldUI>();
                for (int i = 0; i < candidates.Length; i++)
                {
                    if (candidates[i] != null && candidates[i].Slider != null)
                    {
                        donor = candidates[i];
                        break;
                    }
                }
                if (donor == null)
                {
                    DriversMod.Verbose("No NumberFieldUI to clone - threshold keeps the dropdown.");
                    return null;
                }

                GameObject row = UnityEngine.Object.Instantiate(donor.gameObject, buttonRow.parent);
                row.name = "Drivers_DepartAtSlider";
                row.SetActive(true);

                var ui = row.GetComponent<NumberFieldUI>();
                Slider slider = ui != null ? ui.Slider : row.GetComponentInChildren<Slider>(true);
                if (slider == null)
                {
                    UnityEngine.Object.Destroy(row);
                    return null;
                }

                if (ui != null)
                {
                    if (ui.FieldLabel != null) ui.FieldLabel.text = "Depart at (units)";
                    if (ui.MinValueLabel != null) ui.MinValueLabel.text = "1";
                    if (ui.MaxValueLabel != null) ui.MaxValueLabel.text = "100";
                    _thresholdValueLabel = ui.ValueLabel;
                    // The component's own Bind/Refresh logic expects NumberField configs
                    // that do not exist here; the slider alone carries the behaviour.
                    UnityEngine.Object.Destroy(ui);
                }

                // The donor row arrives narrating its old life ("mixing station must
                // contain..."); same caret convention as the stock descriptions.
                SetText(row.transform, "Description",
                    "^The driver sets off once the van holds this many units.");

                slider.minValue = 1f;
                slider.maxValue = 100f;
                slider.wholeNumbers = true;
                // A fresh event also drops the prefab's persistent listener into the
                // destroyed NumberFieldUI component.
                slider.onValueChanged = new Slider.SliderEvent();
                slider.onValueChanged.AddListener(DelegateSupport.ConvertDelegate<UnityAction<float>>(
                    (Action<float>)OnThresholdSlid));

                // Take over the button row's spot; the row itself retires.
                var rect = row.GetComponent<RectTransform>();
                if (rect != null)
                {
                    rect.anchorMin = buttonRect.anchorMin;
                    rect.anchorMax = buttonRect.anchorMax;
                    rect.pivot = buttonRect.pivot;
                    rect.sizeDelta = new Vector2(buttonRect.sizeDelta.x, rect.sizeDelta.y);
                    rect.anchoredPosition = buttonRect.anchoredPosition;
                }
                row.transform.SetSiblingIndex(buttonRow.GetSiblingIndex() + 1);
                buttonRow.gameObject.SetActive(false);

                return slider;
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Threshold slider unavailable (dropdown kept): " + ex.Message);
                return null;
            }
        }

        private static void OnThresholdSlid(float value)
        {
            try
            {
                if (_bound == null) return;
                int amount = Math.Max(1, (int)value);
                EnsureRun(_bound).DepartThreshold = amount;
                if (_thresholdValueLabel != null) _thresholdValueLabel.text = amount.ToString();
                Commit(_bound);
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Setting the threshold failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Clone the bed row into a labelled button row. The bed row's live shape (probed):
        /// Bed[ObjectFieldUI] > Title(TMP) + Description(TMP) + Selection[Button] >
        /// Label(TMP), Clear[Button], QuietTrigger (Confirm/Delete). The clone keeps the
        /// prefab's look; the field component, its Clear sub-button and its input triggers
        /// go, and the Selection button gets a fresh click event.
        /// </summary>
        private static TextMeshProUGUI BuildRow(GameObject template, string caption,
                                                string description, Action onClick)
        {
            GameObject row = UnityEngine.Object.Instantiate(template, template.transform.parent);
            row.name = "Drivers_" + caption.Replace(" ", "");
            row.SetActive(true);
            row.transform.SetSiblingIndex(template.transform.GetSiblingIndex() + 1);

            // The stock row's field logic would fight us for the button and labels, and its
            // secondary controls would fire into the destroyed component.
            var field = row.GetComponent<ObjectFieldUI>();
            if (field != null) UnityEngine.Object.Destroy(field);
            Deactivate(row.transform, "Clear");
            Deactivate(row.transform, "QuietTrigger (Confirm)");
            Deactivate(row.transform, "QuietTrigger (Delete)");
            // The empty-state icon was toggled by the destroyed field logic; the label text
            // carries that state for us.
            Deactivate(row.transform, "None");
            // The clone is taken from the LIVE bed row, so once a locker is assigned its
            // Selection/Icon is active and showing the locker sprite - and every cloned row
            // inherited it. The label alone carries our state; the state images all go.
            Transform selectionNode = FindChild(row.transform, "Selection");
            if (selectionNode != null)
            {
                for (int i = 0; i < selectionNode.childCount; i++)
                {
                    Transform child = selectionNode.GetChild(i);
                    if (child.name == "Icon" || child.name == "Multiple" ||
                        child.name == "SelectedFrame")
                        child.gameObject.SetActive(false);
                }
            }

            SetText(row.transform, "Title", caption);
            SetText(row.transform, "Description", description);
            // Stock rows reveal their description on hover, which also died with the field
            // logic - keep ours always on; it explains a mechanic the game does not have.
            Transform desc = FindChild(row.transform, "Description");
            if (desc != null) desc.gameObject.SetActive(true);

            TextMeshProUGUI value = FindText(row.transform, "Label");

            Button button = row.GetComponentInChildren<Button>(true);
            if (button != null)
            {
                button.onClick = new Button.ButtonClickedEvent();
                button.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>(onClick));
                button.interactable = true;
            }
            else
            {
                DriversMod.Warn("Driver clipboard menu: cloned row has no button.");
            }

            return value;
        }

        private static void Offset(Transform row, RectTransform anchor, float deltaY)
        {
            var rect = row.GetComponent<RectTransform>();
            if (rect == null) return;
            Vector2 basePosition = anchor != null ? anchor.anchoredPosition : rect.anchoredPosition;
            rect.anchoredPosition = new Vector2(basePosition.x, basePosition.y + deltaY);
        }

        /// <summary>The label's row root - the clone whose name starts with "Drivers_".</summary>
        private static Transform RowRoot(TextMeshProUGUI label)
        {
            Transform t = label.transform;
            while (t.parent != null && !t.name.StartsWith("Drivers_", StringComparison.Ordinal))
                t = t.parent;
            return t;
        }

        /// <summary>Test hook: press one of the injected rows as if clicked.</summary>
        internal static bool ClickRow(string which)
        {
            TextMeshProUGUI label;
            switch ((which ?? "source").ToLowerInvariant())
            {
                case "vehicle": label = _vehicleLabel; break;
                case "location": label = _destLocationLabel; break;
                case "bay":
                case "dest": label = _destBayLabel; break;
                case "threshold": label = _thresholdLabel; break;
                default: label = _sourceLabel; break;
            }
            if (label == null) return false;
            Button button = RowRoot(label).GetComponentInChildren<Button>(true);
            if (button == null) return false;
            button.onClick.Invoke();
            return true;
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

        private static void Deactivate(Transform root, string name)
        {
            Transform child = FindChild(root, name);
            if (child != null) child.gameObject.SetActive(false);
        }

        private static TextMeshProUGUI FindText(Transform root, string name)
        {
            Transform child = FindChild(root, name);
            return child != null ? child.GetComponent<TextMeshProUGUI>() : null;
        }

        private static void SetText(Transform root, string name, string text)
        {
            TextMeshProUGUI label = FindText(root, name);
            if (label != null) label.text = text;
        }

        // ------------------------------------------------------------------ clicking

        private static void OnVehicleClicked()
        {
            try
            {
                DriverRecord record = _bound;
                if (record == null) return;

                var labels = new List<string>();
                var actions = new List<Action>();

                var vehicles = DriveEngine.OwnedVehicles();
                for (int i = 0; i < vehicles.Count; i++)
                {
                    string guid = vehicles[i].Key;
                    var vehicle = vehicles[i].Value;
                    string label;
                    try { label = vehicle.VehicleName ?? "vehicle"; } catch { label = "vehicle"; }

                    DriverRecord holder = null;
                    foreach (DriverRecord other in Roster.Current.Drivers)
                    {
                        if (other != null && other != record &&
                            string.Equals(other.VehicleGuid, guid, StringComparison.OrdinalIgnoreCase))
                        {
                            holder = other;
                            break;
                        }
                    }
                    if (holder != null) label += " (" + holder.DisplayName + "'s)";

                    labels.Add(label);
                    actions.Add(() =>
                    {
                        // One van, one driver: assigning takes it off whoever had it.
                        foreach (DriverRecord other in Roster.Current.Drivers)
                        {
                            if (other != null && other != _bound &&
                                string.Equals(other.VehicleGuid, guid, StringComparison.OrdinalIgnoreCase))
                            {
                                other.VehicleGuid = string.Empty;
                                Feedback.Say("Taken from " + other.DisplayName + ".");
                            }
                        }
                        _bound.VehicleGuid = guid;
                        Commit(_bound);
                    });
                }

                if (!string.IsNullOrEmpty(record.VehicleGuid))
                {
                    labels.Add("none - take their van away");
                    actions.Add(() => { _bound.VehicleGuid = string.Empty; Commit(_bound); });
                }

                if (labels.Count == 0)
                {
                    Feedback.Say("You own no vehicles to assign.");
                    return;
                }

                TogglePopup(_vehicleLabel, labels, actions);
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Choosing the vehicle failed: " + ex.Message);
            }
        }

        private static void OnSourceClicked()
        {
            try
            {
                DriverRecord record = _bound;
                if (record == null) return;
                DriverRun run = EnsureRun(record);

                // Sources live on the driver's own property, and never on the destination.
                string home = Roster.AssignedPropertyCode(record);
                var labels = new List<string>();
                var actions = new List<Action>();
                foreach (BayEntry bay in BayIndex.All())
                {
                    BayRef candidate = bay.Ref;
                    if (!string.IsNullOrEmpty(home) &&
                        !string.Equals(candidate.PropertyCode, home, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (run.Destination.IsSet && run.Destination.Equals(candidate)) continue;
                    labels.Add(bay.Label);
                    actions.Add(() => { EnsureRun(_bound).Source = candidate; Commit(_bound); });
                }

                if (labels.Count == 0)
                {
                    Feedback.Say("No loading bay on " + (string.IsNullOrEmpty(home) ? "their property" : home) +
                                 " - a driver needs one to collect from.");
                    return;
                }

                TogglePopup(_sourceLabel, labels, actions);
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Choosing the source bay failed: " + ex.Message);
            }
        }

        /// <summary>Every property with a bay usable as this run's destination.</summary>
        private static void OnDestLocationClicked()
        {
            try
            {
                DriverRecord record = _bound;
                if (record == null) return;
                DriverRun run = EnsureRun(record);

                var labels = new List<string>();
                var actions = new List<Action>();
                foreach (string code in PropertyCodes())
                {
                    // The first bay on that property that is not the run's source; a
                    // property whose only bay is the source cannot be a destination.
                    BayRef first = NextBay(default, candidate =>
                        string.Equals(candidate.PropertyCode, code, StringComparison.OrdinalIgnoreCase) &&
                        !(run.Source.IsSet && run.Source.Equals(candidate)));
                    if (!first.IsSet) continue;

                    labels.Add(PropertyName(code));
                    actions.Add(() => { EnsureRun(_bound).Destination = first; Commit(_bound); });
                }

                if (labels.Count == 0)
                {
                    Feedback.Say("No other loading bay exists to deliver to.");
                    return;
                }

                TogglePopup(_destLocationLabel, labels, actions);
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Choosing the destination property failed: " + ex.Message);
            }
        }

        /// <summary>The chosen property's bays.</summary>
        private static void OnDestBayClicked()
        {
            try
            {
                DriverRecord record = _bound;
                if (record == null) return;
                DriverRun run = EnsureRun(record);

                if (!run.Destination.IsSet)
                {
                    // No property picked yet - behave like the location row.
                    OnDestLocationClicked();
                    return;
                }

                string code = run.Destination.PropertyCode;
                var labels = new List<string>();
                var actions = new List<Action>();
                foreach (BayEntry bay in BayIndex.All())
                {
                    BayRef candidate = bay.Ref;
                    if (!string.Equals(candidate.PropertyCode, code, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (run.Source.IsSet && run.Source.Equals(candidate)) continue;
                    labels.Add("bay " + (candidate.DockIndex + 1));
                    actions.Add(() => { EnsureRun(_bound).Destination = candidate; Commit(_bound); });
                }

                if (labels.Count == 0)
                {
                    Feedback.Say("That property has no other usable bay.");
                    return;
                }

                TogglePopup(_destBayLabel, labels, actions);
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Choosing the destination bay failed: " + ex.Message);
            }
        }

        private static void OnThresholdClicked()
        {
            try
            {
                if (_bound == null) return;
                var labels = new List<string>();
                var actions = new List<Action>();
                for (int i = 0; i < ThresholdSteps.Length; i++)
                {
                    int value = ThresholdSteps[i];
                    labels.Add(value + (value == 1 ? " unit" : " units"));
                    actions.Add(() => { EnsureRun(_bound).DepartThreshold = value; Commit(_bound); });
                }
                TogglePopup(_thresholdLabel, labels, actions);
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Choosing the threshold failed: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ dropdown

        /// <summary>
        /// Open a dropdown of choices under a row (or close it, when it is already open for
        /// that row). Entries are clones of the row's own Selection button, so they keep the
        /// panel's fonts and hover behaviour; a full-panel transparent scrim behind the list
        /// closes it on any click elsewhere.
        /// </summary>
        private static void TogglePopup(TextMeshProUGUI anchorLabel, List<string> labels,
                                        List<Action> actions)
        {
            if (anchorLabel == null) return;
            bool wasOpenHere = _popupRoot != null && _popupAnchor == anchorLabel;
            ClosePopup();
            if (wasOpenHere) return;

            try
            {
                Transform row = RowRoot(anchorLabel);
                var rowRect = row.GetComponent<RectTransform>();
                Transform container = row.parent;
                if (rowRect == null || container == null) return;

                float rowHeight = rowRect.rect.height;
                if (rowHeight < 1f) rowHeight = 40f;
                float entryHeight = rowHeight * 0.8f;

                // The scrim first, the list after it: uGUI draws in hierarchy order, so
                // both sit above every row, with the list above the scrim.
                var scrim = new GameObject("Drivers_PopupScrim");
                scrim.transform.SetParent(container, false);
                scrim.transform.SetAsLastSibling();
                var scrimRect = scrim.AddComponent<RectTransform>();
                scrimRect.anchorMin = Vector2.zero;
                scrimRect.anchorMax = Vector2.one;
                scrimRect.offsetMin = Vector2.zero;
                scrimRect.offsetMax = Vector2.zero;
                var scrimImage = scrim.AddComponent<Image>();
                // Barely-there scrim: it exists to catch outside clicks, and the clipboard
                // is paper - dimming it made the whole dropdown read as a black box.
                scrimImage.color = new Color(0f, 0f, 0f, 0.08f);
                var scrimButton = scrim.AddComponent<Button>();
                scrimButton.transition = Selectable.Transition.None;
                scrimButton.onClick = new Button.ButtonClickedEvent();
                scrimButton.onClick.AddListener(
                    DelegateSupport.ConvertDelegate<UnityAction>((Action)ClosePopup));

                var popup = new GameObject("Drivers_Popup");
                popup.transform.SetParent(container, false);
                popup.transform.SetAsLastSibling();
                var popupRect = popup.AddComponent<RectTransform>();
                popupRect.anchorMin = rowRect.anchorMin;
                popupRect.anchorMax = rowRect.anchorMax;
                popupRect.pivot = rowRect.pivot;
                popupRect.sizeDelta = new Vector2(rowRect.sizeDelta.x,
                                                  entryHeight * labels.Count + 8f);
                popupRect.anchoredPosition = rowRect.anchoredPosition +
                                             new Vector2(0f, -rowHeight - 4f);
                var popupImage = popup.AddComponent<Image>();
                // Paper, like the clipboard itself - the native rows use dark text, which
                // was illegible on the original near-black panel.
                popupImage.color = new Color(0.93f, 0.91f, 0.86f, 0.98f);

                // The row's own button is the entry template - already stripped of the
                // stock field logic by BuildRow.
                Button template = row.GetComponentInChildren<Button>(true);
                Transform templateRoot = template != null ? template.transform : null;

                _popupLabels.Clear();
                _popupActions.Clear();
                for (int i = 0; i < labels.Count; i++)
                {
                    string label = labels[i];
                    Action apply = actions[i];
                    Action entryAction = () =>
                    {
                        try { apply(); }
                        catch (Exception ex)
                        {
                            DriversMod.Warn("Applying the selection failed: " + ex.Message);
                        }
                        ClosePopup();
                    };
                    _popupLabels.Add(label);
                    _popupActions.Add(entryAction);

                    if (templateRoot == null) continue;
                    GameObject entry = UnityEngine.Object.Instantiate(
                        templateRoot.gameObject, popup.transform);
                    entry.name = "Drivers_Option_" + i;
                    entry.SetActive(true);

                    var entryRect = entry.GetComponent<RectTransform>();
                    if (entryRect != null)
                    {
                        entryRect.anchorMin = new Vector2(0f, 1f);
                        entryRect.anchorMax = new Vector2(1f, 1f);
                        entryRect.pivot = new Vector2(0.5f, 1f);
                        entryRect.sizeDelta = new Vector2(-8f, entryHeight);
                        entryRect.anchoredPosition = new Vector2(0f, -4f - entryHeight * i);
                    }

                    SetText(entry.transform, "Label", label);
                    Button button = entry.GetComponentInChildren<Button>(true);
                    if (button != null)
                    {
                        button.onClick = new Button.ButtonClickedEvent();
                        button.onClick.AddListener(
                            DelegateSupport.ConvertDelegate<UnityAction>(entryAction));
                        button.interactable = true;
                    }
                }

                _popupScrim = scrim;
                _popupRoot = popup;
                _popupAnchor = anchorLabel;
            }
            catch (Exception ex)
            {
                DriversMod.Warn("The dropdown could not be built: " + ex.Message);
                ClosePopup();
            }
        }

        private static void ClosePopup()
        {
            try
            {
                if (_popupScrim != null) UnityEngine.Object.Destroy(_popupScrim);
                if (_popupRoot != null) UnityEngine.Object.Destroy(_popupRoot);
            }
            catch
            {
                // a dead panel already took them with it
            }
            _popupScrim = null;
            _popupRoot = null;
            _popupAnchor = null;
            _popupLabels.Clear();
            _popupActions.Clear();
        }

        /// <summary>Test hooks: what the open dropdown offers, and picking from it.</summary>
        internal static List<string> PopupLabels() => new List<string>(_popupLabels);

        internal static bool ClickOption(int index)
        {
            if (index < 0 || index >= _popupActions.Count) return false;
            _popupActions[index]();
            return true;
        }

        /// <summary>Property codes that own at least one bay, in the bay list's stable order.</summary>
        private static List<string> PropertyCodes()
        {
            var codes = new List<string>();
            foreach (BayEntry bay in BayIndex.All())
            {
                bool seen = false;
                for (int i = 0; i < codes.Count; i++)
                {
                    if (string.Equals(codes[i], bay.Ref.PropertyCode, StringComparison.OrdinalIgnoreCase))
                    {
                        seen = true;
                        break;
                    }
                }
                if (!seen) codes.Add(bay.Ref.PropertyCode);
            }
            return codes;
        }

        /// <summary>The property's display name, from any of its bays.</summary>
        private static string PropertyName(string code)
        {
            foreach (BayEntry bay in BayIndex.All())
            {
                if (!string.Equals(bay.Ref.PropertyCode, code, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    var property = bay.Property;
                    if (property != null && !string.IsNullOrEmpty(property.PropertyName))
                        return property.PropertyName;
                }
                catch
                {
                    // fall through to the code
                }
                break;
            }
            return code;
        }

        /// <summary>The next eligible bay after <paramref name="current"/>, wrapping.</summary>
        private static BayRef NextBay(BayRef current, Func<BayRef, bool> eligible)
        {
            var bays = BayIndex.All();
            if (bays.Count == 0) return default;

            int start = -1;
            for (int i = 0; i < bays.Count; i++)
            {
                if (current.IsSet && bays[i].Ref.Equals(current)) { start = i; break; }
            }

            for (int step = 1; step <= bays.Count; step++)
            {
                BayRef candidate = bays[(start + step + bays.Count) % bays.Count].Ref;
                if (eligible(candidate)) return candidate;
            }
            return default;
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

        private static void Commit(DriverRecord record)
        {
            Roster.MarkDirty();
            Roster.Save();
            RefreshLabels();

            DriverRun run = record.CurrentRun();
            if (run != null && run.IsComplete && !run.Enabled)
                Feedback.Say("Route set. Start the run from the driver panel or 'driver go'.");
        }

        private static void RefreshLabels()
        {
            DriverRecord record = _bound;
            if (record == null) return;
            DriverRun run = record.CurrentRun();

            try
            {
                if (_vehicleLabel != null)
                {
                    string vanText = "none - click to choose";
                    if (!string.IsNullOrEmpty(record.VehicleGuid))
                    {
                        var van = DriveEngine.AssignedVehicle(record);
                        if (van != null)
                        {
                            try { vanText = van.VehicleName ?? "assigned"; }
                            catch { vanText = "assigned"; }
                        }
                        else
                        {
                            vanText = "assigned (not found)";
                        }
                    }
                    _vehicleLabel.text = vanText;
                }

                if (_sourceLabel != null)
                    _sourceLabel.text = run != null && run.Source.IsSet
                        ? BayIndex.Label(run.Source) : "none - click to set";

                bool destSet = run != null && run.Destination.IsSet;
                if (_destLocationLabel != null)
                    _destLocationLabel.text = destSet
                        ? PropertyName(run.Destination.PropertyCode) : "none - click to set";
                if (_destBayLabel != null)
                    _destBayLabel.text = destSet
                        ? "bay " + (run.Destination.DockIndex + 1) : "-";

                int threshold = run != null ? run.DepartThreshold : Prefs.MaxItemsPerTrip.Value;
                if (_thresholdSlider != null)
                {
                    // Without-notify: this refresh runs from Commit, and a notifying set
                    // would re-enter OnThresholdSlid.
                    _thresholdSlider.SetValueWithoutNotify(Mathf.Clamp(threshold, 1, 100));
                    if (_thresholdValueLabel != null)
                        _thresholdValueLabel.text = threshold.ToString();
                }
                else if (_thresholdLabel != null)
                {
                    _thresholdLabel.text = run != null ? threshold + " units" : "-";
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Refreshing clipboard labels failed: " + ex.Message);
            }
        }
    }
}
