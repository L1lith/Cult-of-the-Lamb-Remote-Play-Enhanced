# Cult of the Lamb — Remote Play Enhanced

Design decisions and technical plan.
Status: **agreed; game internals verified against the installed build; milestones 3–8 and the standalone loader implemented; release CI in place.**

## 1. What this is

A standalone mod for *Cult of the Lamb* that turns the game's local co-op into a
4-player, dynamic split-screen experience. It supports ordinary couch co-op and
**Steam Remote Play Together** identically, plus a Tauri desktop app that
installs, configures and updates it.

Remote Play Together is only a streaming layer: it delivers each remote player's
input as a virtual gamepad. **There is no network layer and no server in the
mod.** Every player is local from the game's point of view, so couch co-op and
Remote Play Together take the exact same code path.

Both local co-op and Remote Play Together use four players as the supported limit.

## 2. Decisions

| # | Decision | Choice |
|---|---|---|
| 1 | Multiplayer source | Fusion of built-in co-op and COTLMP behaviour, **local only** |
| 2 | COTLMP | Behavioural reference only. **Never loaded alongside this mod** |
| 3 | Player count | Up to 4, filled dynamically from connected controllers |
| 4 | Extra players | Guests — share the host's cult, no own followers, not persisted separately |
| 5 | Camera | **True dynamic split screen** (not zoom-to-fit) |
| 6 | Dialogue | **No movement freeze at all**; auto-exit if the talking player walks away |
| 7 | Tithes | Always available, no doctrine gate, radius-based |
| 8 | Version support | Attempt install on any game version; degrade, never crash |
| 9 | Builds | GitHub Actions produces releases; local build for testing |
| 10 | Toolchain | C# mod (Doorstop 4.5 + Harmony 2), Tauri + Rust shell, SolidJS UI |

### Why COTLMP is not a dependency

COTLMP ships as two compiled DLLs (`COTLMP.dll`, `COTLMPServer.dll`) plus asset
bundles, with no source. Its networking cannot be removed, so it cannot be
"partially used": it owns a TCP/UDP client-server stack, a server browser,
handshake/heartbeat logic and remote player prefabs. Two mods patching
`CoopManager` will corrupt each other's state. The mod therefore:

- does **not** reference, load, or IL-merge COTLMP;
- detects `BepInEx/plugins/COTLMP/` or `COTLMP/` at startup and keeps co-op
  patches disabled, rather than producing undefined behaviour. This build does
  not load BepInEx plugins, so COTLMP cannot actually run alongside it.

We reimplement locally the only parts worth keeping: extra player avatars and
the on-screen partner indicators.

## 3. Verified build facts

Established by inspecting the installed copy, not assumed.

| Fact | Value |
|---|---|
| Engine | Unity **2022.3.62f2**, built-in render pipeline |
| Assembly | `Assembly-CSharp.dll`, ~15.9 MB Mono build |
| Content system | Addressables — 3,421 bundles under `StreamingAssets/aa/StandaloneWindows64/` |
| Catalog | `StreamingAssets/aa/catalog.json`, 17,025 internal IDs |
| Executable | Stock Unity player, **no SteamStub** (see `docs/` history) |
| COTLMP | Present under `BepInEx/plugins/COTLMP/`, compiled only |
| Player cap | `CoopManager..cctor` allocates `AllPlayerGameObjects = new GameObject[2]`; this is the cap |
| Hot-join routine | `CoopManager.HandleCoopCreation` exists (private static) but has **no callers** in this build |

Asset locations that matter:

| Asset | Where |
|---|---|
| Player base atlas `player-main` (4096×4096) | `Cult Of The Lamb_Data/resources.assets` |
| Emission maps, `crown` | bundle `feec4c3c4756515edb46c48464103089.bundle` |
| `player-main.skel` (8.5 MB), `player-main.atlas` | TextAssets in `resources.assets` |

## 4. Character architecture

This section drives how guest avatars are built, so it is recorded in detail.

**There is one player skeleton, not two.** `Assets/Art/Spine/Player/` contains
`player-main` and `crown`; there is no Goat-specific skeleton anywhere in the
catalog. The Lamb and the Goat are **Spine skins on the same skeleton**, which
is why they share an atlas.

Naming convention inside the atlas:

| Suffix | Character |
|---|---|
| *(none)* | **Lamb** — `images/Body`, `Face/EYE`, `images/Antler` |
| `_GOAT` | **Goat** — `images/Body_GOAT`, `Face/EYE_GOAT`, `images/Antler_GOAT` (70 regions) |
| `_Moth`, `_Rags`, `_Warrior`, `_Traveller`, `_Twins`, `_RidingHood` | Follower skins, not leaders |
| `_BW` | Ghost / black-and-white variant |
| `_HURT`, `_RITUAL`, `_SERMON` | State variants of the same part |

Atlas composition — 955 regions total:

