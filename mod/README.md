# mod

Standalone *Cult of the Lamb* local co-op mod for up to four players, with or
without Steam Remote Play Together. No BepInEx is used: Doorstop loads
`RemotePlayEnhanced/Bootstrap.dll`, which creates the mod component after the
first scene loads.

## Installation

Extract the release zip into the game folder:

```
Cult of the Lamb/
  winhttp.dll                 Doorstop 4.5 proxy (LGPL-2.1)
  doorstop_config.ini         targetAssembly=RemotePlayEnhanced\Bootstrap.dll
  RemotePlayEnhanced/
    Bootstrap.dll
    RemotePlayEnhanced.dll
    0Harmony.dll              original Harmony 2
    config.cfg
    capabilities.json
    RemotePlayEnhanced.log
```

The first launch creates `config.cfg` with defaults. The desktop app can write
the same file and reinstall the bundle.

If BepInEx is already installed, the app offers **Back up and replace** on the
first install attempt: it renames the old `winhttp.dll` and
`doorstop_config.ini` to `*.rpe-backup-<timestamp>` before installing this
loader. For a manual install, do the same rename first — two Doorstop proxies
cannot occupy the same `winhttp.dll`.

This build does **not** load BepInEx plugins, so Thunderstore mods that depend
on BepInEx will not work alongside it.

## Milestones 4–8 + standalone loader (current)

### Four players

The two-player cap is a single allocation inside `CoopManager`'s static
constructor:

```csharp
AllPlayerGameObjects = new GameObject[2];
```

Everything downstream indexes that array. The mod deliberately does **not**
resize it during assembly load: some game initialisation paths expect the
vanilla two-player array until a co-op session exists. Once `CoopActive` is
true, the mod replaces it with one sized for four slots, then calls the game's
own `HandleCoopCreation` routine once after the capacity increase and again
when a controller connects. That routine walks the
unclaimed slots, checks the matching Rewired player for joysticks and spawns a
guest per controller. It exists in the shipped assembly but has no callers, so
the pause-menu flow cannot reach it on its own.

The first guest is still added through the pause menu (the vanilla assign-input
flow); guests 3 and 4 hot-join automatically. The active count is therefore
whatever controllers are connected: `HandleCoopCreation` only fills a slot whose
Rewired player has a joystick, and vanilla `PlayerFarming.Update` removes a guest
when its controller disconnects. There is no player-count setting.

All art and animation come from the existing player prefab; the game assigns
the Goat skin to every guest because `PlayerFarming.isLamb` is false.

### Dynamic split screen

While players are close the game keeps its normal single camera. When the
maximum pairwise spread crosses `SplitDistance`, the director picks a layout:

- **2 viewports** when the players form two clusters that each fit a half;
  vertical or horizontal depending on which way the clusters separate.
- **3 viewports** for three spread players: one full-height half plus two
  right-hand quadrants.
- **4 viewports** (quadrants) when every player is far enough apart.

It falls back to one view when the spread drops below `MergeDistance`, so the
view does not flap at the threshold. Viewport rects and orthographic size are
interpolated over `TransitionMs`.

The main camera stays the only object tagged `MainCamera`; up to three
additional untagged cameras are created from its settings. While split, the
game's `CameraFollowTarget` is disabled and all cameras are driven from the
mod's `LateUpdate`. On merge, the original rect is restored and `ForceSnapTo`
hands the current position back before the follower is re-enabled.
Conversations (`IN_CONVERSATION`), menus (`GameManager.InMenu`) and having
fewer than two active players all force the merged view.

The split-screen decision logic (`SplitScreenMath.cs`) is pure and unit-tested;
the Unity layer only converts positions and applies the plan.

### Privacy: no crash or analytics uploads

The loader disables Unity Crash Reporting (`enableCaptureExceptions = false`,
`logBufferSize = 0`), legacy Unity Analytics (`enabled = false`,
`initializeOnStartup = false`, `deviceStatsEnabled = false`,
`limitUserTracking = true`) and UGS analytics (`ugsAnalyticsEnabled = false`)
before the first scene. At gameplay start it also no-ops the Unity Analytics,
UGS Analytics and UGS Core telemetry send methods through Harmony, and
reasserts the settings every five seconds.

