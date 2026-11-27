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
        float _nextTick;

        public override void OnInitializeMelon()
        {
            Log = LoggerInstance;
            var cat = MelonPreferences.CreateCategory("LogisticsTweaks", "Logistics Tweaks");
            _maxRoutes = cat.CreateEntry("HandlerMaxRoutes", 6, "Handler max routes", "Transit routes per handler (game default 5).");
            _extraEmployees = cat.CreateEntry("ExtraEmployeesAtDockProperties", 1, "Extra employees at dock properties",
                "Extra employee capacity for every property that has a loading dock.");
            var built = File.GetLastWriteTime(typeof(Mod).Assembly.Location);
            Log.Msg($"Build from {built:yyyy-MM-dd HH:mm}. Handler routes: {_maxRoutes.Value}, extra employees at dock properties: {_extraEmployees.Value}");
        }

        // Searching the whole scene for objects is expensive here, so searches are rare:
        //  - handlers / properties: a few passes after a scene loads (2 s, 6 s, 15 s), then every 10 s
        //  - route panels: searched every 10 s; the 0.5 s check only looks at panels already found
        float _sceneLoadedAt = -100f;
        float _nextSlowPass;
        float _nextPanelSearch;
        int _burstIndex;
        static readonly float[] Burst = { 2f, 6f, 15f };

        public override void OnSceneWasInitialized(int buildIndex, string sceneName)
        {
            _sceneLoadedAt = Time.unscaledTime;
            _burstIndex = 0;
            _nextPanelSearch = 0f;
        }

        public override void OnUpdate()
        {
            float now = Time.unscaledTime;
            if (now < _nextTick) return;
            _nextTick = now + 0.5f;

            bool burstDue = _burstIndex < Burst.Length && now - _sceneLoadedAt >= Burst[_burstIndex];
            if (burstDue || now >= _nextSlowPass)
            {
                if (burstDue) _burstIndex++;
                _nextSlowPass = now + 10f;
                Step("Handler routes", RaiseHandlerRoutes);
                Step("Employee capacity", RaiseEmployeeCapacity);
            }
            if (now >= _nextPanelSearch)
            {
                _nextPanelSearch = now + (_extended.Count > 0 ? 60f : 10f); // once the panel is done, rarely
                Step("Route panel search", FindRoutePanels);
            }
            Step("Route panel", ExtendRoutePanels);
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
            foreach (var p in UnityEngine.Object.FindObjectsOfType<Packager>(true))
            {
                var routes = p?.configuration?.Routes;
                if (routes == null || routes.MaxRoutes >= max) continue;
                routes.MaxRoutes = max;
                changed++;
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
            foreach (var prop in UnityEngine.Object.FindObjectsOfType<Il2CppScheduleOne.Property.Property>(true))
            {
                if (prop == null) continue;
                var docks = prop.LoadingDocks;
                if (docks == null || docks.Length == 0) continue;
                if (_capacitySet.TryGetValue(prop.Pointer, out var set) && prop.EmployeeCapacity == set) continue;
                int before = prop.EmployeeCapacity;
                prop.EmployeeCapacity = before + extra;
                _capacitySet[prop.Pointer] = prop.EmployeeCapacity;
                Log.Msg($"{SafeName(prop)}: employee capacity {before} -> {prop.EmployeeCapacity} (has {docks.Length} loading dock(s))");
            }
        }

        static string SafeName(Il2CppScheduleOne.Property.Property p)
        {
            try { return string.IsNullOrEmpty(p.PropertyName) ? p.name : p.PropertyName; } catch { return p.name; }
        }

        // ---------------------------------------------------------------- route panel: extra rows

        readonly HashSet<IntPtr> _activeLastTick = new();
        readonly HashSet<IntPtr> _extended = new();
        readonly List<RouteListFieldUI> _panels = new();

        /// <summary>The rare part: search the scene for route panels not yet extended.</summary>
        void FindRoutePanels()
        {
            _panels.RemoveAll(p => p == null);
            foreach (var ui in UnityEngine.Object.FindObjectsOfType<RouteListFieldUI>(true))
            {
                if (ui == null || _extended.Contains(ui.Pointer)) continue;
                bool known = false;
                foreach (var p in _panels) if (p.Pointer == ui.Pointer) { known = true; break; }
                if (!known) _panels.Add(ui);
            }
        }

        /// <summary>
        /// The handler clipboard's route list has a fixed number of rows built into the game's UI (5). Clone the last
        /// row to reach the route limit. Done only after the panel has been open for at least one check, so the game's
        /// own setup of the panel (which wires up its rows) has already run.
        /// </summary>
        void ExtendRoutePanels()
        {
            int max = Math.Max(1, _maxRoutes.Value);
            _panels.RemoveAll(p => p == null || _extended.Contains(p.Pointer));
            if (_panels.Count == 0) return;
            foreach (var ui in _panels.ToArray()) // only panels already found (cheap)
            {
                if (ui == null) { _panels.Remove(ui); continue; }
                var ptr = ui.Pointer;
                if (_extended.Contains(ptr)) continue;
                if (!ui.gameObject.activeInHierarchy) { _activeLastTick.Remove(ptr); continue; }
                if (_activeLastTick.Add(ptr)) continue; // first time seen open: wait one more check

                var entries = ui.RouteEntries;
                if (entries == null || entries.Length == 0) { _extended.Add(ptr); continue; }
                if (entries.Length >= max) { _extended.Add(ptr); continue; }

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
    }
}
