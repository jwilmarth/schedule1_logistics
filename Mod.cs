using System;
using System.Collections.Generic;
using System.IO;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppScheduleOne.Employees;
using Il2CppScheduleOne.UI.Management;
using MelonLoader;
using UnityEngine;
using UnityEngine.Events;

[assembly: MelonInfo(typeof(LogisticsTweaks.Mod), "Logistics Tweaks", "0.1.0", "jay")]
[assembly: MelonGame("TVGS", "Schedule I")]

namespace LogisticsTweaks
{
    /// <summary>
    /// Small logistics changes:
    ///  - Handlers can have 6 transit routes instead of 5 (setting: HandlerMaxRoutes).
    ///  - Properties with a loading dock allow 1 extra employee (setting: ExtraEmployeesAtDockProperties).
    ///
    /// No Harmony hooks into game functions: everything is applied by checking twice a second from the mod's own
    /// update. (A hook puts .NET code inside the game's call; if the game errors inside a hooked function the game
    /// aborts, which is what caused crashes in another mod.)
    /// </summary>
    public class Mod : MelonMod
    {
        public static MelonLogger.Instance Log;
        MelonPreferences_Entry<int> _maxRoutes, _extraEmployees;
        MelonPreferences_Entry<bool> _lockVans;
        float _nextTick;

        public override void OnInitializeMelon()
        {
            Log = LoggerInstance;
            var cat = MelonPreferences.CreateCategory("LogisticsTweaks", "Logistics Tweaks");
            _maxRoutes = cat.CreateEntry("HandlerMaxRoutes", 6, "Handler max routes", "Transit routes per handler (game default 5).");
            _extraEmployees = cat.CreateEntry("ExtraEmployeesAtDockProperties", 1, "Extra employees at dock properties",
                "Extra employee capacity for every property that has a loading dock.");
            _lockVans = cat.CreateEntry("NoLoadingIntoDeliveryVans", true, "No loading into delivery vans",
                "Handlers never put items into a store delivery van at a dock (they can still unload it).");
            var built = File.GetLastWriteTime(typeof(Mod).Assembly.Location);
            Log.Msg($"Build from {built:yyyy-MM-dd HH:mm}. Handler routes: {_maxRoutes.Value}, extra employees at dock properties: {_extraEmployees.Value}");
        }

        // Searching the whole scene for objects is expensive here, so searches are rare:
        //  - handlers / properties: a few passes after a scene loads (2 s, 6 s, 15 s), then every 10 s
        //  - route panels: never searched; the clipboard's loaded panel is read each frame (see WatchClipboard)
        float _sceneLoadedAt = -100f;
        float _nextSlowPass;
        int _burstIndex;
        static readonly float[] Burst = { 2f, 6f, 15f };

        public override void OnSceneWasInitialized(int buildIndex, string sceneName)
        {
            _sceneLoadedAt = Time.unscaledTime;
            _burstIndex = 0;
            // Apply capacity and idle points right away: a save that already has employees beyond the base limit
            // would otherwise hit the game's idle-point error while loading them, before the first timed pass.
            Step("Find properties (scene load)", FindProperties);
            Step("Employee capacity (scene load)", RaiseEmployeeCapacity);
        }

        public override void OnUpdate()
        {
            // Every frame: which panel the clipboard has loaded (one property read), and keeping an extended
            // route panel in sync (6 rows). Both are cheap.
            Step("Clipboard watch", WatchClipboard);
            Step("Clipboard rescue", RescueClipboard);
            Step("Clipboard diagnostics", ClipboardDiagnostics);
            _extendedPanels.RemoveAll(ui => ui == null);
            if (_extendedPanels.Count > 0) Step("Route panel sync", SyncPanels);

            float now = Time.unscaledTime;
            if (now < _nextTick) return;
            _nextTick = now + 0.5f;
            Step("Delivery van lock", LockDeliveryVans);

            bool burstDue = _burstIndex < Burst.Length && now - _sceneLoadedAt >= Burst[_burstIndex];
            if (burstDue)
            {
                _burstIndex++;
                Step("Find properties", FindProperties); // the only full-scene search for properties/handlers
            }
            if (burstDue || now >= _nextSlowPass)
            {
                _nextSlowPass = now + 10f;
                Step("Handler routes", RaiseHandlerRoutes);
                Step("Employee capacity", RaiseEmployeeCapacity);
            }
        }

