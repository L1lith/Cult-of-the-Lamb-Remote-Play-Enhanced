//! Self-updates.
//!
//! The webview is not given the updater plugin's JavaScript bindings: an update
//! replaces the binary, so the UI reaches the updater through two explicit
//! commands instead. Updates are verified against the minisign public key in
//! `tauri.conf.json` before anything is installed.

use std::sync::Mutex;

use serde::Serialize;
use tauri::{AppHandle, Emitter, State};
use tauri_plugin_updater::{Update, UpdaterExt};

/// Download progress emitted to the frontend.
pub const UPDATE_PROGRESS: &str = "update://progress";

/// The update found by the last check, held until the user installs it.
#[derive(Default)]
pub struct PendingUpdate(Mutex<Option<Update>>);

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateInfo {
    pub version: String,
    /// Release notes filled from the release body by tauri-action.
    pub notes: String,
    /// RFC 3339 date, when the release provides one.
    pub date: Option<String>,
}

/// Three-valued result: `update: None, error: None` means up to date;
/// a set `error` means the check itself could not be completed.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UpdateCheck {
    pub current_version: String,
    pub update: Option<UpdateInfo>,
    pub error: Option<String>,
}

fn development_build() -> bool {
    cfg!(debug_assertions)
}

const DEV_BUILD_NOTE: &str =
    "This is a development build, so it does not check for updates. Run a release build to test them.";

#[tauri::command]
pub async fn check_for_updates(
    app: AppHandle,
    pending: State<'_, PendingUpdate>,
) -> Result<UpdateCheck, String> {
    Ok(check_impl(&app, &pending).await)
}

pub async fn check_impl(app: &AppHandle, pending: &PendingUpdate) -> UpdateCheck {
    let current_version = app.package_info().version.to_string();

    if development_build() {
        return UpdateCheck {
            current_version,
            update: None,
            error: Some(DEV_BUILD_NOTE.to_string()),
        };
    }

    let updater = match app.updater() {
        Ok(updater) => updater,
        Err(err) => {
            return UpdateCheck {
                current_version,
                update: None,
                error: Some(format!("The updater is not configured: {err}")),
            };
        }
    };

    match updater.check().await {
        Ok(Some(update)) => {
            let info = UpdateInfo {
                version: update.version.clone(),
                notes: update.body.clone().unwrap_or_default(),
                date: update.date.map(|date| date.to_string()),
            };
            // Hold the exact update that was described to the user.
            *pending.0.lock().unwrap_or_else(|p| p.into_inner()) = Some(update);
            UpdateCheck {
                current_version,
                update: Some(info),
                error: None,
            }
        }
        Ok(None) => UpdateCheck {
            current_version,
            update: None,
            error: None,
        },
        Err(err) => UpdateCheck {
            current_version,
            update: None,
            error: Some(describe(&err)),
        },
    }
}

#[tauri::command]
pub async fn install_update(
    app: AppHandle,
    pending: State<'_, PendingUpdate>,
) -> Result<(), String> {
    install_impl(&app, &pending).await
}

pub async fn install_impl(app: &AppHandle, pending: &PendingUpdate) -> Result<(), String> {
    if development_build() {
        return Err(DEV_BUILD_NOTE.to_string());
    }

    // Take the pending update so a second click cannot start a second download.
    let update = pending
        .0
        .lock()
        .unwrap_or_else(|p| p.into_inner())
        .take()
        .ok_or_else(|| "No update has been checked for yet. Check first, then install.".to_string())?;

    let announced = update.version.clone();
    let handle = app.clone();
    let mut downloaded: u64 = 0;
    let mut announced_bytes: u64 = 0;

    let result = update
        .download_and_install(
            |chunk_length, content_length| {
                downloaded += chunk_length as u64;
                if downloaded - announced_bytes >= 1024 * 1024
                    || content_length == Some(downloaded)
                {
                    announced_bytes = downloaded;
                    let _ = handle.emit(
                        UPDATE_PROGRESS,
                        Progress::Downloading {
                            downloaded,
                            total: content_length,
                        },
                    );
                }
            },
            || {
                let _ = handle.emit(UPDATE_PROGRESS, Progress::Installing);
            },
        )
        .await;

    if let Err(err) = result {
        // Put it back so a transient failure can be retried without re-checking.
        *pending.0.lock().unwrap_or_else(|p| p.into_inner()) = Some(update);
        return Err(format!("Could not install {announced}: {}", describe(&err)));
    }

    // On Windows the installer has replaced the files; on macOS/Linux the
    // bundle has been swapped underneath the process. Never returns.
    app.restart();
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase", tag = "phase")]
pub enum Progress {
    Downloading { downloaded: u64, total: Option<u64> },
    Installing,
}

fn describe(err: &tauri_plugin_updater::Error) -> String {
    let text = err.to_string();
    let first = text.lines().next().unwrap_or("").trim().to_string();
    if first.is_empty() {
        "the update check failed".to_string()
    } else {
        first
    }
}
