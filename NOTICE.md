# Third-party components

## Syncthing

GameSyncHub bundles and launches the official Syncthing build (v2.1.7,
windows-amd64) as a separate process and does not link against its code.

- Project: https://syncthing.net
- License: Mozilla Public License 2.0
- The license text and author list distributed with the executable are
  `runtime/LICENSE.txt` and `runtime/AUTHORS.txt`.

The executable is not stored in this repository; `scripts/fetch-runtime.ps1`
downloads the official release and verifies its SHA-256 before use.

## Newtonsoft.Json

Used for configuration and REST payloads.

- Project: https://www.newtonsoft.com/json
- License: MIT