        // ---- delivery vans: handlers can unload them but never load into them
        //
        // Your own vehicles have slot filters to control what handlers load; store delivery vans don't, so a
        // "storage -> dock" route would fill a van with anything. While a delivery van is active, every slot in its
        // storage gets an empty whitelist (removal still works); it's undone when the delivery ends. Applied a couple
        // of seconds after the van becomes active, so the game has filled it first (its own filling may respect
        // filters too). No hook: the game's active deliveries are read from the mod's update.
        readonly Dictionary<IntPtr, Il2CppScheduleOne.Vehicles.LandVehicle> _lockedVans = new();
        readonly Dictionary<IntPtr, float> _vanSeenAt = new();

        void LockDeliveryVans()
        {
            var active = new HashSet<IntPtr>();
            if (_lockVans.Value)
            {
                var dm = Il2CppScheduleOne.DevUtilities.NetworkSingleton<Il2CppScheduleOne.Delivery.DeliveryManager>.Instance;
                var list = dm?.Deliveries;
                for (int i = 0; list != null && i < list.Count; i++)
                {
                    var veh = list[i]?.ActiveVehicle?.Vehicle;
                    if (veh == null || veh.Storage == null) continue;
                    var ptr = veh.Pointer;
                    active.Add(ptr);
                    if (!_vanSeenAt.TryGetValue(ptr, out var seen)) { _vanSeenAt[ptr] = Time.unscaledTime; continue; }
                    if (Time.unscaledTime - seen < 2f) continue;
                    int locked = SetVanAddLock(veh, true);
                    if (locked > 0 && !_lockedVans.ContainsKey(ptr))
                        LoggerInstance.Msg($"Delivery van for {list[i].StoreName} at {list[i].Destination?.PropertyName}: {locked} slot(s) given an empty whitelist (unloading still works)");
                    _lockedVans[ptr] = veh;
                }
            }
            foreach (var ptr in new List<IntPtr>(_lockedVans.Keys))
            {
                if (active.Contains(ptr)) continue;
                var veh = _lockedVans[ptr];
                _lockedVans.Remove(ptr);
                _vanSeenAt.Remove(ptr);
                if (veh != null) SetVanAddLock(veh, false);
            }
            foreach (var ptr in new List<IntPtr>(_vanSeenAt.Keys)) if (!active.Contains(ptr) && !_lockedVans.ContainsKey(ptr)) _vanSeenAt.Remove(ptr);
        }

        // slot -> (was filterable, filter before) so the van is put back exactly as it was when the delivery ends
        static readonly Dictionary<IntPtr, (bool filterable, Il2CppScheduleOne.ItemFramework.SlotFilter filter)> _vanSlotsBefore = new();

        /// <summary>
        /// Give every slot of the van's storage an empty whitelist (nothing allowed in), the same kind of filter you set
        /// on your own vehicle's slots, which handlers respect. Unloading isn't affected. Undone when the delivery ends,
        /// before the game reuses the van for another delivery. Returns how many slots changed.
        /// </summary>
        static int SetVanAddLock(Il2CppScheduleOne.Vehicles.LandVehicle veh, bool locked)
        {
            int changed = 0;
            var slots = veh.Storage?.ItemSlots;
            for (int i = 0; slots != null && i < slots.Count; i++)
            {
                var s = slots[i];
                if (s == null) continue;
                var key = s.Pointer;
                if (locked)
                {
                    if (_vanSlotsBefore.ContainsKey(key)) continue;
                    _vanSlotsBefore[key] = (s.CanPlayerSetFilter, s.PlayerFilter?.Clone());
                    var blank = new Il2CppScheduleOne.ItemFramework.SlotFilter();
                    blank.Type = Il2CppScheduleOne.ItemFramework.SlotFilter.EType.Whitelist;
                    blank.ItemIDs?.Clear();
                    if (!s.CanPlayerSetFilter) s.SetFilterable(true); // filters may only count on filterable slots
                    s.SetPlayerFilter(blank);
                    changed++;
                }
                else if (_vanSlotsBefore.TryGetValue(key, out var before))
                {
                    _vanSlotsBefore.Remove(key);
                    s.SetPlayerFilter(before.filter ?? new Il2CppScheduleOne.ItemFramework.SlotFilter());
                    if (!before.filterable) s.SetFilterable(false);
                    changed++;
                }
            }
            return changed;
        }

        // Properties found right after a scene loads; handlers are reached through each property's employee list,
        // so the expensive full-scene search runs only a few times per load.
        readonly List<Il2CppScheduleOne.Property.Property> _props = new();

