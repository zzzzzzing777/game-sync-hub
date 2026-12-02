# Syncthing runtime (not stored in the repository)

GameSyncHub uses the official Syncthing v2.1.7 `windows-amd64` build as its
sync engine. The executable is ~14 MB, so it is not committed; either download
it with the script below or unpack it from a GameSyncHub release.

## Get it

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\fetch-runtime.ps1
```

The script downloads

    https://github.com/syncthing/syncthing/releases/download/v2.1.7/syncthing-windows-amd64-v2.1.7.zip

checks the SHA-256 of the zip, extracts `syncthing.exe`, checks its SHA-256 and
places it in this folder next to `LICENSE.txt` and `AUTHORS.txt`. It needs no
administrator rights.

## Pinned build

| | |
|---|---|
| Version | v2.1.7, windows-amd64 |
| Zip SHA-256 | `3ce7da770f546a8d02b65b2e7ee31f2a3b8b7c3f990ede045590cca4172ecfe1` |
| syncthing.exe SHA-256 | `cd9aea20afda2b9bdba5aff2e6ac964ed5c2e741ed4ceb48ad9e1be096ca7891` |
| Signing key | Syncthing release key `FBA2E162F2F44657B38F0309E5665F9BD5970C47` |

`scripts\network-init.ps1` refuses to open the firewall unless the executable's
SHA-256 matches the value above, so a replaced or different build cannot get an
elevated firewall rule.

## License

Syncthing is licensed under the Mozilla Public License 2.0; see `LICENSE.txt`.
Its author list is in `AUTHORS.txt`. Both files are distributed unchanged.