| Prefix | Count | Contents |
|---|---|---|
| `images/` | 584 | body parts: body, arm, leg, head, antlers, robes, feet |
| `Face/` | 137 | eyes, eyebrows, mouths |
| `Weapons/` | 100 | weapons |
| `effects/` | 61 | combat / VFX overlays |
| `Tools/` | 42 | tools |
| `Items/` | 26 | items |
| `Curses/` | 5 | curse icons |

### 4.1 Consequence for guest avatars

Because the skeleton is shared and parts are skinned, a guest avatar is:

1. an instance of the existing player prefab,
2. with a different **Spine skin** assigned,

not a new prefab hierarchy, and not a new art set. That makes 2 → 4 players
substantially cheaper than it first appeared, and it means guest avatars inherit
every animation and equipment attachment for free.

It also means guests cannot diverge visually beyond what a skin can express
(that is a deliberate constraint, not a defect).

### 4.2 Asset-tooling gotchas

Recorded because any future asset work in this project hits them:

- Spine atlas `xy` is the **top-left** corner in image coordinates, not
  bottom-left. Interpreting it as bottom-left yields fully transparent crops.
- `rotate: true` regions are packed **90° clockwise**; they must be rotated
  counter-clockwise to be upright.
- The base atlas lives in `resources.assets`, while its emission maps live in an
  Addressables bundle. Do not assume a texture and its emission share a file.

## 5. What the game already provides

Confirmed in `Assembly-CSharp.dll`.

| Symbol | Use |
|---|---|
| `CoopManager`, `CoopActive`, `CoopPlayerFrozen` | Co-op subsystem; the freeze flag |
| `AllPlayerGameObjects` | Static `GameObject[]`; length 2 is the real player cap |
| `HandleCoopCreation`, `SpawnCoopPlayer`, `CreateCoopPlayer` | Complete guest spawn path, driven by slot index |
| `UICoopAssignController.ConfirmSpawnButtonPress` | Menu path; hardcodes slot 1 and Rewired players 0/1 |
| `CoopBlockersEnabled`, `CoopBlockerController` | Tether walls — removed |
| `SetStateForAllPlayers`, `PositionAllPlayers`, `DoAllPlayersHaveJoysticks`, `ApplyAllBindingsAllPlayers`, `HapticAllPlayers` | Engine is already written against a **player list**, not two hardcoded players |
| `CameraFollowTarget`, `CameraSetZoom`, `CameraSetTargetZoom`, `CameraSetOffset`, `CameraSetConversationMode`, `PanToAll`, `SetTargetCameraRoutine` | Camera is scriptable and multi-target aware |
| `CameraManager`, `CameraZoomRoutine`, `CameraLimiter`, `CameraLimitBounds`, `CacheCameraZoomLimiter` | Singleton camera + the max-zoom clamp |
| `CoopIndicatorLamb`, `CoopIndicatorGoat`, `CoopIndicatorXOffset/YOffset` | Existing partner indicators |
| `FollowerInteractions_AlreadyPaidTithes`, `get/set_PaidTithes` | Tithe state, prevents double collection |
| `interaction_FollowerInteraction.ExtortMoneyRoutine` pays `BLACK_GOLD` (ITEM_TYPE 20) | Bulk collection uses the same currency |
| `ITEM_TYPE` exists twice as a nested enum; the item one is `InventoryItem.ITEM_TYPE` | Reflection must use the nested item enum, not the first match |
| `FollowerManager.Followers` is the live follower list; `Follower.Brain.Stats.PaidTithes` is the gate | Bulk filter is distance + active + not paid |
| `DoctrineUpgradeSystem_Possessions_ExtortTithes` | Existing Extort Tithes doctrine (not required by us) |
| `MMTools.DialogueWheel`, `AdvanceDialogue`, `GetAdvanceDialogueButtonDown` | Dialogue state machine |

Two findings shape the plan:

- The `AllPlayers` helpers mean the 2-player limit lives in the **spawn/UI
  layer**, not the core. This is the strongest evidence that 4 players is
  tractable.
- `CameraFollowTarget` already accepts multiple targets and exposes zoom/offset
  setters, so the split-screen director drives supported APIs rather than
  fighting the camera.

## 6. Dynamic split screen

### 6.1 State machine

Hysteresis prevents flapping at the boundary.

| State | Enter when | Exit when |
|---|---|---|
| `MERGED` (1 viewport) | max pairwise spread ≤ `merge_distance` | spread ≥ `split_distance` |
| `SPLIT_2` (2 viewports) | `split_distance` ≤ spread, and a 2-cluster fit succeeds | spread ≤ `merge_distance`, or clusters can't fit |
| `SPLIT_4` (4 viewports) | a 2-cluster fit fails | a 2-cluster fit succeeds |

`split_distance > merge_distance` always. Both configurable.

### 6.2 Partitioning

Players are partitioned spatially, not arbitrarily:

1. Project player positions onto their principal axis (2D PCA).
2. Sort along that axis and split at the largest gap → two clusters.
3. If each cluster's spread fits its viewport at max zoom-out → `SPLIT_2`.
4. Otherwise each player gets their own viewport → `SPLIT_4`.

With 3 players this yields a 2+1 layout, which reads better than three thin
panes. With 4 players in two pairs, 2×2-style halves.

### 6.3 Layout

| State | Layout |
|---|---|
| `MERGED` | full rect |
| `SPLIT_2` | vertical split if clusters differ mainly in X, horizontal if mainly in Y |
| `SPLIT_4` | quadrants for 4 players; a 1 + 2 pane layout for 3 players |

Transitions interpolate the `camera.rect` values over `transition_ms` (250 ms by
default) so the change is not jarring. HUD stays as a single overlay for v1.

### 6.4 Camera implementation

- The main camera stays the only object tagged `MainCamera`. **This is critical**
  — anything tagged `MainCamera` hijacks every `Camera.main` world/screen
  conversion in the game.
- Up to 3 additional cameras are created as new GameObjects with `Camera`
  components and `Camera.CopyFrom(main)` settings (orthographic, culling mask,
  clear flags, depth). They are **not** tagged `MainCamera` and have no
  `AudioListener`.
- `CameraFollowTarget.Awake` assigns its static `Instance` unconditionally, so a
  second follower component would hijack the singleton. Instead, the game's
  follower is disabled while split and every camera is driven from the mod's
  `LateUpdate`.
- On merge, the main camera's original rect is restored and `ForceSnapTo` hands
  the current position to the follower before it is re-enabled, avoiding a jump.
- Viewports are composed on top of the original rect, so letterboxed or scripted
  camera rects still work.
- While `IN_CONVERSATION` is set (cutscenes, scripted dialogue) or
  `GameManager.InMenu` is true, the director is forced to `MERGED`.
- Split-screen math is pure and unit-tested; Unity glue only converts positions
  and applies the resulting plan.

### 6.5 Known risks

| Risk | Mitigation |
|---|---|
| `Camera.main` assumptions elsewhere in the game | clones never use the MainCamera tag |
| HUD (`Screen Space - Overlay`) spans the whole window when split | accepted for v1; per-viewport HUD is a later option |
| Vanilla health HUD has two heart groups (`health_firstPlayer`, `health_secondPlayer`) | guests 3–4 reuse the second group; per-player HUD cloning is later work |
| Two–four full scene renders | stylised 2D; measure, expected fine |
| Cutscene camera takeover | force merge during conversation mode and menus |
| Flapping at threshold | hysteresis + interpolation |
| Post-processing components are not copied to clone cameras | split viewports render without colour grading; copy later |
| Clone cameras are not clamped by `CameraLimiter` | viewport edges may show outside the room; reuse limits later |
| Mouse/world conversions use the main viewport | mouse aim is only exact in viewport 0; gamepad players are unaffected |

## 7. Dialogue behaviour

Vanilla freezes through two handlers:

- `GameManager.OnConversationNew(bool SetPlayerInactive, bool SnapLetterBox,
  bool showLetterBox, PlayerFarming)` stores the flag and calls
  `PlayerFarming.SetInactive()` on every player.
- `CoopManager.OnConversationNew(bool)` calls
  `SetStateForAllPlayers(Inactive, ...)`. In this build that method has a single
  `bool` argument and is only invoked from `CoopManager.OnEnable/OnDisable`;
  the constructor signature the earlier notes assumed does not exist.

Harmony prefixes clear that first argument for ordinary conversations. The
matching `OnConversationEnd` / `ResetMainPlayerOnConversationEnd` handlers get
the same prefix so ending a conversation does not reset a player who is still
walking.