        void FindProperties()
        {
            _props.Clear();
            foreach (var prop in UnityEngine.Object.FindObjectsOfType<Il2CppScheduleOne.Property.Property>(true))
                if (prop != null) _props.Add(prop);
        }

        static readonly Dictionary<string, float> _errorAt = new();
        static readonly Dictionary<string, int> _timedRuns = new();
        static readonly Dictionary<string, float> _slowAt = new();

        static void Step(string name, Action action)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { action(); }
            catch (Exception e)
            {
                float now = Time.unscaledTime;
                if (!_errorAt.TryGetValue(name, out var t) || now - t > 30f) { _errorAt[name] = now; Log.Error($"{name} failed: {e}"); }
            }
            sw.Stop();
            // Report how long checks take: the first three runs of each, then any run over 5 ms (at most every 30 s).
            double ms = sw.Elapsed.TotalMilliseconds;
            _timedRuns.TryGetValue(name, out int runs);
            _timedRuns[name] = runs + 1;
            if (runs < 3) Log.Msg($"[timing] {name}: {ms:F2} ms");
            else if (ms > 5)
            {
                float now = Time.unscaledTime;
                if (!_slowAt.TryGetValue(name, out var t) || now - t > 30f) { _slowAt[name] = now; Log.Warning($"[timing] {name} took {ms:F1} ms"); }
            }
        }

        // ---------------------------------------------------------------- handler routes

        void RaiseHandlerRoutes()
        {
            int max = Math.Max(1, _maxRoutes.Value), changed = 0;
            foreach (var prop in _props)
            {
                if (prop == null) continue;
                var emps = prop.Employees;
                for (int i = 0; emps != null && i < emps.Count; i++)
                {
                    var p = emps[i]?.TryCast<Packager>();
                    var routes = p?.configuration?.Routes;
                    if (routes == null || routes.MaxRoutes >= max) continue;
                    routes.MaxRoutes = max;
                    changed++;
                }
            }
            if (changed > 0) Log.Msg($"Raised route limit to {max} for {changed} handler(s)");
        }

        // ---------------------------------------------------------------- employee capacity

        // property -> the capacity we set, so we can tell a fresh property object (e.g. after reloading a save)
        // from one we've already adjusted.
        readonly Dictionary<IntPtr, int> _capacitySet = new();

        void RaiseEmployeeCapacity()
        {
            int extra = _extraEmployees.Value;
            if (extra <= 0) return;
            foreach (var prop in _props)
            {
                if (prop == null) continue;
                var docks = prop.LoadingDocks;
                if (docks == null || docks.Length == 0) continue;
                if (_capacitySet.TryGetValue(prop.Pointer, out var set) && prop.EmployeeCapacity == set)
                {
                    EnsureIdlePoints(prop); // cheap no-op once done
                    continue;
                }
                int before = prop.EmployeeCapacity;
                prop.EmployeeCapacity = before + extra;
                _capacitySet[prop.Pointer] = prop.EmployeeCapacity;
                EnsureIdlePoints(prop);
                Log.Msg($"{SafeName(prop)}: employee capacity {before} -> {prop.EmployeeCapacity} (has {docks.Length} loading dock(s))");
            }
        }