This affects uploads only. `Player.log`, `bootstrap.log`,
`RemotePlayEnhanced.log`, `capabilities.json` and Unity's local crash folder
are kept on disk. There is no GameAnalytics, Sentry or Bugsnag SDK in this
build.

### Startup intro skip

`IntroSkipFeature` skips the splash chain automatically as soon as
`LoadMainMenu` exists. It stops the splash coroutine, hides the logo and
controller screens, stops the Devolver video and starts the game's own
`MMTransition.Play(..., "Main Menu", ...)` path. The feature is always enabled
and has no config key.

It deliberately leaves `MainMenuController` alone. That controller owns the
normal "Press Any Button to Start" gate; stopping its coroutine left the menu
visible but unable to advance.

### Local follower interaction

Follower conversations use `MMConversation.Play` and `ConversationManager`.
`MMConversation.Play` sets `ControlCamera`, and the conversation path calls
`CameraSetConversationMode(true)`, shows the letterbox and lets the split
director merge. The follower command wheel and summary are also covered.

In co-op the mod restores time and the camera offset, keeps split screen alive,
and repositions the conversation wheel, interaction wheel and summary above the
interacting player. They are clamped to that player's split-screen viewport when
split screen is active. Original positions and scales are restored on close.

### Dialogue no-freeze

Vanilla freezes every player through two paths, both taking a
`shouldPlayerBeInactive` flag as their first argument:

- `GameManager.OnConversationNew` → `PlayerFarming.SetInactive` on every player
- `CoopManager.OnConversationNew` → `SetStateForAllPlayers(Inactive, ...)`

Harmony prefixes clear that flag for ordinary conversations **only while
co-op is active**. Solo play keeps the vanilla conversation lock. The
`OnConversationEnd` handlers are deliberately not patched: their flag is what
calls `SetStateForAllPlayers(0, 0, null)` to release the interaction state.

Scripted conversations keep their original lock. They are recognised from the
conversation itself: a letterbox already on screen, or any line whose
`SetZoom` flag is set. Barks are ignored entirely.

