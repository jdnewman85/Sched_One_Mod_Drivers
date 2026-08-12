using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Il2CppScheduleOne.AvatarFramework;
using Il2CppScheduleOne.Dialogue;
using Il2CppScheduleOne.Employees;
using Il2CppScheduleOne.Management;
using Il2CppScheduleOne.NPCs;
using Il2CppScheduleOne.UI;
using Il2CppScheduleOne.UI.Management;
using Il2CppScheduleOne.UI.Phone.ContactsApp;
using ScheduleAvatar = Il2CppScheduleOne.AvatarFramework.Avatar;

namespace Drivers
{
    /// <summary>
    /// Makes a driver read as a driver everywhere the game would say "Handler".
    ///
    /// The game stores no role string on the employee - every surface derives its caption
    /// from the employee type enum, and a driver's underlying type must stay Handler (a new
    /// networked employee type cannot be injected into IL2CPP). So each display surface is
    /// corrected where the text lands: the dialogue canvas, the management clipboard's
    /// selection caption, the worldspace overhead card, and the phone contact sheet. All of
    /// them are cold UI paths.
    ///
    /// The same class owns the driver "uniform": every clothing layer and accessory of a
    /// driver's avatar is tinted the same hi-vis orange, so a driver is recognisable at a
    /// glance. Only the game's own appearance index survives a save, so the tint is
    /// re-applied when the roster loads and when an employee's appearance initialises.
    /// </summary>
    internal static class DriverIdentity
    {
        /// <summary>Hi-vis orange. Distinct from every stock outfit palette.</summary>
        private static readonly Color UniformColor = new Color(1f, 0.45f, 0f, 1f);

        private const string StockName = "Handler";
        private const string DriverName = "Driver";

        /// <summary>Employees whose avatar already wears the uniform this session.</summary>
        private static readonly HashSet<string> Styled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>True while the clipboard's current selection is all drivers.</summary>
        private static bool _selectionIsDrivers;

        private static float _nextRestyleAt;

        internal static void ResetSceneState()
        {
            Styled.Clear();
            _selectionIsDrivers = false;
            _nextRestyleAt = 0f;
        }

        // ------------------------------------------------------------------ wiring

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            int applied = 0;
            applied += Patch(harmony, typeof(DialogueCanvas), "DisplayDialogueNode",
                prefix: nameof(Pre_DisplayDialogueNode));
            applied += Patch(harmony, typeof(SelectionInfoUI), "Set",
                postfix: nameof(Post_SelectionSet));
            applied += Patch(harmony, typeof(SelectionInfoUI), "Update",
                postfix: nameof(Post_SelectionUpdate));
            applied += Patch(harmony, typeof(Packager), "CreateWorldspaceUI",
                postfix: nameof(Post_CreateWorldspaceUI), requireDeclared: true);
            applied += Patch(harmony, typeof(ContactsDetailPanel), "Open",
                postfix: nameof(Post_ContactsOpen));
            applied += Patch(harmony, typeof(Employee), "InitializeAppearance",
                postfix: nameof(Post_InitializeAppearance));
            // The clipboard's crosshair action prompt ("Manage Handler") is its own surface.
            applied += Patch(harmony, typeof(ManagementWorldspaceCanvas), "ShowCrosshairPrompt",
                prefix: nameof(Pre_CrosshairPrompt));
            applied += Patch(harmony, typeof(ManagementWorldspaceCanvas), "SetCrosshairPromptMessage",
                prefix: nameof(Pre_CrosshairPrompt));
            // Belt and braces for the same prompt: IL2CPP may have inlined the two calls
            // above into UpdateInputPrompt, in which case the patched stubs never run.
            // Reading the composed message afterwards and re-setting it dodges inlining.
            applied += Patch(harmony, typeof(ManagementWorldspaceCanvas), "UpdateInputPrompt",
                postfix: nameof(Post_UpdateInputPrompt));
            // "Why aren't you working?" answers: a driver is a Packager underneath, so the
            // stock complaint is "no routes assigned" - useless for a role that does not
            // use handler routes. Rewritten at the submission point with the real status.
            applied += Patch(harmony, typeof(Employee), "SubmitNoWorkReason",
                prefix: nameof(Pre_SubmitNoWorkReason));