        /// <summary>
        /// The game gives each employee a spot at the property from a fixed list of idle points (one per base-game
        /// slot) and indexes it by employee number. Without an extra point, hiring past the base limit fails inside the
        /// game's network handling ("Index was outside the bounds of the array" in Employee.AssignProperty), which kicks
        /// the local player and ends the session. Add points by copying the last one, a little to the side.
        /// </summary>
        static void EnsureIdlePoints(Il2CppScheduleOne.Property.Property prop)
        {
            var points = prop.EmployeeIdlePoints;
            int need = prop.EmployeeCapacity;
            if (points == null || points.Length == 0 || points.Length >= need) return;

            var list = new List<Transform>();
            for (int i = 0; i < points.Length; i++) list.Add(points[i]);
            var last = list[list.Count - 1];
            // Step sideways from the last point, along the direction the existing points are laid out in if there
            // are at least two, otherwise along the last point's right.
            var step = list.Count >= 2 && list[list.Count - 2] != null
                ? last.position - list[list.Count - 2].position
                : last.right * 0.8f;
            if (step.sqrMagnitude < 0.04f || step.sqrMagnitude > 9f) step = last.right * 0.8f;

            int original = list.Count;
            while (list.Count < need)
            {
                var prev = list[list.Count - 1].position;
                // 1) Continue the line of existing spots (works in roomy places, e.g. the Docks warehouse).
                // 2) Otherwise search around each existing spot for a clear place with room for a person.
                // 3) Last resort: between two existing spots.
                Vector3 pos;
                if (TryFreeSpot(prev, prev + step, list, out var lineSpot)) pos = lineSpot;
                else if (TryFindSpotNear(list, out var nearSpot))
                {
                    pos = nearSpot;
                    Log.Msg($"{SafeName(prop)}: extra idle point placed in a clear spot next to the others");
                }
                else
                {
                    int k = list.Count - original; // spread several extra spots over different pairs
                    var a = list[(original - 1 - (k % original) + original) % original].position;
                    var b = list[(original - 2 - (k % original) + 2 * original) % original].position;
                    pos = original >= 2 ? (a + b) * 0.5f : prev;
                    Log.Warning($"{SafeName(prop)}: no clear spot found for an extra idle point; placed between existing spots");
                }
                var go = new GameObject($"{last.name}_extra{list.Count}");
                go.transform.SetParent(last.parent, false);
                go.transform.position = pos;
                go.transform.rotation = last.rotation;
                list.Add(go.transform);
            }
            prop.EmployeeIdlePoints = new Il2CppReferenceArray<Transform>(list.ToArray());
            Log.Msg($"{SafeName(prop)}: employee idle points {points.Length} -> {list.Count}");
        }

        const float MinSpacing = 0.75f; // metres between employees' spots, so nobody stands inside anyone

        /// <summary>
        /// A spot is usable if: nothing blocks the way from `from` (no wall in between), it's at least MinSpacing from
        /// every existing spot, there's floor under it, and a person-sized space there doesn't intersect anything.
        /// Returns the spot snapped to the floor.
        /// </summary>
        static bool TryFreeSpot(Vector3 from, Vector3 candidate, List<Transform> existing, out Vector3 spot)
        {
            spot = candidate;
            if (Physics.Linecast(from + Vector3.up, candidate + Vector3.up, ~0, QueryTriggerInteraction.Ignore)) return false;
            foreach (var t in existing)
                if (t != null && Vector3.Distance(Flat(t.position), Flat(candidate)) < MinSpacing) return false;
            if (!Physics.Raycast(candidate + Vector3.up * 1.0f, Vector3.down, out var floor, 2.5f, ~0, QueryTriggerInteraction.Ignore)) return false;
            if (Mathf.Abs(floor.point.y - from.y) > 0.6f) return false; // a step, a table top or a hole: not here
            var feet = floor.point;
            if (Physics.CheckCapsule(feet + Vector3.up * 0.45f, feet + Vector3.up * 1.6f, 0.25f, ~0, QueryTriggerInteraction.Ignore)) return false;
            spot = feet;
            return true;
        }

        /// <summary>Look around each existing spot (8 directions, two distances) and take the clear spot nearest the group's middle.</summary>
        static bool TryFindSpotNear(List<Transform> existing, out Vector3 best)
        {
            best = default;
            var centre = Vector3.zero; int n = 0;
            foreach (var t in existing) if (t != null) { centre += t.position; n++; }
            if (n == 0) return false;
            centre /= n;
            float bestDist = float.MaxValue;
            foreach (var t in existing)
            {
                if (t == null) continue;
                foreach (float r in new[] { 0.9f, 1.3f })
                    for (int a = 0; a < 8; a++)
                    {
                        var dir = Quaternion.Euler(0f, a * 45f, 0f) * Vector3.forward;
                        if (!TryFreeSpot(t.position, t.position + dir * r, existing, out var spot)) continue;
                        float d = Vector3.Distance(Flat(spot), Flat(centre));
                        if (d < bestDist) { bestDist = d; best = spot; }
                    }
            }
            return bestDist < float.MaxValue;
        }