For ordinary conversations, the mod anchors on the first non-player speaker
seen (falling back to the player's position when the conversation began) and
calls `MMConversation.Close` once the player moves beyond `ExitRadius`.
`DialogueRules.cs` holds the distance/exception policy and is unit-tested.

### Bulk tithes

Pressing the configured key (default `T`) collects from every active follower
within `TitheRadius` of the main player. It does not require the
`Possessions_ExtortTithes` doctrine and does not use the interaction menu.

Vanilla pays through `interaction_FollowerInteraction.ExtortMoneyRoutine`, which
spawns 3–6 pickups whose callback adds
`InventoryItem.ITEM_TYPE.BLACK_GOLD`. The bulk path marks
`FollowerBrainStats.PaidTithes` only after `Inventory.AddItem` succeeds, pays the
same 3–6 black gold, and spawns one black-gold visual per follower when
`ResourceCustomTarget.Create` resolves. Already-paid followers are skipped; the
game resets the flag daily. A cooldown (default 2 s) stops key spam, and menus,
conversations and letterboxed cutscenes are ignored.

`BulkTitheRules.cs` holds the radius and cooldown policy and is unit-tested.

### Co-op land purchases

Buying land plays a fixed reveal: `Interaction_PurchaseLand` sets the buyer's
state, `GiveResources` calls `GameManager.OnConversationNew(1, 1, null)` — which
sets **every** player inactive — and `UnlockSequenceIE` moves the camera to the
plot, fades to black, teleports every player onto it and plays the built
conversation before charging the resources.

The mod keeps the cinematic and scopes the freeze:

- a `Priority.First` prefix on `OnConversationNew` clears the
  `SetPlayerInactive` flag and calls `SetInactive()` on the buyer only (skipped
  for letterboxed starts, so another player's cinematic keeps its lock);
- `SetStateForAllPlayers(13)` is blocked while the purchase runs;
- `SplitScreenFeature.CinematicHold` makes the director merge for the reveal, so
  the game camera owns the whole screen instead of one pane;
- a second purchase is refused while one is in flight;
- the sequence ends when the unlock coroutine's `MoveNext` returns false. Three
  seconds later, if a player is still in state 13 or 49 and no conversation is
  playing, the mod calls `SetStateForAllPlayers(0, false, null)` and logs it. A
  60 s watchdog covers a coroutine that never finishes.

The nested coroutine type is found by its `<UnlockSequenceIE>` prefix rather than
the compiler's numeric suffix, and state 49 is the "purchase is real" marker; if
either convention changes, the feature reports `unavailable` and does nothing.

### In-game mod settings

The pause menu gains a `MOD SETTINGS` entry directly below the vanilla Settings
button. It opens a page with four tabs — Co-op, Camera, Dialogue, Tithes — built
from the pause menu's own cloned buttons, so it uses the game's font, spacing and
selectables. It is the only settings screen: the installer app no longer edits
the config.

- Co-op: auto hot-join, dynamic split screen, dialogue no-freeze, bulk tithes,
  co-op land purchases, and `RESET ALL TO DEFAULTS`.
- Camera: merge and split distance, transition, layout dwell, padding, max split
  size.
- Dialogue: walk-away exit radius.
- Tithes: radius, cooldown, collect key.
- Cheats: **Everything is free**. While it is on, buildings, upgrades, crown
  abilities, rituals, shop stock and meal menus cost nothing, and resources are
  never deducted for anything -- food, fuel and quest deposits included. It is
  off by default.

Confirm on the tab row cycles to the next tab; every other row toggles a feature
or steps a value through presets that wrap, and each change is written to
`config.cfg` immediately.

Cancel closes the page rather than the pause menu. The feature is off when
`[Features] InGameSettings` is false, and it disables itself if the pause menu
fields it needs are missing.

### Local build note

`RemotePlayEnhanced.dll` is deployed by the desktop app from its bundled copy in
`app/src-tauri/resources/bundle/RemotePlayEnhanced/`. A Release build copies
itself there automatically; the game folder copy still has to be refreshed, or
the app's *Install / repair* will put the older bundle back.

Incremental builds can decide nothing changed and leave a stale assembly in
place. The startup log line carries a build id, so check that it changed:

```
Remote Play Enhanced 0.4.0 loading from ... (build 319b855d)
```

`dotnet build mod/RemotePlayEnhanced.csproj -c Release -t:Rebuild` always
recompiles.

### Pause menu

While the escape menu is open nothing in the game moves: `PauseMenuState` pins
`Time.timeScale` to 0 through the property's setter (so any later writer in the
same frame also becomes 0), restores the previous value afterwards, skips
`PlayerFarming.Update`, stops the follower-UI patch from forcing time back to 1,
and gates the mod's own key and timer actions such as bulk tithes and auto
hot-join. The check reads the live menu object rather than a flag, so a menu
closed by any path releases everything.

### Standalone loader

`Bootstrap.dll` implements both Doorstop entry points:

- `Doorstop.Entrypoint.Start` for Doorstop 4.5;
- `Doorstop.Loader.Main` as a legacy Doorstop 3 entry point.

It installs an `AssemblyResolve` handler so the mod, Harmony and any future
dependency load from the mod folder, then waits for
`RuntimeInitializeOnLoadMethod(AfterSceneLoad)` before creating the
`RemotePlayEnhanced` GameObject. A `bootstrap.log` records each step.

The mod itself is a plain `MonoBehaviour`. Feature code is unchanged; it uses a
small local logger and cfg reader instead of a loader framework.

No game assembly is referenced: every game type is resolved by name at runtime.
Unity reference assemblies come from the public `UnityEngine.Modules` NuGet
package, so CI still needs no copyrighted DLLs. If a game update renames a
target, the feature degrades and says so in `capabilities.json` instead of
failing startup.

Known limits:

- the bundled Doorstop proxy is Windows x64; Linux and macOS are not packaged;
- no Thunderstore/BepInEx plugin compatibility — those mods need BepInEx;
- bulk tithes is a keyboard shortcut on the host; remote gamepad players use the
  vanilla Extort interaction when the doctrine is available;
- scripted-conversation detection is conservative: a zoomed follower chat keeps
  the vanilla lock rather than risk breaking a cutscene;
- auto-exit tracks the main player; if a guest could start a conversation in a
  future build, the anchor logic would need to follow that guest;
- the vanilla health HUD only has two heart groups, so guests 3 and 4 share the
  second group until the HUD is cloned per player (`per-player-hud` in the
  capability report);
- clone cameras copy the camera component but not post-processing components,
  so colour grading may differ in split viewports;
- clone cameras are not clamped by `CameraLimiter` yet, so edges may show
  outside the room;
- `Camera.main` keeps viewport 0's rect, so mouse-to-world aim is only exact
  there; gamepad players are unaffected.

## Settings

Written to `RemotePlayEnhanced/config.cfg`, and settable by the Tauri app:

| Section | Key | Meaning |
|---|---|---|
| Features | `AutoHotJoin` | fill free slots when extra gamepads connect |
| Features | `DynamicSplitScreen` | split/merge by player spread |
| Features | `DialogueNoFreeze` | movement during conversations |
| Features | `BulkTithes` | collect every follower in range |
| Features | `CoopLandPurchase` | co-op-safe land unlock (default on) |
| Features | `InGameSettings` | MOD SETTINGS entry in the pause menu (default on) |
| Camera | `MergeDistance` / `SplitDistance` | hysteresis thresholds |
| Camera | `TransitionMs` | viewport blend time (default 250) |
| Camera | `StateDwellMs` | minimum time between split layouts (default 500) |
| Camera | `Padding` | world units kept around a cluster |
| Camera | `MaxSplitSize` | largest orthographic half-height per viewport |
| Dialogue | `ExitRadius` | walk-away distance that ends a conversation |
| Tithes | `Radius` | collection radius |
| Tithes | `Key` | bulk-collection key (default `T`) |
| Tithes | `Cooldown` | seconds between bulk collections (default 2) |

`SplitDistance` must exceed `MergeDistance`; that is the hysteresis that stops
the view flapping at the boundary. If the configured values violate that, the
mod clamps `SplitDistance` at startup and the log records a warning.

A feature switched off is not installed at startup (split screen, dialogue
patches and tithe resolution all check the cfg in `Awake`).

## Capability report

`RemotePlayEnhanced/capabilities.json` is rewritten on every start. Each feature
is `active`, `degraded` or `unavailable`, with the reason, so the desktop app
can show what actually works on the installed game version. The report also
records `unityVersion`, `assemblyVersion` and `knownBuild`; the last is false
when the game is not the verified 2022.3.62f2 build, in which case the mod logs
a warning and tries every target best-effort.

## COTLMP

COTLMP is a BepInEx plugin, so it cannot be loaded by this standalone build. If
a `BepInEx/plugins/COTLMP/` or `COTLMP/` folder is present, the mod logs a
warning and keeps co-op patches disabled.

## Building

```bash
dotnet build mod/RemotePlayEnhanced.csproj -c Release
dotnet build mod/bootstrap/RemotePlayEnhanced.Bootstrap.csproj -c Release
```

The mod build copies `0Harmony.dll` from the `Lib.Harmony` package. The app's
release workflow assembles `winhttp.dll`, `doorstop_config.ini` and the three
DLLs into the standalone bundle.

### Split camera and area culling

While split screen or a local dialogue is active, the mod suppresses the
game's own `GameManager` camera zoom calls, which otherwise fight the viewport
director. `BaseBiomeAreaCulling` only tracks `Camera.main`; in split screen the
mod stops it from deactivating areas and forces the room's cullable areas
active, so the second player can see and interact with objects outside the
first player's view.

### Boss areas

Boss rooms and boss encounters stay on one merged camera. The split director
detects `UIBossHUD`, miniboss managers and boss-intro managers, merges while
one is active, and resumes ordinary split behavior when the boss area ends.
