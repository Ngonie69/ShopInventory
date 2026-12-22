# Rotating the TransferEventListener API key

TransferEventListener (IIS site on `10.10.10.9`, port 5050) calls the API with its own key, named
`TransferEventListener`. It calls the API to post stock-transfer lines to
`/api/DesktopIntegration/webhook/transfer-event`, and every 5 minutes to read
`/api/DesktopIntegration/stock/monitored-warehouses`. Once the key's `ExpiresAt` passes, both calls
get HTTP 401. The listener keeps the lines queued, but no transfer reaches the tills until the key is
replaced.

Those are the only two routes the key is accepted on. They are listed by the key's name in
`Security:ApiKeyRoutes` in `ShopInventory/appsettings.json`, so a rotated key is covered with no extra
step. If the listener is to call another route, add it there first.

The `api-keys` check on `/api/health` turns **Degraded** 14 days before a key expires. It turns
**Unhealthy** once a key has expired. The Web shows this as "System degraded: api-keys". A deploy
does not cause it.

| Key | Expires | Degraded from |
|---|---|---|
| TransferEventListener (installed 2026-09-18) | 2026-12-17 01:59 CAT | 2026-12-03 |
| After this rotation | 90 days after the AddKey run, 01:59 CAT | 14 days before that |

## Where the key lives

Check this with `Inspect` before each rotation, because it only reads.

1. **The API, in each slot's `web.config`.** The key is the `Security:ApiKeys` entry named
   `TransferEventListener`, set as environment variables:
   - `Security__ApiKeys__<n>__Name`
   - `__Key`
   - `__Roles__0` = `ApiUser`
   - `__IsActive`
   - `__ExpiresAt`

   The slots are `C:\inetpub\ShopInventory-API-Blue` and `-Green`, plus `ShopInventory-API` if it still
   runs the API.

   `appsettings.json` names index 2 `TransferEventListener` with an empty key. Arrays bind by
   position, so whatever sets index 2 in `web.config` fills that entry in. A deploy copies the live
   slot's `web.config` into the new slot, so the keys survive a deploy, even one in the middle of
   the rotation.

   The server-only `appsettings.Production.json` has had no `Security:ApiKeys` entries so far. If
   `Inspect` reports some, stop and read them first.
2. **The listener, in `C:\inetpub\TransferEventListener\web.config`.** The variable is
   `DesktopIntegration__ApiKey`. The listener's own deploy (`deploy-production.ps1` in the
   TransferEventListener repo) keeps it. The repo's `appsettings.json` leaves the key empty.

Nothing else holds it. `Inspect` searches every other IIS site's `web.config` and `appsettings*.json`
for the key value and lists any match.

## Why there is no gap

`AuthService.ValidateApiKey` finds a key by its value, not by its name. So two keys can both be
named `TransferEventListener`, and both are accepted until one expires or is removed.

Two other parts of the API also see both keys, and neither gets in the way:
- Rate limiting puts both keys in one bucket, because the bucket is chosen by name.
- The `api-keys` health check lists both keys. It stays Degraded until the old key is gone.

`ShopInventory.Tests/ApiKeyRotationTests.cs` tests these behaviours.

The rotation adds the new key next to the old one, then moves the listener over, then removes the
old key. The listener's key is accepted at every moment of that sequence.

**What it costs:**
- The live API restarts twice, at steps 2 and 4. Saving a `web.config` restarts the app. The
  script measures how long the API takes to come back.
- The listener restarts once, at step 3. It keeps its queued lines across a restart.

Run steps 2 and 4 when the Web is quiet. The two steps can be minutes apart or days apart.

## Steps

Each step is a separate run from a checkout of this repository on the laptop. You type the KEFALOS
login in the terminal, and the step runs on `.9` over `Invoke-Command`. Each run checks the state it
expects first. If the state is wrong, it stops and changes nothing.

