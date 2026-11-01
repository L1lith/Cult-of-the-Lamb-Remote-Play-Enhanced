//! Dependency-free filesystem helpers shared by the Tauri shell and its tests.

pub mod config;
pub mod steam;

use std::fs;
use std::io;
use std::path::{Path, PathBuf};

pub const MOD_FOLDER: &str = "RemotePlayEnhanced";
pub const MOD_DLL: &str = "RemotePlayEnhanced.dll";
pub const BOOTSTRAP_DLL: &str = "Bootstrap.dll";
pub const HARMONY_DLL: &str = "0Harmony.dll";
pub const LOADER_DLL: &str = "winhttp.dll";
pub const DOORSTOP_CONFIG: &str = "doorstop_config.ini";
pub const DOORSTOP_VERSION: &str = ".doorstop_version";
pub const CONFIG_FILE: &str = "config.cfg";
pub const LOADER_MARKER: &str = "loader.txt";

pub fn mod_dir(game_dir: &Path) -> PathBuf {
    game_dir.join(MOD_FOLDER)
}

pub fn config_path(game_dir: &Path) -> PathBuf {
    mod_dir(game_dir).join(CONFIG_FILE)
}

pub fn capabilities_path(game_dir: &Path) -> PathBuf {
    mod_dir(game_dir).join("capabilities.json")
}

/// True when our Doorstop proxy and config are present.
pub fn loader_installed(game_dir: &Path) -> bool {
    if !game_dir.join(LOADER_DLL).is_file()
        || !game_dir.join(DOORSTOP_CONFIG).is_file()
    {
        return false;
    }

    fs::read_to_string(game_dir.join(DOORSTOP_CONFIG))
        .map(|text| text.contains("RemotePlayEnhanced"))
        .unwrap_or(false)
}

pub fn mod_installed(game_dir: &Path) -> bool {
    mod_dir(game_dir).join(MOD_DLL).is_file()
        && mod_dir(game_dir).join(BOOTSTRAP_DLL).is_file()
}

/// Marker written by our deploy. A partial install with a missing or stale
/// doorstop config can then be repaired without treating our own proxy as a
/// foreign loader.
pub fn loader_marker(game_dir: &Path) -> bool {
    mod_dir(game_dir).join(LOADER_MARKER).is_file()
}

