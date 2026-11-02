/**
 * The single place the dev server port is defined.
 *
 * Astro reads it for the dev server, free-port.mjs uses it to clear the port
 * before booting, and src-tauri/tauri.conf.json has to repeat the number as
 * `devUrl` because that file cannot import JavaScript.
 */
export const DEV_PORT = 4322;
