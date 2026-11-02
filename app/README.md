# Remote Play Enhanced desktop app

Tauri 2 shell + Astro/SolidJS frontend for configuring the standalone mod and
keeping the loader installed.

## What it does

- Finds Cult of the Lamb through the Steam library folders
  (`steamapps/libraryfolders.vdf`), with a manual folder override.
- Installs the standalone Doorstop loader and the mod bundle:
  - `winhttp.dll` + `doorstop_config.ini` in the game folder;
  - `RemotePlayEnhanced/` with the bootstrap, mod, Harmony and config.
- Reports whether the loader and mod are present.
- Writes `RemotePlayEnhanced/config.cfg`.
- Reads `RemotePlayEnhanced/capabilities.json` and shows each feature as
  active, degraded or unavailable, with the reason the mod reported.
- Launches the game through `steam://rungameid/1313140` (optional; local co-op
  works when the game is started normally too).
- Checks GitHub Releases for app updates with the Tauri updater.

It deliberately does **not** install Thunderstore mods: those are BepInEx
plugins and cannot run without BepInEx.

## Development

```bash
cd app
npm install
npm run dev          # browser preview on http://localhost:4322
npm run tauri dev    # real shell; needs Rust + Tauri system dependencies
```

The browser preview is intentional: the frontend is usable without Rust. The
Tauri-only actions (deploy, launch, updates) return a clear error there.

### Building the loader bundle

The app expects this tree under `src-tauri/resources/bundle/`:

```
bundle/
  winhttp.dll                 copied from ../../loader/
  doorstop_config.ini         copied from ../../loader/
  RemotePlayEnhanced/
    Bootstrap.dll             mod/bootstrap/bin/Release/
    RemotePlayEnhanced.dll    mod/bin/Release/
    0Harmony.dll              copied by the mod build
    LICENSE-Doorstop.txt      copied from ../../loader/
    LICENSE-Harmony.txt       copied from ../../loader/
```

Assemble it locally with:

```bash
dotnet build mod/RemotePlayEnhanced.csproj -c Release
dotnet build mod/bootstrap/RemotePlayEnhanced.Bootstrap.csproj -c Release

mkdir -p app/src-tauri/resources/bundle/RemotePlayEnhanced
cp loader/winhttp.dll loader/doorstop_config.ini app/src-tauri/resources/bundle/
cp mod/bin/Release/RemotePlayEnhanced.dll \
   mod/bin/Release/0Harmony.dll \
   mod/bootstrap/bin/Release/Bootstrap.dll \
   app/src-tauri/resources/bundle/RemotePlayEnhanced/
cp loader/LICENSE-Doorstop.txt loader/LICENSE-Harmony.txt \
   app/src-tauri/resources/bundle/RemotePlayEnhanced/
```

`src-tauri/resources/**/*.dll` is gitignored. CI assembles the same tree from
the build artifacts.

## Tests

```bash
npm test
cargo test --manifest-path src-tauri/core/Cargo.toml
```

The JavaScript tests cover config parsing, formatting, validation and
capability reports. The Rust `rpe-core` crate covers the same config model plus
Steam library parsing and standalone bundle deployment, with no external
crates.

### Dev server port

The dev server runs on **4322**, not Astro's default 4321, so it cannot collide
with another Astro or Vite project. The port lives in `scripts/dev-port.mjs`;
`astro.config.mjs` imports it for `server.port`, and
`src-tauri/tauri.conf.json` repeats it as `devUrl`
(`http://127.0.0.1:4322`) because that file cannot import JavaScript.

`npm run dev` is a small wrapper (`scripts/dev.mjs`) that clears the port and
then starts Astro with `--port 4322 --host 127.0.0.1` on the command line. The command-line flag
matters: setting only `vite.server.port` leaves Astro free to fall back to 4321,
which is how "port 4321 is already in use" could still appear after the port had
moved.

Clearing the port is `scripts/free-port.mjs`, also available as
`npm run pretauri`'s hook. It finds whatever is listening and stops it
(`lsof`/`fuser` on Linux and macOS, `netstat` + `taskkill` on Windows), then
waits until the port can actually be bound, so a crashed run no longer blocks
the next one.

## Config model

The app and the mod share one INI file:
`RemotePlayEnhanced/config.cfg`.

| Section | Keys |
|---|---|
| Features | `AutoHotJoin`, `DynamicSplitScreen`, `DialogueNoFreeze`, `BulkTithes` |
| Camera | `MergeDistance`, `SplitDistance`, `TransitionMs`, `StateDwellMs`, `Padding`, `MaxSplitSize` |
| Dialogue | `ExitRadius` |
| Tithes | `Radius`, `Key`, `Cooldown` |

Unknown keys are reported in the UI before saving, because saving replaces the
file. The mod reloads settings at startup, so restart the game after saving.

## Loader layout

```
Cult of the Lamb/
  winhttp.dll                 Doorstop 4.5 proxy (LGPL-2.1)
  doorstop_config.ini         targetAssembly=RemotePlayEnhanced\Bootstrap.dll
  RemotePlayEnhanced/
    Bootstrap.dll             Doorstop entry point
    RemotePlayEnhanced.dll    mod
    0Harmony.dll              original Harmony 2
    config.cfg
    capabilities.json
    RemotePlayEnhanced.log
```

If another `winhttp.dll` proxy is already present (for example from BepInEx),
the first install attempt stops and the UI offers **Back up and replace**. That
renames the old `winhttp.dll` and `doorstop_config.ini` to
`*.rpe-backup-<timestamp>` before installing the standalone loader. The old
loader's files stay on disk but no longer load.

## Updater

`src-tauri/tauri.conf.json` points at the repository's `latest.json` release
asset. Replace `REPLACE_WITH_TAURI_UPDATER_PUBLIC_KEY` with the public half of
the Tauri signing key, and set `TAURI_SIGNING_PRIVATE_KEY` plus
`TAURI_SIGNING_PRIVATE_KEY_PASSWORD` in the release workflow.

## Layout

```
app/
  src/                 Astro page, SolidJS UI, pure config/bridge modules
  tests/               node:test suites
  src-tauri/
    src/               Tauri commands
    core/              dependency-free Rust crate (config, Steam, deploy)
    capabilities/      Tauri v2 permission set
    icons/             app icons
    resources/bundle/  loader + mod DLLs (assembled by CI/local)
```

## Uninstall

The desktop app has an **Uninstall mod** action. It removes the
`RemotePlayEnhanced/` folder and the Doorstop loader files that this app
installed, so the next launch is vanilla Cult of the Lamb. If another loader
owns `winhttp.dll`, that file is left untouched.
