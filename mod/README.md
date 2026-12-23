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
Scripted conversations (`IN_CONVERSATION` with letterbox/zoom), global menus
(`GameManager.InMenu`) and having fewer than two active players force the
merged view. Ordinary local conversations and the follower command wheel keep
the split alive; their canvas is rendered through the owning player's camera.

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

### Local player UI

Follower interactions, the follower command wheel, the follower summary and
`MMConversation` are owned by the player who started them, not always the host.
The mod resolves that owner from the interaction/navigator state rather than
`PlayerFarming.Instance`.

- **Per-player screen:** a root `Canvas` that belongs to the UI prefab switches
  to `ScreenSpaceCamera` with the owner's split camera and moves to layer 3;
  every other split camera excludes layer 3. While merged, its original mode
  and layers are restored. The `CanvasScaler` match is temporarily set to
  contain the UI in the pane (width-limited for vertical splits, height-limited
  for horizontal splits), so dialogue and menu panels stay centred and fully
  visible in either layout.
- **Per-player input:** `UINavigatorNew.AllowInputOnlyFromPlayer` is pinned to
  the owner while a local UI is open. The setter is guarded so other players,
  disconnect handlers and stale writes cannot steal or clear it; a per-frame
  repair also fixes direct field writes. Other players can still move and
  interact, but a second player's interaction cannot steal the open UI.
- **No freeze:** only the owner is put into the inactive state while their UI
  is open. The conversation camera offset, conversation mode, letterbox and
  time-scale zeroing are suppressed, and the owner is restored when the UI
  closes. Scripted conversations (letterbox/zoom lines) and global menus keep
  their vanilla full-screen behaviour.
- **Placement fallback:** legacy panels that share a canvas are centred and
  fitted into the owner's viewport, and the `SpeechBubble` tracks the speaker
  clamped to that viewport. Original transforms are restored on close.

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

### Follower level-ups

Vanilla fills `FollowerInfo.Adoration` through `FollowerBrain.AddAdoration`, but
the real level change — resetting adoration, incrementing `XPLevel`, invoking
`OnGivenRewards` and granting the reward items — only happens in
`interaction_FollowerInteraction.LevelUpRoutine`, which needs a player
interaction. Food, the confession booth, sermons and the Loyalty Enforcer's
preaching to other followers therefore leave a full follower stuck until the
player talks to it. `Follower.LevelUpRoutine` is only an animation and does not
change the level or grant rewards.

`FollowerLevelUpFeature` postfixes `FollowerBrain.AddAdoration` and completes the
level-up immediately whenever adoration reaches `MAX_ADORATION`, without
requiring an active follower object or a nearby player. It performs the same
state changes and rewards as the interaction routine: adoration reset, `XPLevel`
increment, reward UI refresh, 20 black gold (or 20 soul rewards once unlocks or
the Death Cat are available), Born to the Rot magma stones, the every-third-level
doctrine stone and the Disciple/Loyalty objectives. A low-frequency sweep also
settles followers that were already sitting at a full bar before the feature
loaded, while a small guard prevents double-processing during the vanilla
player-facing level-up sequence.

`FollowerLevelUpRules.cs` holds the eligibility, reward and doctrine-stone
decisions and is unit-tested.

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
button. It opens a page inside that same pause-menu button column: the vanilla
buttons are hidden while the page is open and clones of the Settings button are
added as rows, so position, font, colours, layout group, CanvasGroup fading and
controller navigation match the rest of the menu.

Rows use native `MMButton` behaviour (onClick, confirm sound and vibration), and
leave `playerFarming` unset so `UINavigatorNew` reads input from whichever player
opened the pause menu. Mouse and controller both work.

### Local menus, interactions and the upgrade tree

- Player-opened menus — Divine Inspiration upgrade tree, cooking/kitchen,
  indoctrination, confirmations, shops and follower menus — stay in the opening
  player's split pane and take input from that player. Only system screens
  (pause, settings, mod settings, main menu, credits, errors) cover the whole
  screen and merge split view.
- Guests can interact with world objects regardless of how far the host is:
  the screen-view check uses the guest's own pane camera, the co-op distance
  penalty is removed, and hold-style interactions read the initiating player's
  input instead of falling back to Player 1.
- On Divine Inspiration, with **Everything is free** on and souls waiting, hold
  primary to collect the souls; the secondary action opens the upgrade screen.
  Legacy saves that had 999 ability points injected by an older build are reset
  once at startup.
- In the upgrade tree, clicking a locked upgrade with enough ability points
  unlocks the missing prerequisite chain (including central branch nodes)
  immediately. With **Everything is free** on, every node is visible and
  selectable, and unlocking one automatically unlocks its prerequisites for
  free. Central Temple upgrades run one cutscene at a time.

- Co-op: auto hot-join, dynamic split screen, dialogue no-freeze, bulk tithes,
  co-op land purchases, and `Reset all to defaults`.
- Camera: merge and split distance, transition, layout dwell, padding, max split
  size.
- Dialogue: walk-away exit radius.
- Tithes: radius, cooldown, collect key.
- Cheats: **Everything is free** and **Instant build and harvest**.

The first row (`Category: ...`) cycles through the five pages on confirm or
click; every other row toggles a feature or steps a value through presets that
wrap, and each change is written to `config.cfg` immediately. `Back` or cancel
closes the page rather than the pause menu. The feature is off when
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

While the escape menu is open nothing in the game moves: `PauseMenuState` writes
`Time.timeScale` to 0 natively each frame, restores the previous value afterwards,
skips `PlayerFarming.Update`, stops the follower-UI patch from forcing time back
to 1, and gates the mod's own key and timer actions such as bulk tithes and auto
hot-join. `Time.timeScale` is an internal call on this build; Harmony prefixes on
its setter break the native write, so the mod never patches it. The check reads
the live menu object rather than a flag, so a menu closed by any path releases
everything.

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
| Features | `FreeEverything` | free mode: no costs, full upgrade tree (default off) |
| Features | `FastActions` | instant build and harvest (default off) |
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