Before saving any `web.config`, the script makes a backup beside it named `web.config.bak-<time>`.
Key values are never printed. The script shows `sha256:xxxxxxxx` fingerprints instead.

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\Rotate-TransferListenerApiKey.ps1 -Step Inspect -ComputerName 10.10.10.9
```

| # | `-Step` | Changes | Proves | Undo |
|---|---|---|---|---|
| 1 | `Inspect` | Nothing. | Lists which index holds the key, which key the listener uses, the index a new key would take, and any other file holding the key. | n/a |
| 2 | `AddKey` | Mints a key with a new 90-day expiry and writes it into every API `web.config` at a free index (3 this time). The old key stays. Live API restarts. | The API comes back as a new process. `GET monitored-warehouses` answers 200 with the new key and with the old one. An empty line posted to the webhook with the new key gets 400, so the key authenticated and nothing was written. | Copy the printed backups back. The listener was never touched. |
| 3 | `SwitchListener` | Writes the new key into the listener's `web.config`. Only the listener restarts. | The listener restarted, then read its warehouse list from the API with the new key (`:5050/api/Transfer/warehouses` shows `source: ShopInventory` with `syncedUtc` after the restart). It also reports the first SAP poll after the restart. That poll tests the listener's SAP login, not the key. | Automatic if the API refuses the new key: the old `web.config` is put back. By hand: copy the printed backup back. |
| 4 | `RetireOldKey` | Removes every variable of the old key's index from every API `web.config`. Live API restarts. | The old key gets 401, and the new key gets 200. `api-keys` is Healthy. The listener's next 5-minute read succeeds against the restarted API. | Copy the printed backups back. The old key works until its own expiry. |
| 5 | | | `https://sis.kefaloscheese.com/api/health` shows `api-keys` Healthy, with one `TransferEventListener` entry and the new expiry. The script prints this from the laptop after every step. | |

Step 4 refuses to run in three cases:
- The listener is not on the newest key.
- The listener has not shown a successful call to the API since its `web.config` was saved.
- Some slot does not hold the new key. Traffic switched back to that slot would refuse the listener.

`HashKey` is a step of its own, for when no rotation is under way. It replaces the listener's key in every
API `web.config` with its SHA-256, so a copy of the file no longer gives the key away. The live API
restarts once, and the backups go back if the listener's key is then refused. The backups it leaves still
hold the plain key: delete them once the step has succeeded. `AddKey` writes the next key in the plain, so
run `HashKey` again after each rotation.

## Next time

The next rotation uses the same four steps, and the new key goes back to index 2. AuthService's
policy caps a key at 90 days, so the rotation comes round about once a quarter. The health check
gives 14 days' warning.

`scripts/Test-RotateTransferListenerApiKey.ps1` runs the four steps twice, on fake sites, in pwsh and
in Windows PowerShell 5.1: the first time from index 2 to 3, the second back to 2. The CI
`deploy-script` job runs it under both shells. Run it after any change to the script: the steps run
on the server in 5.1, and an edit can pass in pwsh and still refuse every step there.

`scripts/Set-TransferListenerApiKey.ps1` is the older one-shot version. It replaces the key in
place, with one API restart. The listener then gets 401 until it is switched over, about two
minutes, and the queued lines go through afterwards. Use it only for a first install, or once the
old key has already expired.

## Related

- `MainIntegration` expires 2027-01-10 01:59 CAT, so `api-keys` goes Degraded again from about
  2026-12-27. That key is used by the Web and the POD report job. Its expiry comes from
  `appsettings.json` and is set by `Update-Production.ps1` (`Resolve-ApiKeyExpiry`). Rotating it is
  a separate job.
- `ApiRateLimiting.AddApiRateLimiting` builds its lookup with `ToDictionary` on the key **value**.
  If two active entries carry the same value, the API will not start. The script always mints a
  fresh value, so this cannot happen during a rotation. Never paste the same key into two
  indexes by hand.
