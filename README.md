# Logistics Tweaks (Schedule I, MelonLoader)

Small logistics changes for Schedule I, mainly to make room for couriers
([schedule1_couriers](https://github.com/jwilmarth/schedule1_couriers)):

- **Handlers get 6 transit routes instead of 5.** The handler clipboard's route list gets a sixth row.
- **+1 employee capacity at every property with a loading dock.**
- **Handlers never load into store delivery vans.** While a delivery is active, every slot in the van gets an empty
  whitelist (the same filter you can set on your own vehicles), so a "storage -> dock" route only loads your own vehicles (where slot filters control what goes out).
  Unloading the van works as normal.
- **Clipboard rescue:** getting into a vehicle with the clipboard open (also mid-"Assign") left it stuck on screen and
  unusable; the mod closes it properly.

Both numbers are configurable in `UserData\MelonPreferences.cfg`:

```ini
[LogisticsTweaks]
HandlerMaxRoutes = 6
ExtraEmployeesAtDockProperties = 1
NoLoadingIntoDeliveryVans = true
```

## How it works

- Each handler's route list has its own `MaxRoutes` field (game default 5); the mod raises it.
- Each property has an `EmployeeCapacity`; the mod adds the extra amount for properties whose `LoadingDocks` list isn't empty.
- The clipboard creates a fresh handler panel each time it opens (`ManagementInterface.loadedPanel`); the mod checks that every frame (one property read) and, two frames after a handler panel appears, clones the last route row, wires its delete button and resizes the rows so six fit the space of five.
- The game's own refresh only knows its 5 rows, so for extended panels the mod shows one row per route and shows "+ Add New" only while there's room. It reacts to the Add click immediately, because the route list itself only updates after the game's replication step.
- **No Harmony hooks into game functions.** Everything is applied from the mod's own update: a few passes after a scene
  loads (handlers are reached through each property's employee list), then a cheap pass every 10 s for new handlers. (A hook puts .NET code inside the
  game's call, and an internal game error inside a hooked function makes the game abort.)
- Delivery vans: every half second the mod reads the game's active deliveries; two seconds after a van becomes active
  (so the game has filled it), each slot of its storage gets an empty whitelist, removed when the delivery ends.
- The log reports what was changed and how long each check takes (`[timing]` lines).

## Important: employees beyond the base limit

The game gives each employee a spot from a fixed list of **employee idle points** per property (one per base-game
slot). The mod adds matching idle points whenever it raises capacity, as soon as a scene loads. Without them, hiring past
the base limit fails inside the game's network handling and ends the session (seen in testing, fixed).

**Don't remove the mod from a save that has more employees at a property than the base game allows.** The game would
have no idle point for the extra employee and would likely fail the same way when loading. Fire the extra employee
first.

## Status

Verified in game (0.4.7f12, single-player, MelonLoader 0.7.3):
- Six route rows in the handler clipboard every time it opens, readable, with "+ Add New" fully clickable and hidden
  when all six are used.
- A sixth route works end to end (source, destination, filter) and the handler performs it.
- Deleting routes, including the sixth row's own delete button.
- Six routes survive save, quit to menu, reload, and a full game restart.
- Hiring one extra employee at properties with a loading dock; the extra employee gets a clear idle spot inside the
  property (checked at the Docks warehouse and the Storage Unit).
- No frame-rate cost.

Not tested: co-op / multiplayer, and the clipboard's multi-edit mode (several handlers selected at once), which the mod
leaves to the game.

## Building

Requirements: .NET SDK 6 or newer, Schedule I with MelonLoader 0.7.x installed and run once (to generate
`MelonLoader\Il2CppAssemblies`).

```bash
dotnet build -c Release
```

The build copies `LogisticsTweaks.dll` into the game's `Mods` folder. If the game is running, the old DLL is moved to
`ModsOld` first; restart the game to load the new one. Set the game folder with
`-p:GameDir="C:\path\to\Schedule I"` if it isn't `D:\SteamLibrary\steamapps\common\Schedule I`.