        static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);

        static string SafeName(Il2CppScheduleOne.Property.Property p)
        {
            try { return string.IsNullOrEmpty(p.PropertyName) ? p.name : p.PropertyName; } catch { return p.name; }
        }

        // ---------------------------------------------------------------- route panel: extra rows

        readonly HashSet<IntPtr> _extended = new();
        readonly List<RouteListFieldUI> _extendedPanels = new(); // panels we added rows to: kept in sync every frame

        // The game's clipboard (ManagementInterface) creates a fresh config panel every time something is opened and
        // destroys it on close, so each handler panel starts with the game's 5 rows. Watch which panel is loaded and
        // extend a new handler panel two frames after it appears (once the game has finished setting it up).
        IntPtr _loadedPanel;
        int _loadedFrames;

        void WatchClipboard()
        {
            var mi = Il2CppScheduleOne.DevUtilities.Singleton<Il2CppScheduleOne.Management.ManagementInterface>.Instance;
            var panel = mi != null ? mi.loadedPanel : null;
            if (panel == null) { _loadedPanel = IntPtr.Zero; return; }
            if (panel.Pointer != _loadedPanel) { _loadedPanel = panel.Pointer; _loadedFrames = 0; return; }
            if (++_loadedFrames != 2) return;
            var ui = panel.TryCast<PackagerConfigPanel>()?.RoutesUI;
            if (ui != null && !_extended.Contains(ui.Pointer)) Extend(ui);
        }

        // Game bug: getting into a vehicle with the clipboard open unequips the clipboard but leaves it marked open, so
        // it stays on screen, can't be used, and can't be opened again. If the clipboard is open while the player is in
        // a vehicle or no longer holding it (for a moment, to skip the open/close animation), close it properly.
        // Also covers "Assign" (picking an object in the world): the clipboard is lowered with its state preserved while
        // a selector is open, and a plain Close() is ignored until that selector is cancelled.
        float _stuckSince = -1f;
        int _rescueAttempts;

        void RescueClipboard()
        {
            var cb = Il2CppScheduleOne.DevUtilities.Singleton<Il2CppScheduleOne.Tools.ManagementClipboard>.Instance;
            var mi = Il2CppScheduleOne.DevUtilities.Singleton<Il2CppScheduleOne.Management.ManagementInterface>.Instance;
            bool selecting = mi != null && (mi.ObjectSelector != null && mi.ObjectSelector.IsOpen ||
                                            mi.TransitEntitySelector != null && mi.TransitEntitySelector.IsOpen);
            bool active = cb != null && (cb.IsOpen || cb.StatePreserved) || selecting;
            string why = null;
            if (active)
            {
                var player = Il2CppScheduleOne.PlayerScripts.Player.Local;
                if (player != null && player.IsInVehicle) why = "player is in a vehicle";
                else if (cb != null && !cb.IsEquipped) why = "clipboard is no longer held";
            }
            if (why == null) { _stuckSince = -1f; _rescueAttempts = 0; return; }
            float now = Time.unscaledTime;
            if (_stuckSince < 0) { _stuckSince = now; return; }
            if (now - _stuckSince < 0.4f) return;
            _stuckSince = now; // retry every 0.4 s while still stuck
            if (++_rescueAttempts > 5) { if (_rescueAttempts == 6) LoggerInstance.Warning("Could not close the stuck clipboard; giving up until it changes"); return; }

            LoggerInstance.Msg($"Closing a stuck clipboard ({why}; open={cb?.IsOpen}, preserved={cb?.StatePreserved}, selecting={selecting}, attempt {_rescueAttempts})");
            // 1) cancel a world selector (Assign / routes)
            if (mi != null)
            {
                try { if (mi.ObjectSelector != null && mi.ObjectSelector.IsOpen) mi.ObjectSelector.CloseAndCancel(); } catch (Exception e) { LoggerInstance.Warning($"Object selector cancel failed: {e.Message}"); }
                try { if (mi.TransitEntitySelector != null && mi.TransitEntitySelector.IsOpen) mi.TransitEntitySelector.CloseAndCancel(); } catch (Exception e) { LoggerInstance.Warning($"Route selector cancel failed: {e.Message}"); }
            }
            if (cb == null) return;
            // 2) the normal close, which also closes the management interface
            try { cb.Close(); } catch (Exception e) { LoggerInstance.Warning($"Clipboard close failed: {e.Message}"); }
            // 3) from the second attempt on, force it: close the interface, run the close handler, clear the flags
            if (_rescueAttempts >= 2 && (cb.IsOpen || cb.StatePreserved))
            {
                try { mi?.Close(false); } catch (Exception e) { LoggerInstance.Warning($"Interface close failed: {e.Message}"); }
                try { cb.OnClose(); } catch (Exception e) { LoggerInstance.Warning($"Clipboard close handler failed: {e.Message}"); }
                try { cb._IsOpen_k__BackingField = false; cb._StatePreserved_k__BackingField = false; } catch { }
                ReleaseClipboardStates(cb, mi);
                _checkAfterRescueAt = now + 1f;
            }
        }

        float _checkAfterRescueAt = -1f;
        bool _wasEquipped;

        // The clipboard and its selectors are states pushed onto a state stack, and the clipboard's screen onto the UI
        // screen stack. Clearing the open flags alone left them there, so the clipboard wouldn't open again.
        void ReleaseClipboardStates(Il2CppScheduleOne.Tools.ManagementClipboard cb, Il2CppScheduleOne.Management.ManagementInterface mi)
        {
            PopState(cb?.State, "clipboard");
            PopState(mi?.ObjectSelector?.State, "object selector");
            PopState(mi?.TransitEntitySelector?.State, "route selector");
            try
            {
                var sm = Il2CppScheduleOne.DevUtilities.PersistentSingleton<Il2CppScheduleOne.UIScreenManager>.Instance;
                if (sm != null && mi?.UIScreen != null && sm.IsScreenInStack(mi.UIScreen)) { sm.RemoveScreen(mi.UIScreen); LoggerInstance.Msg("Removed the clipboard screen from the UI stack"); }
            }
            catch (Exception e) { LoggerInstance.Warning($"UI screen release failed: {e.Message}"); }
        }

        void PopState(Il2CppScheduleOne.State.MonoState state, string label)
        {
            if (state == null) return;
            try
            {
                var parent = state._defaultParent;
                if (parent == null || !InStack(parent, state)) return;
                parent.Remove(state.Cast<Il2CppScheduleOne.State.IState>());
                LoggerInstance.Msg($"Removed the {label} state from '{parent.name}' (still there: {InStack(parent, state)})");
            }
            catch (Exception e) { LoggerInstance.Warning($"Releasing the {label} state failed: {e.Message}"); }
        }

        static bool InStack(Il2CppScheduleOne.State.MonoStateMachine parent, Il2CppScheduleOne.State.MonoState state)
        {
            var stack = parent.Stack;
            for (int i = 0; stack != null && i < stack.Count; i++)
                if (stack[i] != null && stack[i].Pointer == state.Pointer) return true;
            return false;
        }

        // Diagnostics: one line a second after a forced close, and each time the clipboard is picked up again.
        void ClipboardDiagnostics()
        {
            var cb = Il2CppScheduleOne.DevUtilities.Singleton<Il2CppScheduleOne.Tools.ManagementClipboard>.Instance;
            if (cb == null) return;
            bool equipped = cb.IsEquipped;
            bool due = _checkAfterRescueAt > 0 && Time.unscaledTime >= _checkAfterRescueAt;
            if (equipped && !_wasEquipped && _rescueAttempts == 0 && _rescued) { due = true; _rescued = false; }
            _wasEquipped = equipped;
            if (!due) return;
            if (_checkAfterRescueAt > 0) { _checkAfterRescueAt = -1f; _rescued = true; }
            var mi = Il2CppScheduleOne.DevUtilities.Singleton<Il2CppScheduleOne.Management.ManagementInterface>.Instance;
            string s = $"Clipboard state: open={cb.IsOpen}, preserved={cb.StatePreserved}, equipped={equipped}, lerping={cb.lerpRoutine != null}";
            try
            {
                var st = cb.State; var p = st?._defaultParent;
                s += $", state active={st?.IsActive}, in stack={(p != null && InStack(p, st))}, top={p?.Peek()?.name}";
            }
            catch (Exception e) { s += $", state ? ({e.Message})"; }
            try
            {
                var sm = Il2CppScheduleOne.DevUtilities.PersistentSingleton<Il2CppScheduleOne.UIScreenManager>.Instance;
                s += $", screen in stack={(sm != null && mi?.UIScreen != null && sm.IsScreenInStack(mi.UIScreen))}, top screen={sm?.TopScreen?.name}";
                var cam = Il2CppScheduleOne.DevUtilities.PlayerSingleton<Il2CppScheduleOne.PlayerScripts.PlayerCamera>.Instance;
                s += $", camera UI holds={cam?.ActiveUIElementCount}";
            }
            catch (Exception e) { s += $", ui ? ({e.Message})"; }
            LoggerInstance.Msg(s);
        }
        bool _rescued;

        /// <summary>
        /// The handler clipboard's route list has a fixed number of rows built into the game's UI (5). Clone the last
        /// row to reach the route limit.
        /// </summary>
        void Extend(RouteListFieldUI ui)
        {
            int max = Math.Max(1, _maxRoutes.Value);
            {
                var ptr = ui.Pointer;
                var entries = ui.RouteEntries;
                if (entries == null || entries.Length == 0) { _extended.Add(ptr); return; }
                if (entries.Length >= max) { _extended.Add(ptr); return; }

                var list = new List<RouteEntryUI>();
                for (int i = 0; i < entries.Length; i++) list.Add(entries[i]);
                var last = entries[entries.Length - 1];
                int insertAt = last.transform.GetSiblingIndex() + 1;
                while (list.Count < max)
                {
                    var go = UnityEngine.Object.Instantiate(last.gameObject, last.transform.parent);
                    go.name = last.gameObject.name + "_extra" + list.Count;
                    go.transform.SetSiblingIndex(insertAt++);
                    var entry = go.GetComponent<RouteEntryUI>();
                    if (entry == null) { UnityEngine.Object.Destroy(go); break; }
                    entry.ClearRoute();
                    // The game wires each row's delete button to the list when the panel starts; do that for ours.
                    var owner = ui; var row = entry;
                    entry.onDeleteClicked.RemoveAllListeners();
                    entry.onDeleteClicked.AddListener(DelegateSupport.ConvertDelegate<UnityAction>(new Action(() =>
                    {
                        try { owner.EntryDeleteClicked(row); } catch (Exception e) { Log.Error($"Route delete failed: {e.Message}"); }
                    })));
                    list.Add(entry);
                }
                ui.RouteEntries = new Il2CppReferenceArray<RouteEntryUI>(list.ToArray());
                _extended.Add(ptr);
                _extendedPanels.Add(ui);
                HookAddButton(ui);
                try { FitRows(ui, list, entries.Length); }
                catch (Exception e) { Log.Warning($"Route panel resize failed: {e.Message}"); }

                // Redraw with the current routes so the new row shows the right one (or stays empty).
                try
                {
                    var fields = ui.Fields;
                    if (fields != null && fields.Count > 0 && fields[0] != null) ui.Refresh(fields[0].Routes);
                }
                catch (Exception e) { Log.Warning($"Route panel refresh failed: {e.Message}"); }
                Log.Msg($"Route panel: {entries.Length} -> {list.Count} rows");
            }
        }

        /// <summary>
        /// The game's own refresh of the route list only knows about its original rows, so for panels we extended the
        /// mod decides what's shown: exactly one row per route (each showing its route), and "+ Add New" only while
        /// there's room, placed after the rows. Only acts when something is out of step.
        /// </summary>
        void SyncPanels()
        {
            foreach (var ui in _extendedPanels) SyncPanel(ui);
        }

        // "+ Add New" doesn't change the handler's route list straight away (it goes through the game's replication
        // first), so the mod reacts to the click itself: it shows the next row at once and holds that for a moment
        // until the real route arrives (or gives up and follows the real list).
        readonly Dictionary<IntPtr, (int count, float until)> _pendingAdd = new();
        readonly HashSet<IntPtr> _clickHooked = new();

        void HookAddButton(RouteListFieldUI ui)
        {
            if (ui == null || ui.AddButton == null || !_clickHooked.Add(ui.Pointer)) return;
            var owner = ui;
            ui.AddButton.onClick.AddListener(DelegateSupport.ConvertDelegate<UnityAction>(new Action(() =>
            {
                try
                {
                    var fields = owner.Fields;
                    var rows = owner.RouteEntries;
                    if (fields == null || fields.Count != 1 || fields[0] == null || rows == null) return;
                    int count = fields[0].Routes != null ? fields[0].Routes.Count : 0;
                    int max = Math.Min(fields[0].MaxRoutes, rows.Length);
                    if (count >= max) return;
                    _pendingAdd[owner.Pointer] = (count + 1, Time.unscaledTime + 1.5f);
                    SyncPanel(owner);
                }
                catch (Exception e) { Log.Warning($"Add click handling failed: {e.Message}"); }
            })));
        }

        void SyncPanel(RouteListFieldUI ui)
        {
            {
                if (ui == null || !ui.gameObject.activeInHierarchy) return;
                var fields = ui.Fields;
                if (fields == null || fields.Count != 1 || fields[0] == null) return; // multi-edit: leave to the game
                var field = fields[0];
                var routes = field.Routes;
                int actual = routes != null ? routes.Count : 0;
                var rows = ui.RouteEntries;
                if (rows == null || rows.Length == 0) return;

                // While an Add click is waiting for the game, show one more row than the list has.
                int count = actual;
                if (_pendingAdd.TryGetValue(ui.Pointer, out var pend))
                {
                    if (actual >= pend.count || Time.unscaledTime > pend.until) _pendingAdd.Remove(ui.Pointer);
                    else count = Math.Min(pend.count, rows.Length);
                }

                bool changed = false;
                for (int i = 0; i < rows.Length; i++)
                {
                    var row = rows[i];
                    if (row == null) continue;
                    bool want = i < count;
                    if (row.gameObject.activeSelf != want) { row.gameObject.SetActive(want); changed = true; }
                    if (want && i < actual)
                    {
                        var route = routes[i];
                        var shown = row.AssignedRoute;
                        if (route != null && (shown == null || shown.Pointer != route.Pointer)) { row.AssignRoute(route); changed = true; }
                    }
                    else if (want && row.AssignedRoute != null) { row.ClearRoute(); changed = true; } // the pending new row: empty
                }

                var add = ui.AddButton;
                if (add != null)
                {
                    bool wantAdd = count < Math.Min(field.MaxRoutes, rows.Length);
                    if (add.gameObject.activeSelf != wantAdd) { add.gameObject.SetActive(wantAdd); changed = true; }
                    var lastRow = rows[rows.Length - 1];
                    if (lastRow != null && add.transform.parent == lastRow.transform.parent &&
                        add.transform.GetSiblingIndex() < lastRow.transform.GetSiblingIndex())
                    {
                        add.transform.SetSiblingIndex(lastRow.transform.GetSiblingIndex());
                        changed = true;
                    }
                }

                if (changed)
                {
                    var parent = rows[0].transform.parent?.TryCast<RectTransform>();
                    if (parent != null) UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(parent);
                }
            }
        }

        static bool _loggedLayout;

        /// <summary>
        /// The panel was laid out for the game's row count; an extra row pushes the "+ Add New" button under the bottom
        /// edge of the clipboard. Shrink the rows (and the gaps between them) so all rows take the space the original
        /// rows did, which puts the button back where it was.
        /// </summary>
        static void FitRows(RouteListFieldUI ui, List<RouteEntryUI> rows, int originalCount)
        {
            if (rows.Count <= originalCount || originalCount <= 0) return;
            var parent = rows[0].transform.parent as RectTransform ?? rows[0].transform.parent?.TryCast<RectTransform>();
            var layout = parent != null ? parent.GetComponent<UnityEngine.UI.VerticalLayoutGroup>() : null;
            var firstRt = rows[0].GetComponent<RectTransform>();
            if (firstRt == null) return;

            float rowH = firstRt.rect.height;
            float gap = layout != null ? layout.spacing : 0f;

            if (!_loggedLayout)
            {
                _loggedLayout = true;
                var addRt = ui.AddButton != null ? ui.AddButton.GetComponent<RectTransform>() : null;
                Log.Msg($"Route panel layout: rows under '{parent?.name}' (layout group: {(layout != null ? "vertical" : "none")}, " +
                        $"spacing {gap:F1}, controls height {(layout != null && layout.childControlHeight)}), row height {rowH:F1}, " +
                        $"add button under '{(addRt != null ? addRt.parent?.name : "?")}' height {(addRt != null ? addRt.rect.height : 0):F1}");
            }
            if (layout == null || rowH <= 0) return; // rows aren't stacked by a layout group: leave them alone

            float total = originalCount * rowH + (originalCount - 1) * gap;
            float newGap = gap * 0.4f;
            float newH = (total - (rows.Count - 1) * newGap) / rows.Count;
            if (newH < rowH * 0.6f) newH = rowH * 0.6f; // don't squash rows unreadably

            layout.spacing = newGap;
            foreach (var row in rows)
            {
                var rt = row.GetComponent<RectTransform>();
                if (rt == null) continue;
                var le = row.GetComponent<UnityEngine.UI.LayoutElement>() ?? row.gameObject.AddComponent<UnityEngine.UI.LayoutElement>();
                le.minHeight = newH;
                le.preferredHeight = newH;
                rt.sizeDelta = new Vector2(rt.sizeDelta.x, newH);
            }
            if (parent != null) UnityEngine.UI.LayoutRebuilder.ForceRebuildLayoutImmediate(parent);
            Log.Msg($"Route panel: rows resized {rowH:F1} -> {newH:F1}, spacing {gap:F1} -> {newGap:F1}");
        }
    }
}