            DriversMod.Log("Driver identity: " + applied + " of 10 patches applied.");
        }

        private static int Patch(HarmonyLib.Harmony harmony, Type target, string method,
                                 string prefix = null, string postfix = null,
                                 bool requireDeclared = false)
        {
            try
            {
                MethodInfo original = AccessTools.Method(target, method);
                if (original == null)
                {
                    DriversMod.Warn("Driver identity: no " + target.Name + "." + method + ".");
                    return 0;
                }
                if (requireDeclared && original.DeclaringType != target) return 0;

                MethodInfo pre = prefix != null
                    ? typeof(DriverIdentity).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic)
                    : null;
                MethodInfo post = postfix != null
                    ? typeof(DriverIdentity).GetMethod(postfix, BindingFlags.Static | BindingFlags.NonPublic)
                    : null;
                harmony.Patch(original,
                    prefix: pre != null ? new HarmonyMethod(pre) : null,
                    postfix: post != null ? new HarmonyMethod(post) : null);
                return 1;
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Driver identity: patching " + target.Name + "." + method +
                                " failed: " + ex.Message);
                return 0;
            }
        }

        // ------------------------------------------------------------------ who is a driver

        private static bool IsDriver(NPC npc)
        {
            if (npc == null) return false;
            try
            {
                return Roster.Current.Find(npc.GUID.ToString()) != null;
            }
            catch
            {
                return false;
            }
        }

        // ------------------------------------------------------------------ title surfaces

        /// <summary>
        /// Every fire / transfer / work-issue dialog funnels through here. Only the per-call
        /// body text is rewritten - the choice objects are shared dialogue assets, and
        /// renaming those would relabel every ordinary handler in the save too.
        /// </summary>
        private static void Pre_DisplayDialogueNode(DialogueHandler diag, ref string dialogueText)
        {
            try
            {
                if (string.IsNullOrEmpty(dialogueText) || dialogueText.IndexOf(StockName, StringComparison.Ordinal) < 0)
                    return;
                if (diag == null || !IsDriver(diag.NPC)) return;
                dialogueText = dialogueText.Replace(StockName, DriverName);
            }
            catch
            {
                // never break dialogue rendering
            }
        }

        private static void Post_SelectionSet(SelectionInfoUI __instance,
            Il2CppSystem.Collections.Generic.List<IConfigurable> Configurables)
        {
            try
            {
                _selectionIsDrivers = false;
                if (Configurables == null || Configurables.Count == 0) return;

                for (int i = 0; i < Configurables.Count; i++)
                {
                    IConfigurable c = Configurables[i];
                    Packager packager = c != null ? c.TryCast<Packager>() : null;
                    if (packager == null || !IsDriver(packager)) return;
                }

                _selectionIsDrivers = true;
                RewriteTitle(__instance);
            }
            catch
            {
                _selectionIsDrivers = false;
            }
        }

        /// <summary>The caption self-refreshes, so the rewrite has to keep up with it.</summary>
        private static void Post_SelectionUpdate(SelectionInfoUI __instance)
        {
            if (!_selectionIsDrivers) return;
            RewriteTitle(__instance);
        }

        private static void RewriteTitle(SelectionInfoUI ui)
        {
            try
            {
                var title = ui != null ? ui.Title : null;
                if (title == null) return;
                string text = title.text;
                if (string.IsNullOrEmpty(text) || text.IndexOf(StockName, StringComparison.Ordinal) < 0) return;
                title.text = text.Replace(StockName, DriverName);
            }
            catch
            {
                // cosmetic only
            }
        }

        private static void Post_CreateWorldspaceUI(Packager __instance, WorldspaceUIElement __result)
        {
            try
            {
                if (__result == null || !IsDriver(__instance)) return;
                var label = __result.TitleLabel;
                if (label == null) return;

                string text = label.text ?? string.Empty;
                if (text.IndexOf(StockName, StringComparison.Ordinal) >= 0)
                    label.text = text.Replace(StockName, DriverName);
                else if (text.IndexOf(DriverName, StringComparison.Ordinal) < 0)
                    label.text = text.Length == 0 ? DriverName : text + " (" + DriverName + ")";
            }
            catch
            {
                // cosmetic only
            }
        }

        /// <summary>
        /// The clipboard crosshair prompt while hovering an employee. One prefix serves
        /// both entry points (show and update); the hovered configurable says who the
        /// prompt is about, so ordinary handlers keep their stock caption.
        /// </summary>
        private static void Pre_CrosshairPrompt(ManagementWorldspaceCanvas __instance,
                                                ref string message)
        {
            try
            {
                if (string.IsNullOrEmpty(message) ||
                    message.IndexOf(StockName, StringComparison.Ordinal) < 0) return;
                if (!IsHoveringDriver(__instance)) return;
                message = message.Replace(StockName, DriverName);
            }
            catch
            {
                // cosmetic only
            }
        }

        /// <summary>
        /// The prompt survives the prefix path when IL2CPP inlined the Show/Set calls into
        /// UpdateInputPrompt - so after it runs, read what it composed and repair it. The
        /// re-set goes through the real (patched) method, which is idempotent: once the
        /// word is replaced the contains-check refuses a second pass.
        /// </summary>
        private static void Post_UpdateInputPrompt(ManagementWorldspaceCanvas __instance)
        {
            try
            {
                if (__instance == null) return;
                string message = __instance._currentPromptMessage;
                if (string.IsNullOrEmpty(message) ||
                    message.IndexOf(StockName, StringComparison.Ordinal) < 0) return;
                if (!IsHoveringDriver(__instance)) return;
                __instance.SetCrosshairPromptMessage(message.Replace(StockName, DriverName));
            }
            catch
            {
                // cosmetic only
            }
        }

        /// <summary>
        /// Whether the crosshair prompt is currently about a roster driver. The stored
        /// HoveredConfigurable property lags the prompt (it was null when the first
        /// version of this patch checked it), so fall back to the live raycast.
        /// </summary>
        private static bool IsHoveringDriver(ManagementWorldspaceCanvas canvas)
        {
            if (canvas == null) return false;

            IConfigurable hovered = null;
            try { hovered = canvas.HoveredConfigurable; } catch { }
            if (hovered == null)
            {
                try { hovered = canvas.GetHoveredConfigurable(); } catch { }
            }

            Packager packager = null;
            try { packager = hovered != null ? hovered.TryCast<Packager>() : null; } catch { }
            return packager != null && IsDriver(packager);
        }

        // ------------------------------------------------------------------ no-work reasons

        /// <summary>
        /// "Why aren't you working?" flows through here. The stock Packager complains
        /// about stations and routes - surfaces a driver does not use - so those two
        /// complaints are replaced with the driver's actual situation and a fix that
        /// names the mod's own controls. Genuine complaints (no bed, unpaid) pass
        /// through untouched.
        /// </summary>
        private static void Pre_SubmitNoWorkReason(Employee __instance,
                                                   ref string reason, ref string fix)
        {
            try
            {
                if (__instance == null) return;
                // Handler-shaped complaints only: routes, stations, or the generic
                // "nothing to do" (whose stock fix also talks about stations). Genuine
                // complaints - locker, wage - name neither and pass through.
                string loweredReason = (reason ?? string.Empty).ToLowerInvariant();
                string loweredFix = (fix ?? string.Empty).ToLowerInvariant();
                bool handlerShaped =
                    loweredReason.IndexOf("route", StringComparison.Ordinal) >= 0 ||
                    loweredReason.IndexOf("station", StringComparison.Ordinal) >= 0 ||
                    loweredReason.IndexOf("nothing for me to do", StringComparison.Ordinal) >= 0 ||
                    loweredFix.IndexOf("route", StringComparison.Ordinal) >= 0 ||
                    loweredFix.IndexOf("station", StringComparison.Ordinal) >= 0;
                if (!handlerShaped) return;

                DriverRecord record = Roster.Current.Find(__instance.GUID.ToString());
                if (record == null) return;

                DriverRun run = record.CurrentRun();
                if (run == null || !run.IsComplete)
                {
                    reason = "I don't have a run set up.";
                    fix = "Open my clipboard and pick my collect and delivery bays.";
                    return;
                }
                if (!run.Enabled)
                {
                    reason = "My run is paused.";
                    fix = "Start it with 'driver go' or from the driver panel (F8).";
                    return;
                }

                // The run is live - report where it actually stands rather than a
                // complaint. The planner's own reason strings are already player-facing.
                string status = DriveEngine.ReasonFor(record.EmployeeGuid);
                reason = string.IsNullOrEmpty(status)
                    ? "I'm on my delivery run."
                    : "My run: " + status + ".";
                fix = "Handlers with a route into " + BayIndex.Label(run.Source) +
                      " load my van; I set off at " + System.Math.Max(1, run.DepartThreshold) +
                      " units.";
            }
            catch
            {
                // never break an employee's status report
            }
        }

        private static void Post_ContactsOpen(NPC npc, ContactsDetailPanel __instance)
        {
            try
            {
                if (!IsDriver(npc)) return;
                var label = __instance != null ? __instance.TypeLabel : null;
                if (label != null) label.text = DriverName;
            }
            catch
            {
                // cosmetic only
            }
        }

        // ------------------------------------------------------------------ the uniform

        /// <summary>
        /// Runs on every client whenever an employee's appearance is (re)applied, which
        /// makes it the one reliable place to keep the uniform on across spawns and loads.
        /// At initial scene load the roster is not read yet, so misses here are mopped up by
        /// <see cref="TickRestyle"/> once it is.
        /// </summary>
        private static void Post_InitializeAppearance(Employee __instance)
        {
            try
            {
                if (__instance == null) return;
                string guid = __instance.GUID.ToString();
                if (Roster.Current.Find(guid) == null) return;
                Styled.Remove(guid);   // fresh avatar - needs the tint again
                RestyleDriver(__instance, guid);
            }
            catch
            {
                // appearance is cosmetic; never interfere with spawning
            }
        }

        /// <summary>Called from the mod tick; keeps every roster driver in uniform.</summary>
        internal static void TickRestyle()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _nextRestyleAt) return;
            _nextRestyleAt = now + 5f;

            List<DriverRecord> drivers = Roster.Current.Drivers;
            for (int i = 0; i < drivers.Count; i++)
            {
                DriverRecord record = drivers[i];
                if (record == null || Styled.Contains(record.EmployeeGuid)) continue;
                Employee employee = Roster.ResolveEmployee(record.EmployeeGuid);
                if (employee != null) RestyleDriver(employee, record.EmployeeGuid);
            }
        }

        /// <summary>Immediately after a fixer hire, so the new driver walks in in uniform.</summary>
        internal static void RestyleNow(Employee employee)
        {
            if (employee == null) return;
            try
            {
                RestyleDriver(employee, employee.GUID.ToString());
            }
            catch
            {
                // TickRestyle will retry
            }
        }

        private static void RestyleDriver(Employee employee, string guid)
        {
            try
            {
                ScheduleAvatar avatar = employee.Avatar;
                AvatarSettings current = avatar != null ? avatar.CurrentSettings : null;
                if (current == null) return;   // avatar not built yet - tick will retry

                AvatarSettings settings = UnityEngine.Object.Instantiate(current);

                var layers = settings.BodyLayerSettings;
                if (layers != null)
                {
                    for (int i = 0; i < layers.Count; i++)
                    {
                        var layer = layers[i];
                        layer.layerTint = UniformColor;
                        layers[i] = layer;
                    }
                }

                var accessories = settings.AccessorySettings;
                if (accessories != null)
                {
                    for (int i = 0; i < accessories.Count; i++)
                    {
                        var accessory = accessories[i];
                        if (accessory != null) accessory.color = UniformColor;
                    }
                }

                avatar.LoadAvatarSettings(settings);
                Styled.Add(guid);
                DriversMod.Verbose("Put " + guid + " in driver uniform.");
            }
            catch (Exception ex)
            {
                // Mark as styled anyway: an avatar this call cannot restyle will not
                // restyle next tick either, and failing quietly forever beats log spam.
                Styled.Add(guid);
                DriversMod.Verbose("Could not restyle a driver: " + ex.Message);
            }
        }
    }
}