pub fn read_capabilities(game_dir: &Path) -> Option<String> {
    fs::read_to_string(capabilities_path(game_dir)).ok()
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct UninstallReport {
    pub mod_removed: bool,
    pub loader_removed: bool,
    pub foreign_loader_kept: bool,
}

/// Removes the standalone loader and the mod folder.
///
/// Only a loader that our marker/config identifies as ours is removed. A
/// foreign `winhttp.dll` is left in place so uninstalling this mod never breaks
/// another mod loader.
pub fn uninstall_bundle(game_dir: &Path) -> io::Result<UninstallReport> {
    if !game_dir.is_dir() {
        return Err(io::Error::new(
            io::ErrorKind::NotFound,
            format!("Game folder does not exist: {}", game_dir.display()),
        ));
    }

    let ours = loader_installed(game_dir) || loader_marker(game_dir);
    let foreign_loader_kept = !ours && game_dir.join(LOADER_DLL).is_file();

    let mod_path = mod_dir(game_dir);
    let mod_removed = if mod_path.exists() {
        fs::remove_dir_all(&mod_path)?;
        true
    } else {
        false
    };

    let mut loader_removed = false;
    if ours {
        for name in [LOADER_DLL, DOORSTOP_CONFIG, DOORSTOP_VERSION] {
            let path = game_dir.join(name);
            if path.exists() {
                fs::remove_file(&path)?;
                loader_removed = true;
            }
        }
    }

    Ok(UninstallReport {
        mod_removed,
        loader_removed,
        foreign_loader_kept,
    })
}

/// Copies a prepared standalone bundle into the game folder.
///
/// Bundle layout:
///
/// ```text
/// winhttp.dll
/// doorstop_config.ini
/// RemotePlayEnhanced/
///   Bootstrap.dll
///   RemotePlayEnhanced.dll
///   0Harmony.dll
/// ```
///
/// The existing `config.cfg` is never overwritten. If `replace_existing` is
/// true and another loader owns `winhttp.dll`, the old proxy and config are
/// renamed to `*.rpe-backup-<timestamp>` before the new ones are written.
pub fn deploy_bundle(
    game_dir: &Path,
    bundle_dir: &Path,
    replace_existing: bool,
) -> io::Result<PathBuf> {
    let source_mod = bundle_dir.join(MOD_FOLDER);
    for required in [
        bundle_dir.join(LOADER_DLL),
        bundle_dir.join(DOORSTOP_CONFIG),
        source_mod.join(BOOTSTRAP_DLL),
        source_mod.join(MOD_DLL),
        source_mod.join(HARMONY_DLL),
    ] {
        if !required.is_file() {
            return Err(io::Error::new(
                io::ErrorKind::NotFound,
                format!("Standalone bundle is missing {}", required.display()),
            ));
        }
    }

    let destination_loader = game_dir.join(LOADER_DLL);
    if destination_loader.exists()
        && !loader_installed(game_dir)
        && !loader_marker(game_dir)
    {
        if !replace_existing {
            return Err(io::Error::new(
                io::ErrorKind::AlreadyExists,
                "A different winhttp.dll proxy is already installed. Close the game, then choose Back up and replace.",
            ));
        }
        backup_existing_loader(game_dir)?;
    }

    fs::create_dir_all(game_dir)?;
    fs::copy(bundle_dir.join(LOADER_DLL), &destination_loader)?;
    fs::copy(
        bundle_dir.join(DOORSTOP_CONFIG),
        game_dir.join(DOORSTOP_CONFIG),
    )?;

    let version_file = bundle_dir.join(DOORSTOP_VERSION);
    if version_file.is_file() {
        fs::copy(version_file, game_dir.join(DOORSTOP_VERSION))?;
    }

    copy_tree(&source_mod, &mod_dir(game_dir), true)?;

    // Remove a stale bootstrap filename from older local test builds.
    let stale = mod_dir(game_dir).join("RemotePlayEnhanced.Bootstrap.dll");
    if stale.exists() {
        let _ = fs::remove_file(stale);
    }

    fs::write(
        mod_dir(game_dir).join(LOADER_MARKER),
        b"Doorstop 4.5; targetAssembly=RemotePlayEnhanced\\Bootstrap.dll\n",
    )?;

    Ok(mod_dir(game_dir))
}

fn backup_existing_loader(game_dir: &Path) -> io::Result<()> {
    let stamp = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|duration| duration.as_millis())
        .unwrap_or(0);

    for name in [LOADER_DLL, DOORSTOP_CONFIG] {
        let path = game_dir.join(name);
        if !path.exists() {
            continue;
        }
        let backup = game_dir.join(format!("{name}.rpe-backup-{stamp}"));
        fs::rename(path, backup)?;
    }

    Ok(())
}

