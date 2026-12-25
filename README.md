# FF7EC Offline Server

A personal, non-commercial offline replay server for **Final Fantasy VII Ever Crisis**,
built because the real game servers are shutting down. It does not understand or
re-implement the game's business logic - it plays back exactly what the real servers
once returned for the same request, captured while they were still live.

## How it works

1. **Capture** (while the real servers are up): [mitmproxy](https://mitmproxy.org/) +
   a custom addon (`tools/mitm_ff7ec_addon.py`) intercept the game's
   HTTPS traffic via a hosts-file redirect, recording full request/response pairs to a
   `.mitm` file.
2. **Import**: `tools/export_capture_store.py` converts a `.mitm` capture into this repo's
   `captures/` folder format - one `.meta.json` (status, headers, path) + `.body.bin`
   (raw response bytes) pair per unique `(host, method, path+query)`.
3. **Replay**: `src/Ff7ec.Server` is a small ASP.NET Core/Kestrel app that terminates TLS
   itself (using a self-generated, self-signed CA - see `certs/`) and serves back the
   captured response, verbatim, for any request matching a captured key.
4. **Writable user settings**: solo/co-op party upserts and home-wallpaper changes are
   handled before replay lookup. Their encrypted protobuf request bodies are persisted
   to `data/party-settings.json`, then acknowledged with a generated encrypted cache
   update. Later incoming replay requests are rewritten from that local state before
   their response is returned to the game.

   Story-mode drama selections and milestone results are also persisted to
   `data/story-state.json`. Drama writes immediately update the client's story-selection
   table, and later account snapshots are overlaid with each selection's latest choice.
   This prevents chapter 7/8 branches from reverting to the choices in the old capture.

### Why verbatim replay is enough (no decryption needed)

The real API wraps request/response bodies in an application-layer encryption scheme on
top of TLS (`x-content-encoding-secure`, `x-content-hash`, a rotating `x-token`) that has
not been reverse-engineered. This turns out not to matter for replay: because the server
sends back the **exact bytes and exact headers** the real server sent for that call, any
client-side integrity check the game performs still passes - nothing was tampered with,
it's the same (body, hash) pair the client already saw once during capture. The tradeoff
is that this server cannot generate *new* responses to reflect state changes (completing
a quest, spending currency, etc.) - see Scope below.

### Writable-setting limits

`POST /api/pvt/party/multi/set/upsert`, `POST /api/pvt/party/solo/set/upsert`, and
`POST /api/pvt/user/home/background/setting` are narrow exceptions to read-only replay.
The server stores each accepted request's exact bytes losslessly as Base64, together with
its `x-content-hash`, host, route, user ID, and timestamp. The write is acknowledged with
an immediate client-cache update, then later full user-snapshot replay requests are
decoded and rewritten from the latest local state. The overlay replaces matching party,
party-member, and home-background-setting records in the replayed user tables. Smaller
boot-time responses are left byte-for-byte unchanged. No other game state is changed.

Writes are serialized and the JSON file is replaced atomically after its temporary file
has been flushed to disk. An immediate retry with the same hash and payload as the latest
record for that host/endpoint/user is acknowledged without appending another copy.
Malformed existing JSON is treated as an error rather than discarded. The storage
location is configured by `Ff7ec:DataDirectory`.

Because the client rejects an unencrypted empty response, successful writes reuse the
secure headers from the captured `POST /api/pvt/store/purchase/restart/steam` response.
The server generates a fresh encrypted protobuf body whose `CommonResponse.User.Update`
contains the changed setting rows, with party timestamps capped to the captured replay
clock. This refreshes party and wallpaper screens without triggering the game's daily
rollover check or requiring a restart. That capture must be present for the same user ID;
otherwise the write remains on disk but the server returns HTTP 503.

`POST /api/pvt/dungeon/story/start`, `POST /api/pvt/dungeon/story/end`,
`POST /api/pvt/story/battle/start`, `POST /api/pvt/story/battle/end`,
`POST /api/pvt/character/story/battle/start`, `POST /api/pvt/character/story/battle/end`,
`POST /api/pvt/event/solo/battle/start`, `POST /api/pvt/event/solo/battle/end`,
`POST /api/pvt/story/select/drama`, `POST /api/pvt/story/result`, and
`POST /api/pvt/character/story/result` are also acknowledged with generated secure
responses. They return only the minimal endpoint payload required by the client and do
not update user tables here, so they are not added to the settings store. This lets
replayed story dungeons, battles, dialogue, and already-completed episodes continue
without a captured write.

### Uncaptured writes

Any other `POST /api/pvt/*` request with no captured response is still logged to
`gaps/`, but is then acknowledged with the same kind of minimal secure success
response instead of HTTP 404. The response field is inferred from the request's
single endpoint payload field and left empty; no state is stored. This keeps UI
actions that only notify the server (for example, opening a newly obtained Highwind
collection item) from stalling. Requests whose endpoint field can't be identified
still return 404. Set `Ff7ec:AcknowledgeUnknownWrites` to `false` to disable this.

The acknowledgement reuses the captured `POST /api/pvt/store/purchase/restart/steam`
response as its envelope. If that capture is missing, the server logs
`GENERIC WRITE SKIPPED` and returns 404; recapture that request to fix it.

## Scope: "boot + roam"

This targets booting into the game and browsing already-downloaded content (menus,
roster, inventory) using the account's real captured data - not battles, gacha, or any
flow that requires the server to react to new player actions with novel responses.
Extending coverage just means capturing more real traffic and re-running the importer;
no code changes needed for that.

## Layout

```
Ff7ec.Server.slnx
src/Ff7ec.Octo/         - shared Octo manifest encryption/decryption
src/Ff7ec.Server/       - the replay server (see Program.cs)
tools/export_capture_store.py  - .mitm -> captures/ importer
tools/mitm_ff7ec_addon.py - code-only capture add-on (no embedded account data or keys)
captures/{host}/        - captured response store (see below)
certs/                  - auto-generated CA + leaf cert (created on first run)
gaps/                   - requests with no captured response are logged here for later capture
data/                   - writable opaque party-setting history
launcher/               - one-click scripts (see below)
```

## Source-control safety

Do **not** commit the local `captures/`, `certs/`, `gaps/`, or `data/` directories.
Captures and writable data contain an account-specific numeric user ID, hashes, and
encrypted account-state payloads. The `.pfx` files contain private TLS keys. A root
`.gitignore` excludes these, along with build output and logs. The C# source, launcher
scripts, importer, solution, and README are safe to commit after confirming ignored files
are not force-added.

A clone of the source repository will therefore not contain a playable account snapshot;
each user must privately import their own capture and let the server generate local
certificates.

`src\Ff7ec.Octo` preserves the existing game-wide manifest app key and IV seed,
not account credentials or TLS private keys. Both the server and asset-override
tool use this in-repository project; no CostumeViewer checkout or live service is
needed for manifest encryption/decryption. The library supports the encrypted
AES-with-MD5 SecureFile format used by the override tool's manifest backups and
retains the server's raw SecureFile reading support. The override tool still
requires encrypted manifests.

## Running it

Run commands from the repository root; the repository can be cloned to any drive.
Server storage paths in `appsettings.json` are relative to `src\Ff7ec.Server`, not
the shell's current directory. The launcher resolves its certificate path the same way.
The importer defaults to this repository's `captures` folder.

Private preservation storage is selected automatically by
`launcher\Get-Ff7ecPreservationRoot.ps1`: it tries `E:\FF7EC_Preservation`, then
`C:\FF7EC_Preservation`, then `%LOCALAPPDATA%\FF7EC_Preservation`. Missing drives
are skipped; unwritable locations produce a warning before trying the next folder.
To choose another writable folder, set `FF7EC_PRESERVATION_ROOT` in your user
environment or in every PowerShell window used for capture. An unwritable explicit
choice fails rather than silently storing private data elsewhere. Capture and backup
scripts still accept their explicit `-CaptureRoot`, `-SessionDirectory`, and
`-BackupRoot` parameters. The selected preservation root must be outside the
source repository. Relative `-CaptureRoot` paths are normalized before session
manifests are written, so the finish script can locate the same files.

**One-click (recommended):**
```powershell
.\launcher\Start-Ff7ecOffline.ps1 [-LaunchGame]
```
Starts the server (generating certs on first run), then prompts once for elevation to
install the CA into Windows Trusted Root and redirect the tracked hostnames to
`127.0.0.1` in the hosts file. Pass `-LaunchGame` to also launch FF7EC via Steam
afterward.

```powershell
.\launcher\Stop-Ff7ecOffline.ps1
```
Removes the hosts redirect (one more elevation prompt) so the machine can reach the real
servers again - useful while both this tool and the real servers still exist. The CA is
left installed (harmless) and the server window must be closed manually.

### Optional costume override packages

Overrides are opt-in. A missing or empty `<preservationRoot>\asset-overrides`
folder starts offline mode with original assets, without looking up Steam or
requiring replacement bundles. There is no mandatory Tifa/Yuffie configuration.
Keep packages outside this repository; no game assets are shipped with the source.

Install each package as a separate immediate subfolder:

```text
<preservationRoot>\asset-overrides\
  tifa-019\
    override.json
    replacement.d
  yuffie-008\
    override.json
    replacement.d
```

Each `override.json` describes one original manifest entry and its replacement.
For example, this template needs real values from your own original manifest,
cache bucket `.meta` file, and replacement bundle before it can be installed:

```json
{
  "AssetName": "character/003/model/019.d",
  "ObjectName": "<original manifest objectName>",
  "SourcePath": "replacement.d",
  "SourceSha256": "<64 hexadecimal characters>",
  "OriginalMd5": "<32 hexadecimal characters>",
  "OriginalSize": 0,
  "OriginalCrc": 0,
  "OriginalBucketMetaHex": "<16 hexadecimal characters>",
  "ReplacementCrc": 0
}
```

`OriginalSize` must be positive. CRC values are the Unity uncompressed-content
checksums, not a CRC of the stored encrypted/compressed file. `SourcePath` defaults
to `replacement.d` and must stay inside its package folder. Do not put machine-specific
`GameDirectory` or `StateDirectory` fields in a package. Missing files, invalid
metadata, duplicate asset/object names, and hash mismatches are reported as errors,
not silently skipped.

The launcher discovers FF7EC in Steam's registered libraries only when applying
installed packages. Set `FF7EC_GAME_DIRECTORY` to override discovery. Set
`FF7EC_PRESERVATION_ROOT` in each launcher window to choose private preservation storage,
or pass `-PackageRoot` to the override manager for a different package folder.

Before startup, the tool restores removed packages, recovers interrupted writes,
and applies installed packages while the game is closed. It verifies the source
SHA-256 and original asset metadata, wraps replacements with Octo XOR encryption,
and changes only size, CRC, and MD5 in the manifest. The server composes all active
overrides into one manifest and serves verified copies of their bundles.

Recovery state, original-file backups, and served copies are kept separately under
`data\asset-overrides\<asset-key>`. The key is derived from the logical asset name;
renaming a package folder does not lose its state. Existing `tifa-019`/`yuffie-008`
recovery folders are reused by asset name. Removing a package is safe: the next
Apply/startup restores it from this state without needing the removed bundle or a
Steam lookup when no packages remain. **Do not delete recovery state or backups.**

```powershell
.\launcher\Set-Ff7ecAssetOverride.ps1 Status
.\launcher\Set-Ff7ecAssetOverride.ps1 Apply
.\launcher\Set-Ff7ecAssetOverride.ps1 Restore
.\launcher\Set-Ff7ecAssetOverride.ps1 Restore -AssetName "character/003/model/019.d"
```

Restore works even when a package is missing or malformed. To disable a package
persistently, move its entire folder outside the package root, then run Apply while
the game is closed. Restore alone is temporary: an installed package is reapplied
on the next normal startup. Restore before updating an already-applied package.
`-SkipAssetOverrides` restores tracked overrides and starts with original assets;
`-KeepAssetOverrides` on teardown leaves them applied. Failed startup restores only
overrides newly applied by that launch.

The server and launcher share `Ff7ec:AssetOverride:StateDirectory` in
`appsettings.json`. The server still accepts legacy `StateFile`/`StateFiles` references.
Explicit legacy JSON configurations remain supported with `-ConfigPath`; they are
not discovered or required by default. Direct tool usage is:

```powershell
dotnet run --project .\tools\Ff7ec.AssetOverride -- status `
  --packages '<preservationRoot>\asset-overrides' --state-root '.\data\asset-overrides'
dotnet run --project .\tools\Ff7ec.AssetOverride -- restore --state-root '.\data\asset-overrides'
```

Replace `<preservationRoot>` with the actual private folder. For direct Apply, also
set `FF7EC_GAME_DIRECTORY` or pass `--game '<game-directory>'`.

Synthetic regression checks (including safe launcher mocks for PowerShell 7 and
Windows PowerShell 5.1) run without changing real game files, hosts, or certificates:

```powershell
dotnet run --project .\tests\Ff7ec.AssetOverride.Checks
```

Server checks cover the secure envelope, protobuf parsing, generic write
acknowledgements, and settings overlays using synthetic payloads only:

```powershell
dotnet run --project .\tests\Ff7ec.Server.Checks
```

CI runs both check suites on every pull request.

**Manual:**
```powershell
cd .\src\Ff7ec.Server
dotnet run
```
Then separately install `..\..\certs\ff7ec-offline-ca.cer` into `Cert:\LocalMachine\Root` and
add hosts file entries for the hostnames listed in `appsettings.json` -> `Ff7ec:Hostnames`.

## Importing a new capture

For the complete live-server refresh procedure, including mitmproxy, Frida,
private storage, import, writable-overlay handling, and offline validation, see
[CAPTURE-REFRESH.md](CAPTURE-REFRESH.md). It uses the PowerShell scripts under
`launcher/` to create a fresh capture session and verify its account snapshot
before importing; no capture paths or session variables need to be copied
between terminal windows.

For the capture checklist, continue to Home until it has loaded, then open the
co-op party screen and wait for it to load before exiting the game. Home alone
refreshes the title account snapshot, but does not establish co-op party coverage:
offline testing of a Home-only capture encountered a missing
`POST /api/pvt/notice/check` response when opening co-op party. Browsing other
screens is optional and captures extra endpoint coverage. The finish script
verifies the fresh title account snapshot before importing; separately validate
Home and co-op party offline and check for new replay gaps.

```powershell
python tools\export_capture_store.py path\to\capture.mitm --out captures
```
Safe to re-run after every capture session - later captures overwrite the stored
response for the same `(host, method, path+query)` key, so this only ever adds or
refreshes coverage. Restart the server (or re-run `dotnet run`) to pick up new captures.

## Filling gaps

Any request the server doesn't have a captured response for is logged to `gaps/` (full
headers + body). Uncaptured `POST /api/pvt/*` writes are then acknowledged as described in
[Uncaptured writes](#uncaptured-writes); every other missing request returns HTTP 404.
Check that folder to see what's still missing,
then capture more real traffic covering those calls before the real servers disappear.

## Decoding a body

To see what a request or response contains (for example, to map an endpoint before
writing a handler for it), decode its `.body.bin` without starting the server:

```powershell
dotnet run --project src\Ff7ec.Server -- decode gaps\<name>.body.bin
dotnet run --project src\Ff7ec.Server -- decode captures\<host>\<name>.meta.json
```

The decoder decrypts and decompresses the body and prints its protobuf fields as an
indented tree: varints, strings, nested messages, packed varints, or hex for opaque
bytes. Known response fields (`CommonResponse`, its user tables) are labeled. The key is chosen
from the sibling file: `.request.json` (gap) means a client request, `.meta.json`
(capture) means a server response. Use `--key client|server` to override.

The account user ID is read from the sibling file's `user_id` query parameter and
printed as `<user_id>`; pass `--user-id N` when there is no sibling file. Other
private values, such as session tokens in request strings, are **not** redacted:
review the output before sharing it. Run with `--help` for all options.

## Current status (2026-09-11)

The final Steam client (**version 4.0.0, build 24813881**) has been captured and validated
against this server. The capture store now contains **12 responses** across three hosts:

- Main API: boot check, authentication/session, title/account snapshot, notice check,
  announcements, and Steam purchase recovery.
- Octo API: initial manifest, final revision **366** delta, and revision lookup.
- Master data: the final global and English content-addressed JSON catalogs.

End-to-end validation succeeded with the real final client: cold boot, title-to-home, and
Growth -> Characters -> Character Stream all worked against the local server with **zero
replay gaps**. The application-layer encrypted API responses were replayed unchanged.

The definitive raw captures are stored outside this repo at:

- `<preservationRoot>\work\capture_final_24813881.mitm`
- `<preservationRoot>\work\capture_final_24813881_second.mitm`

They contain private account/session traffic and should not be published. The imported
response store is likewise intended only for the account that produced the capture.

### Final IL2CPP dump

The final-build dump is at
`<preservationRoot>\work\il2cpp_dump_final_24813881\` and contains `dump.cs` plus
157 `DummyDll` files (156 assemblies and `__Generated`). The source memory image was
captured from the live process at base `0x7ff92fa20000` with zero unreadable pages.
See `DUMP_NOTES.txt` in that directory for hashes and exact build metadata.

### No-admin validation path

For validation, machine-wide hosts changes were avoided. The final client was launched
through Steam and `<preservationRoot>\work\redirect_dns.js` was injected with Frida;
it redirects only the five configured FF7EC API/asset host resolutions and connections to localhost.
The offline CA was installed in the current user's root store with:

```powershell
certutil.exe -user -addstore -f Root .\certs\ff7ec-offline-ca.cer
```

The regular `Start-Ff7ecOffline.ps1` launcher remains the simpler permanent setup when an
administrator can approve its hosts-file update. The Frida path is useful for testing
without changing system-wide DNS resolution.
