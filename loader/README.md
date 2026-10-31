# Standalone loader

This folder contains the official UnityDoorstop 4.5 proxy used to start the mod
without BepInEx.

- `winhttp.dll` — Doorstop 4.5 x64 proxy. It loads the assembly named by
  `doorstop_config.ini` before Unity starts.
- `doorstop_config.ini` — points Doorstop at
  `RemotePlayEnhanced\Bootstrap.dll`.
- `.doorstop_version` — `4.5.0`.
- `LICENSE-Doorstop.txt` — GNU LGPL 2.1. Doorstop 4.5 is licensed under
  LGPL-2.1; source is available at the URL below.

The installed game layout is:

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
```

`Bootstrap.dll` implements `Doorstop.Entrypoint.Start`, the Doorstop 4 entry
point. It waits for `AfterSceneLoad` before creating the mod component, so the
game's boot scene is allowed to finish first. A legacy `Doorstop.Loader.Main`
entry point remains for Doorstop 3 compatibility.

Doorstop itself only runs on Windows here. Linux and macOS would need the
matching Doorstop release.

Source: https://github.com/NeighTools/UnityDoorstop/releases/tag/v4.5.0