fn copy_tree(source: &Path, destination: &Path, keep_existing_cfg: bool) -> io::Result<()> {
    fs::create_dir_all(destination)?;

    for entry in fs::read_dir(source)? {
        let entry = entry?;
        let source_path = entry.path();
        let file_name = entry.file_name();
        let destination_path = destination.join(&file_name);

        if source_path.is_dir() {
            copy_tree(&source_path, &destination_path, keep_existing_cfg)?;
            continue;
        }

        if keep_existing_cfg && file_name == CONFIG_FILE && destination_path.exists() {
            continue;
        }

        fs::copy(&source_path, &destination_path)?;
    }

    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    #[test]
    fn paths_match_the_standalone_layout() {
        let game = Path::new(r"C:\Games\Cult of the Lamb");
        assert_eq!(
            config_path(game),
            game.join(MOD_FOLDER).join(CONFIG_FILE)
        );
        assert_eq!(
            capabilities_path(game),
            game.join(MOD_FOLDER).join("capabilities.json")
        );
    }

    #[test]
    fn deploy_copies_the_loader_and_mod_bundle() {
        let root = temp_dir("deploy");
        let game = root.join("Cult of the Lamb");
        let bundle = make_bundle(&root);
        fs::create_dir_all(&game).unwrap();
        fs::create_dir_all(mod_dir(&game)).unwrap();
        fs::write(config_path(&game), b"user config").unwrap();

        let deployed = deploy_bundle(&game, &bundle, false).unwrap();
        assert_eq!(deployed, mod_dir(&game));
        assert!(loader_installed(&game));
        assert!(mod_installed(&game));
        assert!(game.join(LOADER_DLL).is_file());
        assert!(game.join(DOORSTOP_CONFIG).is_file());
        assert!(loader_marker(&game));
        assert_eq!(fs::read(config_path(&game)).unwrap(), b"user config");

        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn deploy_backs_up_another_proxy_when_allowed() {
        let root = temp_dir("backup");
        let game = root.join("game");
        let bundle = make_bundle(&root);
        fs::create_dir_all(&game).unwrap();
        fs::write(game.join(LOADER_DLL), b"bepinex proxy").unwrap();
        fs::write(game.join(DOORSTOP_CONFIG), b"targetAssembly=BepInEx").unwrap();

        deploy_bundle(&game, &bundle, true).unwrap();

        assert_eq!(fs::read(game.join(LOADER_DLL)).unwrap(), b"doorstop");
        assert!(loader_installed(&game));
        let backups: Vec<_> = fs::read_dir(&game)
            .unwrap()
            .filter_map(|entry| entry.ok())
            .map(|entry| entry.file_name().to_string_lossy().into_owned())
            .filter(|name| name.contains(".rpe-backup-"))
            .collect();
        assert_eq!(backups.len(), 2, "expected both loader files backed up");

        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn deploy_repairs_a_partial_install_with_our_marker() {
        let root = temp_dir("partial");
        let game = root.join("game");
        let bundle = make_bundle(&root);
        fs::create_dir_all(mod_dir(&game)).unwrap();
        fs::write(game.join(LOADER_DLL), b"old doorstop").unwrap();
        fs::write(mod_dir(&game).join(LOADER_MARKER), b"ours").unwrap();

        deploy_bundle(&game, &bundle, false).unwrap();

        assert_eq!(fs::read(game.join(LOADER_DLL)).unwrap(), b"doorstop");
        assert!(loader_installed(&game));

        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn deploy_refuses_to_clobber_another_proxy() {
        let root = temp_dir("proxy");
        let game = root.join("game");
        let bundle = make_bundle(&root);
        fs::create_dir_all(&game).unwrap();
        fs::write(game.join(LOADER_DLL), b"other loader").unwrap();

        let error = deploy_bundle(&game, &bundle, false).unwrap_err();
        assert_eq!(error.kind(), io::ErrorKind::AlreadyExists);

        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn uninstall_removes_our_loader_and_mod() {
        let root = temp_dir("uninstall");
        let game = root.join("game");
        let bundle = make_bundle(&root);
        fs::create_dir_all(&game).unwrap();
        deploy_bundle(&game, &bundle, false).unwrap();

        let report = uninstall_bundle(&game).unwrap();
        assert!(report.mod_removed);
        assert!(report.loader_removed);
        assert!(!report.foreign_loader_kept);
        assert!(!loader_installed(&game));
        assert!(!mod_installed(&game));
        assert!(!game.join(LOADER_DLL).exists());

        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn uninstall_keeps_a_foreign_loader() {
        let root = temp_dir("uninstall-foreign");
        let game = root.join("game");
        fs::create_dir_all(mod_dir(&game)).unwrap();
        fs::write(mod_dir(&game).join(MOD_DLL), b"mod").unwrap();
        fs::write(game.join(LOADER_DLL), b"other loader").unwrap();

        let report = uninstall_bundle(&game).unwrap();
        assert!(report.mod_removed);
        assert!(!report.loader_removed);
        assert!(report.foreign_loader_kept);
        assert_eq!(fs::read(game.join(LOADER_DLL)).unwrap(), b"other loader");

        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn deploy_reports_a_missing_bundle() {
        let root = temp_dir("missing");
        let game = root.join("game");
        fs::create_dir_all(&game).unwrap();

        let error = deploy_bundle(&game, &root.join("nope"), false).unwrap_err();
        assert_eq!(error.kind(), io::ErrorKind::NotFound);

        let _ = fs::remove_dir_all(root);
    }

    fn make_bundle(root: &Path) -> PathBuf {
        let bundle = root.join("bundle");
        let content = bundle.join(MOD_FOLDER);
        fs::create_dir_all(&content).unwrap();
        fs::write(bundle.join(LOADER_DLL), b"doorstop").unwrap();
        fs::write(
            bundle.join(DOORSTOP_CONFIG),
            b"targetAssembly=RemotePlayEnhanced\\Bootstrap.dll",
        )
        .unwrap();
        fs::write(content.join(BOOTSTRAP_DLL), b"bootstrap").unwrap();
        fs::write(content.join(MOD_DLL), b"mod").unwrap();
        fs::write(content.join(HARMONY_DLL), b"harmony").unwrap();
        bundle
    }

    fn temp_dir(label: &str) -> PathBuf {
        let unique = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "rpe-core-{}-{}-{}",
            label,
            std::process::id(),
            unique
        ));
        fs::create_dir_all(&path).unwrap();
        path
    }
}
