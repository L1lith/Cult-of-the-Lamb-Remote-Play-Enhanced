# Cult of the Lamb — Remote Play Enhanced

A standalone co-op expansion for *Cult of the Lamb* that raises local co-op to
**up to four players** with **dynamic split-screen**, working both for couch
co-op and **Steam Remote Play Together**. A Tauri desktop companion installs,
repairs, updates and uninstalls the mod and displays the game's capability
report.

The mod does not use BepInEx. It ships its own UnityDoorstop 4.5 proxy, bootstrap
and Harmony 2 runtime, so it loads directly into the game folder. The trade-off
is that BepInEx plugins and Thunderstore mods cannot be loaded alongside it.

Website and downloads: [cotl-rpe.webslc.com](https://cotl-rpe.webslc.com)

> **Scope:** designed and tested against the Windows x64 Steam build of *Cult of
> the Lamb* (Unity 2022.3.62f2). The bundled Doorstop proxy is Windows x64 only.
> See [`docs/DESIGN.md`](docs/DESIGN.md) for the architecture, verified game
> internals, split-screen algorithm and version-tolerance strategy.

## Installation

### Desktop app (recommended)

1. Download the latest app release for your platform from
   [cotl-rpe.webslc.com/download](https://cotl-rpe.webslc.com/download) or the
   repository's Releases page.
2. Open the app; it locates *Cult of the Lamb* through the Steam library folders
   or accepts a manual game-folder path.
3. Choose **Install / repair standalone mod**.
4. Launch the game normally or use **Launch through Steam**.

If another `winhttp.dll` loader (such as BepInEx) is already present, the app
offers **Back up and replace**. It renames the existing `winhttp.dll` and
`doorstop_config.ini` to `*.rpe-backup-<timestamp>` before installing this
loader. The app can also remove the mod and loader it installed.

### Manual install

Download `RemotePlayEnhanced.zip` from the latest release (or a `mod-v*` release)
and extract it into the game folder so the layout is:

```
Cult of the Lamb/
  winhttp.dll
  doorstop_config.ini
  .doorstop_version
  RemotePlayEnhanced/
    Bootstrap.dll
    RemotePlayEnhanced.dll
    0Harmony.dll
    config.cfg
    capabilities.json
    RemotePlayEnhanced.log
    LICENSE-Doorstop.txt
    LICENSE-Harmony.txt
    README.md
```

The first launch writes `config.cfg` with defaults and `capabilities.json` with
the status of each feature.

## Features

| Area | Behaviour |
|---|---|
| Up to 4 local players | The host and each connected gamepad fill slots; the first guest joins from the pause menu, additional gamepads hot-join automatically |
| Dynamic split screen | Splits into 2, 3 or 4 panes when players spread apart and merges when they regroup, with hysteresis and smooth transitions |
| Per-player UI | Player-opened menus, dialogues, the Divine Inspiration tree, the cooking timing minigame and follower interactions render in the initiating player's pane and take only that player's input |
| Global screens | Pause, settings, mod settings, main menu, credits and error screens cover the full screen, freeze both players and merge the view |
| No dialogue freeze | Ordinary conversations lock only the player who started them; the other player keeps moving, and conversations end when the owner walks away |
| Split interaction access | Guests can see and interact with objects in their own pane regardless of where the host is; hold-style interactions read the initiator's input |
| Divine Inspiration | Collect stored shrine souls with the primary hold while souls remain; the upgrade tree opens from the secondary action |
| Upgrade tree | Clicking a locked node with enough ability points unlocks its missing prerequisite chain; optional free mode unlocks any node and its prerequisites |
| Co-op land purchases | Only the buyer is held during the land reveal, and the view stays on one screen for the sequence |
| Bulk tithes | One key collects from every follower in a radius without requiring the Extort Tithes doctrine |
| Follower level-ups | Any adoration source — food, confession booth, sermons, loyalty enforcer and others — immediately completes the level, resets the bar and grants the level-up rewards even when no player is nearby or the follower is inactive |
| Pause holds everything | Game time is pinned to zero and player updates are skipped while the escape menu is open |
| Optional cheats | Free everything (no costs, full tree) and instant building and harvesting, stored per save slot |
| Intro skip and privacy | Startup splash chain is skipped; Unity/UGS crash reporting and analytics are disabled locally |

The mod is installed with its own standalone loader. No network layer or server
is involved: Steam Remote Play Together streams the host's screen and sends each
remote player's input back as a local virtual gamepad, so the mod only has to
expand local co-op, split the view and route ownership and input correctly.

## In-game settings

All user-facing mod settings live in the game's pause menu under
**MOD SETTINGS**. Changes are written to `RemotePlayEnhanced/config.cfg`
immediately. The desktop app only installs the mod, launches the game and
displays the capability report; it does not have a separate settings screen.

| Section | Key | Default | Meaning |
|---|---|---|---|
| Features | `AutoHotJoin` | `true` | Fill free slots when extra gamepads connect |
| Features | `DynamicSplitScreen` | `true` | Split/merge by player spread |
| Features | `DialogueNoFreeze` | `true` | Let other players move during ordinary conversations |
| Features | `BulkTithes` | `true` | Collect from every follower in range |
| Features | `CoopLandPurchase` | `true` | Keep land purchases from freezing non-buyers |
| Features | `InGameSettings` | `true` | Show MOD SETTINGS in the pause menu |
| Features | `FreeEverything` | `false` | Free buildings, upgrades, abilities, rituals and shops; full upgrade tree |
| Features | `FastActions` | `false` | Instant building and harvesting |
| Camera | `MergeDistance` | `8` | World spread below which split view merges |
| Camera | `SplitDistance` | `10` | World spread above which split view activates |
| Camera | `TransitionMs` | `250` | Viewport transition time |
| Camera | `StateDwellMs` | `500` | Minimum time between split layout changes |
| Camera | `Padding` | `1.5` | World units kept around each cluster |
| Camera | `MaxSplitSize` | `16` | Largest orthographic half-height per viewport |
| Dialogue | `ExitRadius` | `6` | Walk-away distance that ends a conversation |
| Tithes | `Radius` | `8` | Bulk-tithe collection radius |
| Tithes | `Key` | `T` | Bulk-tithe shortcut |
| Tithes | `Cooldown` | `2` | Seconds between bulk collections |

`SplitDistance` must stay above `MergeDistance`; the mod clamps it at startup if
the file violates that.

The two cheat toggles are tracked per save slot in
`RemotePlayEnhanced/cheats.cfg`, so enabling them in one save does not carry
into another.

## Compatibility and limits

- **No BepInEx:** Thunderstore/BepInEx plugins are not loaded by this build. If
  a `COTLMP` folder or `BepInEx/plugins/COTLMP/` is detected, the mod logs a
  warning and disables its co-op patches to avoid conflicting with COTLMP.
- **Windows loader:** the packaged Doorstop proxy is Windows x64; Linux and
  macOS would need their own Doorstop build and launcher.
- **Per-player HUD:** the vanilla health HUD has only two heart groups, so
  players 3 and 4 share the second group until the HUD is cloned per player.
- **Cameras:** split cameras copy the base camera component but not
  post-processing volumes, and are not clamped by `CameraLimiter`; colour
  grading can differ slightly between panes and room edges may be visible.
- **Mouse aim:** `Camera.main` retains the first viewport's rect, so mouse-to-
  world aim is exact in that pane; gamepad players are unaffected.
- **Bulk tithes:** the shortcut is a host keyboard binding; remote gamepad
  players use the vanilla Extort interaction when the doctrine is available.
- **Scripted scenes:** scripted/letterboxed scenes keep the vanilla camera and
  freeze instead of using the local co-op UI path.

## Building

Requirements:

- .NET 8 SDK for the mod and bootstrap (Unity reference assemblies come from the
  public `UnityEngine.Modules` NuGet package; no game DLLs are required to build)
- Node.js 22 for the Astro/SolidJS frontend and tests
- Rust stable plus the Tauri system dependencies for the desktop shell
- Windows x64 for running the packaged mod

```bash
# Mod and standalone bootstrap
dotnet build mod/RemotePlayEnhanced.csproj -c Release
dotnet build mod/bootstrap/RemotePlayEnhanced.Bootstrap.csproj -c Release

# Frontend and Rust core tests
cd app
npm install
npm test
cargo test --manifest-path src-tauri/core/Cargo.toml

# Desktop app (browser preview is available with `npm run dev`)
npm run tauri dev
```

The mod build copies `0Harmony.dll` from `Lib.Harmony`. Assemble the standalone
bundle under `app/src-tauri/resources/bundle/` from:

```
loader/winhttp.dll, doorstop_config.ini, .doorstop_version,
loader/LICENSE-Doorstop.txt, loader/LICENSE-Harmony.txt,
mod/bin/Release/RemotePlayEnhanced.dll, 0Harmony.dll,
mod/bootstrap/bin/Release/Bootstrap.dll
```

# Website (Astro + SolidJS)
cd site
npm install
npm test
npm run build
```

The same bundle tree is assembled by CI in `.github/workflows/mod.yml` and
`.github/workflows/app.yml`; pushes and pull requests build and test both
projects.

## Releases and updates

The desktop app and mod use an automated release workflow modelled on
[Deepsand's release process](https://github.com/L1lith/Deepsand):

1. Bump the same version in `app/package.json`, `app/src-tauri/tauri.conf.json`
   and `app/src-tauri/Cargo.toml`, and write `docs/release-notes/v<version>.md`.
2. Push `master`, then push `master:release` (or run the **release** workflow
   from the Actions tab).
3. `.github/workflows/release.yml` creates a single draft release, builds and
   attaches `RemotePlayEnhanced.zip`, then builds the desktop app for Windows,
   Linux (x86_64 and ARM64) and macOS (Apple Silicon and Intel), signing updater
   artifacts and generating `latest.json`.
4. Review the draft and publish it. Published releases expose the installer
   downloads and the signed `latest.json` update manifest.
5. Publishing triggers `.github/workflows/prune-releases.yml`, which deletes
   older releases, their assets and their tags so only the latest published
   release remains. CI workflow artifacts are kept for one day.

The app checks for updates shortly after launch. When a newer signed release is
available, it shows an update notice with an **Install update** button; the
**App updates** card also checks on demand and shows download/install progress.
Installing downloads and verifies the update, swaps the app, and restarts it.
The updater is implemented in Rust (`app/src-tauri/src/update.rs`) and the
webview has no updater permission of its own.

Signing requires the repository secret `TAURI_SIGNING_PRIVATE_KEY` (the private
key contents or path; `TAURI_SIGNING_PRIVATE_KEY_PASSWORD` is optional when the
key has no password). The matching public key is pinned in
`app/src-tauri/tauri.conf.json`. The private key must never be committed.

### GitHub Pages website

The static site lives in [`site/`](site) and is built with Astro and SolidJS.
`.github/workflows/pages.yml` deploys it to GitHub Pages on pushes to `master`.
The custom domain is `cotl-rpe.webslc.com` (`site/public/CNAME`); DNS needs a
`CNAME` record for `cotl-rpe` pointing to `l1lith.github.io`. The Download page
reads the latest published GitHub release and lists the matching installers and
standalone mod zip. See [`site/README.md`](site/README.md).

## Project layout

```
docs/DESIGN.md              architecture, verified findings, version tolerance
docs/release-notes/         release notes read by the release workflow
loader/                     Doorstop 4.5 proxy, config and LGPL license
mod/                        standalone C# mod and Doorstop bootstrap
  src/                      feature code, split-screen math, config and logging
  bootstrap/                Doorstop entry point and assembly resolver
app/                        Tauri 2 + Astro + SolidJS desktop companion
  src/                      frontend UI and bridge
  src-tauri/src/update.rs   signed updater commands and progress events
  src-tauri/core/           dependency-free Rust config/Steam/deploy library
  tests/                    node:test frontend/config tests
site/                       Astro + SolidJS GitHub Pages website
.github/workflows/          CI, release and GitHub Pages workflows
```

The mod contains no compile-time reference to `Assembly-CSharp.dll`; game types
are resolved by name at runtime and unsupported or renamed targets degrade into
an `unavailable` entry in `capabilities.json` rather than failing startup.

## Diagnostics

Files written beside the mod in `RemotePlayEnhanced/`:

- `RemotePlayEnhanced.log` — mod log, including a build id on the startup line
- `capabilities.json` — per-feature state (`active`, `degraded`, `unavailable`)
- `config.cfg` — shared settings file, editable in the pause menu or by hand
- `cheats.cfg` — per-save-slot cheat toggle profiles

The desktop app reads `capabilities.json` to show what is actually working on
the current game build.

## Credits and licenses

- [UnityDoorstop](https://github.com/NeighTools/UnityDoorstop) 4.5 — LGPL-2.1;
  see `loader/LICENSE-Doorstop.txt`.
- [Harmony](https://github.com/pardeike/Harmony) 2 — MIT; see
  `loader/LICENSE-Harmony.txt`.
- *Cult of the Lamb* is a trademark of its respective owners. This project is an
  unofficial mod and is not affiliated with or endorsed by Massive Monster or
  Devolver Digital.