- **No movement freeze** for ordinary conversations during active co-op.
- **Auto-exit:** the director latches onto the first non-player speaker's
  position (falling back to the player's position when the conversation began)
  and calls `MMConversation.Close(false, null, false)` once the player moves
  beyond `ExitRadius`.
- **Solo play keeps the vanilla conversation lock**, so the first interaction
  after loading a save cannot strand the player in an interaction state.
- **Scripted conversations keep the vanilla lock.** They are detected from the
  conversation data: `LetterBox.IsPlaying`, or any `ConversationEntry` with
  `SetZoom`. Barks are skipped.
- **Exception risk:** a zoomed follower chat is conservatively treated as
  scripted. This trades a lost no-freeze case for not breaking a cutscene.

## 8. Bulk tithes

Vanilla tithes are the follower interaction's Extort command:
`interaction_FollowerInteraction.OnFollowerCommandFinalized` checks
`FollowerBrainStats.PaidTithes`, sets it, then runs `ExtortMoneyRoutine`, which
spawns 3–6 pickups whose callback calls
`Inventory.AddItem(InventoryItem.ITEM_TYPE.BLACK_GOLD, 1, false)`.

The mod does not go through the interaction menu or the
`Possessions_ExtortTithes` doctrine:

- **Activation:** a configurable key (default `T`) pressed in normal gameplay.
  Menus, conversations and letterboxed cutscenes are ignored.
- **Range:** every active `FollowerManager.Followers` entry within
  `TitheRadius` of the main player, with a valid brain and
  `PaidTithes == false`.
- **Payment:** 3–6 black gold per follower via the same `Inventory.AddItem`
  overload, and one `ResourceCustomTarget.Create` black-gold visual per
  follower when that helper resolves.
- **No double-pay:** `PaidTithes` is set only after the inventory call
  succeeds, and it resets daily through the game's own `FollowerBrain.OnNewDay`.
- **Cooldown:** configurable, default 2 s, with tick-count wrap handling.

## 8.1 Land purchases

Buying land is not a menu. `Interaction_PurchaseLand` plays a scripted reveal,
and every part of it was written for one player:

1. `OnInteract(StateMachine)` → base `Interaction.OnInteract` (which calls
   `PlayerFarming.SetMainPlayer`, so the buyer becomes `PlayerFarming.Instance`),
   then `state.CURRENT_STATE = 49`, `Interactable = false`, and
   `StartCoroutine(GiveResources())`. The unaffordable branch only shakes the
   indicator, so state 49 is the reliable "the purchase is real" marker.
2. `GiveResources` → `GameManager.OnConversationNew(1, 1, null)` **freezes every
   player**, spawns one pickup per resource (0.15 s each), then starts
   `UnlockSequenceIE`.
3. `UnlockSequenceIE` plays the first-purchase conversation, moves the camera to
   `cameraTarget` at zoom 15, shakes it, walks the worker followers in, plays
   `MMTransition` (a full-screen fade), calls `UpdateLandRegion` (which rebuilds
   the placement flood fill via `DLCLandController.Instance`), teleports every
   player onto the plot, plays the built conversation, charges the resources,
   increments `DataManager.LandPurchased`, gives the land skin from `landIndex 2`
   on, and finally `Destroy`s the interaction object.

Consequences in co-op, and what the mod does about them:

- **Freeze.** `OnConversationNew`'s first flag is the "everyone inactive"
  switch. A `Priority.First` prefix clears it while a purchase runs and calls
  `SetInactive()` on the buyer instead, so the other players keep playing. Only
  non-letterboxed starts are touched, so a real cinematic another player starts
  during the reveal keeps its vanilla lock.
  `SetStateForAllPlayers(13)` is blocked for the duration too, because the
  co-op manager reaches for it on (dis)connect.
- **Mis-split.** The conversation has no letterbox and no `SetZoom` entry, so
  the split director does not classify it as scripted and would keep the panes
  alive while the game drives only `Camera.main`. `SplitScreenFeature` exposes
  `CinematicHold`; the director merges (and tears down clones) for the whole
  sequence, then resumes on its own.
- **Rival purchases.** A running sequence owns the camera, the fade and a global
  teleport, so a second `OnInteract` is refused while one is in flight.
- **Stuck players.** The sequence ends when the coroutine's `MoveNext` returns
  false (the nested type is found by its `<UnlockSequenceIE>` prefix, not by the
  compiler's numeric suffix). Three seconds later, if any player is still in
  state 13 or 49 and no conversation is playing, the mod calls
  `SetStateForAllPlayers(0, false, null)` — the same call
  `GameManager.OnConversationEnd` makes — and logs it. A 60 s watchdog also
  releases the flags if the coroutine never finishes.

Toggle: `[Features] CoopLandPurchase`, default on, edited in the in-game
`MOD SETTINGS` page (Co-op tab) and reported as `coop-land-purchase` in
`capabilities.json`.

## 8.2 Polling budget

`Object.FindObjectOfType` / `FindObjectsOfType` traverse the whole scene and
allocate; in the base map they cost milliseconds each. The first builds polled
them on a timer — eight boss types per second, one culler scan plus a full
area `SetActive` pass per second, and six more scans per two seconds from the
follower-UI diagnostics. That produced a visible hitch roughly once a second,
in single-player as well, because the boss check ran before the player count
was examined.

Rules that keep it gone:

- No scene-wide scan on a repeating timer. `SplitScreenFeature` scans the boss
  types once per **scene** (handle read through `SceneManager` by reflection,
  since the compile-time stubs lack the module) and keeps the cheap
  `UIBossHUD.Instance` read as the mid-scene signal.
- `CullingFeature` no longer re-activates areas on a timer: it prefixes
  `BaseBiomeAreaCulling.Update` and skips it while split view, the cinematic
  hold or the follower summary is up, loading the areas once when the hold
  begins and caching the culler instances per scene.
- Diagnostics log text, not object graphs; `LogPresent`-style enumeration was
  removed from the two-second follower-UI snapshot.
- `IntroSkipFeature` throttles its `FindObjectOfType` to 250 ms; it used to walk
  the scene every frame until the menu controller appeared.
- Logging is not free. `ModLog` used `File.AppendAllText`, an open/append/close
  per line plus a `Debug.Log`. It now keeps a `StreamWriter` open and collapses a
  message that repeats inside one second into a single count line, so a broken
  per-frame branch costs one write per second instead of sixty.
- The follower-UI "isPlaying fallback" also needed a `CoopActive()` guard: in
  solo play `EnsureLocalDialogue` returns early without setting its flag, so the
  branch re-armed and logged every frame for the whole conversation (176 lines
  in two seconds in one session log).
- Remaining one-second work is reflection reads of a handful of fields, and the
  land-purchase tick is a few float comparisons.

## 8.3 In-game mod settings

The vanilla settings screen is a prefab: `Lamb.UI.SettingsMenu.UISettingsMenuController`
holds five page components (`_gameSettings`, `_graphicsSettings`,
`_accessibilitySettings`, `_audioSettings`, `_controlSettings`), each with its
own widgets bound in the prefab. A sixth tab would mean cloning a page and
rewiring every widget, so the mod does not touch that screen at all.

Instead the pause menu grows one entry:

- `Lamb.UI.PauseMenu.UIPauseMenuController._settingsButton` is a `MMButton`
  (a `UnityEngine.UI.Button`) whose label is `TMPro.TMP_Text`. The mod clones
  that GameObject, renames it, inserts it at the next sibling index — directly
  below Settings — clears the clone's click listeners and wires its own.
- Opening it borrows the pause menu's **own buttons**: used ones are relabelled in
  place, unused ones are hidden, and `Button.Press` is intercepted so their vanilla
  `onClick` is skipped while the page is up. Closing restores every label and
  visibility, and the handlers were never touched, so the menu comes back intact.
  Layout, highlight animation and navigation are therefore the menu's own rather
  than an approximation.
- Two earlier attempts are worth remembering: instantiating rows from one cloned
  template produced an empty page (a template lifted out of the layout group
  carries no usable size or position), and cloning the column then rewriting
  navigation put the highlight between two rows and left the cursor unable to
  move. Borrowing the real buttons removes the whole problem.
- Rows: a tab row that cycles on confirm, up to six option rows, and Back. If the
  menu runs out of buttons the tab is truncated and the log says so; if the page
  ends up with no rows at all it closes itself and restores the vanilla menu.
- Content covers every setting the mod has: the five feature toggles plus
  `RESET ALL TO DEFAULTS`, the six camera values, the dialogue exit radius and
  the three tithe values. Numeric rows step through presets that wrap, so every
  value is reachable with one button. `InGameSettings` itself is deliberately
  not in the page -- switching it off from inside would remove the page. Four tabs: Co-op (the five feature toggles),
  Camera (six presets), Dialogue (exit radius) and Tithes (radius, cooldown,
  key).
- Navigation is forced to `Selectable.Navigation.Mode.Automatic` on every row,
  because the clone would otherwise keep serialised links into the vanilla
  column.
- `UIPauseMenuController.OnCancelButtonInput` is prefixed: while the page is
  open, cancel closes the page instead of the pause menu. `UIMenuBase.Hide`
  gets a postfix that resets the state when the menu closes for any reason.
- Labels are re-applied every 250 ms while the page is open: the cloned
  `Start` can re-localise the text a frame after it is set.

Every change is written to `config.cfg` immediately through the mod's own
`ModConfig.Save`. All toggles are read live by their features — the land
purchase hooks consult the setting rather than only the install result, and the
split director, hot-join, dialogue and tithe code already re-read it per tick.
Patches stay installed when a feature is switched off; they check the setting
and do nothing.

Escape hatch: `[Features] InGameSettings = false` skips the whole feature, so a
misbehaving clone cannot trap anyone in the pause menu. If `_settingsButton`,
`TMP_Text` or the click hook cannot be resolved, the feature reports
`unavailable` and the pause menu is left untouched.

## 8.4 Pause menu holds the players

Vanilla keeps players still behind the escape menu through its own input gating,
which the co-op work works around: dialogue no-freeze keeps players active during
conversations, the local follower UI forces `Time.timeScale` back to 1, and the
split director keeps ticking. The result is that a guest can walk around behind
the open pause menu.

`PauseMenuState` makes the rule explicit:

- it remembers the live `UIPauseMenuController` instance from its `OnEnable` and
  clears it from `OnHideStarted`;
- `IsOpen` is evaluated against that instance every call
  (`!= null && gameObject.activeInHierarchy`), so a menu destroyed or hidden by
  another path can never leave the players frozen;
- the three components that read gameplay input are skipped while it is open:
  `PlayerFarming.Update` (attacks, abilities, state), `PlayerController.Update`
  (walk, dodge, lunge -- movement is *not* in `PlayerFarming`) and
  `Interactor.Update` (the interact button);
- game time is pinned to 0 while it is open, saving the previous value and
  restoring it as soon as the menu is gone, so followers, production and
  anything else on scaled time stop too. The pin is applied inside the
  `Time.timeScale` setter (prefix, `Priority.First`), not only once per frame:
  setting the property from `Plugin.Update` was overwritten again by game code
  that runs later in the same frame;
- the follower-UI `Time.timeScale` prefix refuses to un-pause the world while it
  is open;
- the mod's own input and timer actions (auto hot-join, the bulk-tithe key) are
  gated on `IsOpen`, so pressing a mod key cannot act behind the menu.

Reported as `pause-holds-players` in `capabilities.json`.

## 8.5 Everything is free

`[Features] FreeEverything`, default off, shown under the `CHEATS` tab of the
in-game page. Two halves, because the game splits the job:

- **Affordability.** The game already has one switch for it: its own cheat
  console field `CheatConsole.BuildingsFree`, read by fourteen call sites -- the
  build menu, `UpgradeSystem` and `CultUpgradeData` (both upgrade systems), crown
  abilities, the upgrade shop, the refinery, the kitchen meal menu, the
  indulgence shop, the biome doors and the spider-web shops. Each returns true
  immediately when it is set, so the mod sets that field instead of guessing at
  every cost check.
- **Payment.** A successful purchase still deducts, so every negative
  `Inventory.ChangeItemQuantity` becomes a no-op while the setting is on. Costs
  are therefore really free rather than merely affordable. The trade-off is
  stated in the README: while this is on, nothing is ever consumed -- food,
  fuel and quest deposits included.

The field's previous value is captured when the setting turns on and restored
when it turns off, so the mod never fights the game's own cheat console, and the
inventory patch is skipped entirely while the setting is off.

Reported as `everything-is-free` in `capabilities.json`.

## 9. Version tolerance

Requirement: install on any version; if a game update breaks us, rerun the app
and it reinstalls.

0. **Standalone loading.** The Doorstop 4.5 proxy loads
   `RemotePlayEnhanced/Bootstrap.dll`; the bootstrap creates a `MonoBehaviour`
   after Unity's first scene loads. No BepInEx loader or HarmonyX assembly is
   involved; the mod ships original Harmony 2.
1. **Reflection-based patching.** All targets are resolved by type/method name
   with signature fallbacks via `AccessTools`. No hardcoded RVAs, no binary
   patching.
2. **Per-feature isolation.** Each feature is a patch group. `Install` catches
   reflection failures and disables only that feature. `Update` and `LateUpdate`
   are wrapped as well, so one unexpected target cannot spam or abort the
   mod.
3. **Capability report.** On launch the mod writes
   `RemotePlayEnhanced/capabilities.json` listing every feature
   as `active | degraded | unavailable` with the reason, plus `modVersion`,
   `unityVersion`, `assemblyVersion` and `knownBuild`.
4. **Known build check.** The verified Unity build is pinned as
   `2022.3.62f2`. A different build logs a warning and enters best-effort mode
   with every target attempted; the app shows "unverified game build".
5. **Repair path.** The Tauri app reads the capability report, shows which
   features are inactive, and offers *Deploy / update mod* plus *Rescan* to
   redeploy the DLL and reload the report.

## 10. Tauri app

Implemented in `app/` as a Tauri 2 shell with an Astro 5 + SolidJS frontend
(plain JS, JSX, functional style).

- **Game detection:** parses `steamapps/libraryfolders.vdf` from the usual
  Steam roots and Windows registry, checks both `steamapps` and `SteamApps`,
  and accepts a manual folder override.
- **No settings screen:** every feature toggle and tuning value now lives in the
  game (pause menu -> `MOD SETTINGS`), written straight to
  `RemotePlayEnhanced/config.cfg`. The app installs, launches, shows the
  capability report and uninstalls; it deliberately carries no config editor, so
  there is one place to change the mod and no second source of truth. The Rust
  core still parses and renders the same INI because its tests pin the file
  format the mod writes.
- **Deploy:** installs the standalone bundle: `winhttp.dll` and
  `doorstop_config.ini` at the game root, and `Bootstrap.dll`,
  `RemotePlayEnhanced.dll`, `0Harmony.dll` under `RemotePlayEnhanced/`. It
  refuses to overwrite a different `winhttp.dll` proxy.
- **Capability view:** per-feature state and reason, which is what a user needs
  when the in-game page reports `unavailable`.
- **Capabilities:** reads `capabilities.json` and shows active/degraded/
  unavailable plus the mod's reason.
- **Launch:** opens `steam://rungameid/1313140`.
- **Updates:** Tauri updater against the repository's `latest.json`.
- **Browser demo:** `npm run dev` works without Rust; Tauri-only actions explain
  why they are unavailable.

## 11. CI

- `mod.yml` — compiles the mod and bootstrap against the public Unity reference
  assemblies, then uploads a standalone bundle and zip containing Doorstop, the
  bootstrap, the mod and Harmony 2. A `mod-v*` tag publishes the zip as a GitHub
  release.
- `app.yml` — builds the standalone bundle first, then a Windows/macOS/Linux matrix:
  `npm ci`, frontend tests, `cargo test` for the dependency-free core, Astro
  build, and `tauri-action`. Pull requests compile without bundling; pushes
  create a draft release with updater artifacts.
- The app bundles the standalone loader and mod as a Tauri resource, so the
  installer and the mod version stay together.
- Signing: `TAURI_SIGNING_PRIVATE_KEY` and
  `TAURI_SIGNING_PRIVATE_KEY_PASSWORD` repo secrets. The updater public key in
  `tauri.conf.json` must be replaced with the matching public key before a real
  release.

**Remaining release blocker:** the updater keypair is operator-supplied and is
not in the repository. Until the public key is replaced, updater checks fail
cleanly at runtime instead of installing anything.

## 12. Testing limits

This sandbox is Linux with no game runtime. Local verification means:

- compile the mod and the app,
- unit-test camera partitioning, hysteresis, layout selection, config parsing,
- run the Tauri UI headless (Xvfb) for a smoke test.

**Actual gameplay cannot be tested here.** In-game feel is verified on Windows,
aided by a debug overlay showing player spread, camera state, active viewports
and current thresholds.

## 13. Findings log

Chronological record of what investigation established, so later work does not
re-derive it.

| Finding | Impact |
|---|---|
| The game executable carries **no SteamStub**; the shipped `steam_api64.dll` is the genuine Valve binary | No unpacking step exists; DRM work is out of scope |
| COTLMP is compiled-only, with its own TCP/UDP stack and server browser | Confirms "fusion" must be a reimplementation, not a link |
| `AllPlayers` helpers exist in `Assembly-CSharp` | Player count is not hardcoded to 2 in the core; slots fill and empty dynamically |
| `CoopManager..cctor` allocates `AllPlayerGameObjects` with length 2 | The 2-player cap is one array allocation; milestone 3 replaces it |
| `HandleCoopCreation` has no callers in this build | Hot-join is menu-driven for player 2 only; the mod calls the routine itself |
| `ConfirmSpawnButtonPress` hardcodes slot 1 and Rewired players 0/1 | The vanilla menu cannot add a third or fourth guest |
| `PlayerFarming.SetSkin` treats every `isLamb == false` player as the Goat | Guests 2–4 share the Goat skin |
| `Health_Manager.Init` has one single-player and one two-player layout | health HUD for guests 3–4 is degraded until per-player HUD cloning |
| `CameraFollowTarget` supports multiple targets and zoom/offset setters | Split-screen director can use supported APIs |
| `CameraFollowTarget.Awake` assigns `Instance` unconditionally | A second follower component would hijack the singleton; drive cameras directly instead |
| `CameraFollowTarget.ForceSnapTo` and `IN_CONVERSATION` exist | Smooth hand-off on merge; force merged during dialogue/cutscenes |
| `GameManager.InMenu` is a static bool | Merge while menus are open |
| `GameManager.OnConversationNew(bool SetPlayerInactive, bool SnapLetterBox, bool showLetterBox, PlayerFarming)` is the whole freeze: clearing the first flag skips the `SetInactive` loop | One prefix per conversation start removes the freeze without touching the camera or letterbox work |
| `CoopManager.OnConversationNew` takes a single `bool` and is only called from `OnEnable/OnDisable` | The co-op freeze guard belongs on `PlayerFarming.SetStateForAllPlayers`, not on this handler |
| `PlayerFarming.SetInactive` is only called by `OnConversationNew` (and a reward screen) | Conversation freeze has a single controllable entry point |
| `ConversationEntry.SetZoom` and `LetterBox.IsPlaying` mark cinematic conversations | Scripted/mandatory dialogues can keep their lock |
| `MMConversation.Close(bool, Action, bool)` is the graceful close path | Walk-away auto-exit uses the game's own close |
| Lamb and Goat are skins on one Spine skeleton sharing one atlas | Guest avatars are a skin assignment, not new art |
| Character atlas is 955 regions across `images/`, `Face/`, `Weapons/`, `effects/`, `Tools/`, `Items/`, `Curses/` | Skin authoring has a fixed, known vocabulary |
| Base atlas lives in `resources.assets`; emissions in a bundle | Asset tooling must consult both locations |
| `FindObjectOfType` costs a full scene traversal; eight boss types polled per second was the once-a-second stutter | Detection is now edge-triggered (scene handle, HUD read) instead of timer-driven |
| `UIPauseMenuController` keeps its entries as `MMButton` fields (`_settingsButton`, `_saveButton`, ...) wired in `Start`, labels are `TMPro.TMP_Text`, cancel is `OnCancelButtonInput()` calling `Hide(false)` | A mod entry is a clone of one button; no prefab work needed |
| The settings screen's tabs are five page components in one prefab | Adding a sixth tab means re-binding a whole cloned page, so the mod page lives in the pause menu instead |
| `ModLog` opened and closed the log file per line | Any per-frame log path becomes per-frame file I/O; the writer is now kept open and repeats are collapsed |
| `EnsureLocalDialogue` returns early without co-op, so the isPlaying fallback never latched | Guarded with `CoopActive()`; it used to log and retry at frame rate for a whole solo conversation |
| The Tauri app deploys its **bundled** `RemotePlayEnhanced.dll` (`app/src-tauri/resources/bundle`), not the freshly built one | A stale bundle silently downgrades a local build on "Install / repair"; refresh the bundle after every local build |
| Rows instantiated from a button template rendered nowhere (an empty mod page) | Reuse the cloned vanilla buttons in place; layout comes from the prefab |
| The pause menu sets no `Time.timeScale` itself; gameplay is held by input gating the co-op patches bypass | `PauseMenuState` skips `PlayerFarming.Update` while the live pause menu is active |
| Skipping `PlayerFarming.Update` alone still let followers and world timers run | `PauseMenuState` also pins `Time.timeScale` to 0 while the menu is up and restores the saved value afterwards |
| The app carried the only settings UI | Settings moved into the pause-menu page; the app now only installs, launches, reports and uninstalls |
| The game already ships a single affordability switch (`CheatConsole.BuildingsFree`, 14 readers) | Free mode sets the developers' own flag instead of patching each cost check, and adds a spend block on top |
| The page clone was parented under the column it then hid | Instantiate into the column's parent so the clone is a sibling; a child clone is destroyed visually with its host |
| Game code writes `Time.timeScale` after the mod's `Update`, so a once-per-frame pin was overwritten | Patch the setter with `Priority.First` and force 0 while the menu is live |
| `PlayerFarming.Update` does not move the player | `PlayerController.Update` owns walking, dodging and lunging, and `Interactor.Update` polls the interact button; both are what the pause hold has to skip |
| Explicit `Navigation` links with no targets left the settings page unusable | Use Unity's `Vertical` mode and disable every other selectable while the page is up |
| An incremental `dotnet build` silently reused a stale assembly after file times drifted | Check that the startup log's build id changed, or build with `-t:Rebuild` |

## 14. Milestones

1. ✅ Design agreed (this document).
2. ✅ Repo scaffold + mod loader, logs capability report.
3. ✅ Player expansion 2 → 4: slot array resized after co-op becomes active, guests 3–4 hot-join via `HandleCoopCreation`.
4. ✅ Camera director: `MERGED` + `SPLIT_2`, hysteresis, interpolation.
5. ✅ `SPLIT_4` / 3-pane layout, conversation and menu merge, pause-safe transitions.
6. ✅ Dialogue no-freeze + auto-exit.
7. ✅ Bulk tithes: key-activated, radius-based, doctrine-free.
8. ✅ Tauri app: install, toggles, capability display, launch, updater.
9. ✅ CI workflows for the mod and the app matrix; release signing keys remain operator-supplied.
10. ✅ Version-tolerance hardening: safe ticks, per-feature install gates, reported game build; validate in-game after the next game update.
11. ✅ Standalone loader: Doorstop 4.5 + Bootstrap + original Harmony 2, no BepInEx; Thunderstore plugin compatibility intentionally dropped.
12. ✅ Instant startup splash skip: logos and the Devolver video are skipped automatically; the main-menu input gate stays vanilla.
13. ✅ Privacy: Unity crash reporting, legacy Unity Analytics and UGS
    analytics/telemetry uploads are disabled; all logs remain local.
14. ✅ Local follower interaction UI: `MMConversation` dialogue, the command
    wheel and the follower summary float by the interacting player, follow their
    split-screen viewport and no longer pause the other players.
15. ✅ Co-op-safe land purchases: the unlock keeps its cinematic, but only the
    buyer is set inactive, the split view holds merged for the reveal, a rival
    purchase is refused, and a watchdog releases anyone left in an interaction
    state. Validate in-game on the next play session.
16. ✅ In-game mod settings: a MOD SETTINGS entry below Settings in the pause
    menu, opening a cloned, four-tab page that writes config.cfg live. It now
    holds every setting, and the installer app's settings screen is gone.
17. ✅ Pause holds the whole game: game time pinned to 0 through the setter,
    player updates skipped and mod hotkeys gated while the escape menu is open.
18. ✅ Everything is free: `[Features] FreeEverything`, a `CHEATS` tab in the
    in-game page, the game's own free-flag plus a block on every spend.
