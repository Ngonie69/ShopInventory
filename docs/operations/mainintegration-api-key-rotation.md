# Rotating the MainIntegration API key

ShopInventory.Web calls the API with the key named `MainIntegration` (role ApiUser, and only the
routes listed below). The Web sends it as `X-API-Key` on every call. Once the key's `ExpiresAt` passes, the API refuses it:
- Signed-in pages keep working, because the user's token is sent beside the key and authorises the call.
  The API still logs `Invalid API key attempt from IP: ::1` on every one of those calls.
- The Web's own background work sends the key alone and gets HTTP 401. That includes the POD report,
  statement and van report emails (Quartz jobs inside the Web). The POD report stopped this way on
  2026-07-08.

The `api-keys` check on `/api/health` turns **Degraded** 14 days before a key expires, and
**Unhealthy** once it has expired.

| Key | Expires | Degraded from |
|---|---|---|
| MainIntegration now | 2027-01-10 01:59 CAT (`2027-01-09T23:59:59Z`) | 2026-12-27 |
| After this rotation | main's new `ExpiresAt`, at most 90 days out | 14 days before that |

So far the key has only been renewed by moving the date in `appsettings.json` (July and October 2026).
The key value itself has not changed. This rotation replaces the value.

## Where the key lives

Check this with `Inspect` before each rotation. It only reads.

1. **The API, in each slot's `web.config`.** `Security__ApiKeys__0__Key` and `__ExpiresAt` hold the
   key. Its name and roles come from index 0 of `ShopInventory/appsettings.json`. The slots are
   `C:\inetpub\ShopInventory-API-Blue` and `-Green`, plus `ShopInventory-API` if it still runs the API.
2. **The Web, in each slot's `web.config`.** The variable is `ApiSettings__ApiKey`, in
   `ShopInventory-Web-Blue` and `-Green` (and `ShopInventory-Web` if it still runs the Web). The Web
   reads it once, at start-up. The POD report email job is `PodReportEmailJob` inside the Web. There is
   no separate job holding a key.
3. **The deploy's expiry.** On every API deploy, `Update-Production.ps1` (`Resolve-ApiKeyExpiry`)
   reads MainIntegration's index (0) and `ExpiresAt` from main's `appsettings.json`. It writes that
   date into `Security__ApiKeys__0__ExpiresAt` in the new slot and the live slot. It saves the live
   slot only when the value differs, and it never touches the key itself. A deploy copies the live
   slot's `web.config` into the new slot, for the API and the Web, so the keys survive deploys.
4. **Nothing else.**
   - KefShop's tills and the mobile app sign in with user tokens.
   - The Fiscalisation bridge and TransferEventListener have keys of their own.
   - Only local development uses `API_KEY_MAIN` (`docker-compose.yml`) and the user secret that
     `scripts/compare_special_price_sync.py` reads.

   On the server, `Inspect` looks for the key value in:
   - every IIS site's `web.config` and `appsettings*.json`;
   - scheduled tasks and the scripts they run;
   - machine environment variables.

   It lists any match by fingerprint.

## Why there is no gap

`AuthService.ValidateApiKey` finds a key by its value, not by its name. So two keys named
`MainIntegration` both work, both with the role ApiUser and the same routes. The rate limiter and the `api-keys` check
accept both. `ShopInventory.Tests/MainIntegrationKeyRotationTests.cs` tests this against the shipped
`appsettings.json`.

The deploy stamps main's date onto index 0. So the new key goes into index 0, and the old key moves
to a spare index until it is retired. The spare index is 3, or 4 if the TransferEventListener
rotation has left its key at 3. While it waits there, the old key carries its own name, roles and
expiry in `web.config`.

Main's `appsettings.json` gets the new date **before** `AddKey` (step 0 below). That makes every
deploy harmless, whenever it runs:
- **Before `AddKey`:** the deploy writes the new date onto the old key. Nothing expires if the rotation
  slips, and the old key is still retired later.
- **After `AddKey`:** the deploy writes the date the new key already has, and leaves the live API alone.

`AddKey` refuses unless the checkout and `origin/main` have the same date, 45 to 90 days away.

`scripts/Test-RotateMainIntegrationApiKey.ps1` runs the whole rotation against fake sites, including
the automatic undo. It runs in the Tests workflow.

## What it costs

- **The live API restarts twice**, at `AddKey` and `RetireOldKey`. Each restart takes about 10 s, or
  up to 35 s. The Web's calls wait, its notification connections reconnect, and TransferEventListener
  retries.
- **The live Web restarts once**, at `SwitchWeb`. That also takes about 10–35 s.
  - Every open page loses its connection and reloads itself.
  - People stay signed in: their token is in the browser, and the Web keeps its data-protection keys
    in its database.
  - Anything typed but not yet saved on an open page is lost.
  - This is the same as the nightly 03:00 pool recycle or a deploy.

Run the steps after 19:45 CAT. By then the shops are closed and the 19:30 deploy has finished. The
script refuses while a deploy is running. Avoid the minute a POD or van report email is due, because
a send that is cut off may be retried. The steps take about 15 minutes in one evening. They can also
be days apart, because the old key works until `RetireOldKey`.

## Steps

**0. Put the new date in main.**
- Make a one-line PR to `ShopInventory/appsettings.json` that sets MainIntegration's `ExpiresAt` to
  the merge day + 90 days − 1 s, in UTC. For example, merged on 2026-12-14, the date is
  `2027-03-13T23:59:59Z`.
- Run `AddKey` within 45 days of the merge. The script also refuses a date more than 90 days away.
- Once merged, it deploys at 19:30 CAT, and `api-keys` shows the new date on the current key. That
  deploy saves the live API's `web.config`, so the live API restarts once, as with every renewal.

**Steps 1–4** are each a separate run, from a checkout of this repository on the laptop with main
pulled.
- You type the KEFALOS login at the prompt, and the step runs on `10.10.10.9` over `Invoke-Command`.
- Each run checks the state it expects first. If the state is wrong, it stops and changes nothing.
- Before saving any `web.config`, the script makes a backup beside it named `web.config.bak-<time>`.
- Key values are never printed. The script shows `sha256:xxxxxxxx` fingerprints instead.

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\Rotate-MainIntegrationApiKey.ps1 -Step Inspect -ComputerName 10.10.10.9
```

| # | `-Step` | Changes | Proves | Undo |
|---|---|---|---|---|
| 1 | `Inspect` | Nothing. | Shows which key the API and each Web slot use, and whether index 0 holds main's date. Lists other files holding the key and today's refused loopback keys in the API log. Says which step is next. | n/a |
| 2 | `AddKey` | Copies the old key to the spare index. Writes a new key with main's date into index 0 of every API `web.config`. The live API restarts. | The API comes back as a new process and accepts both keys (`GET /api/RateLimit/check` answers 200 to each). | Automatic if the old key is refused: the backups go back. Otherwise copy the printed backups back. The Web was never touched. |
| 3 | `SwitchWeb` | Writes the new key into every Web `web.config`. The live Web restarts. | The Web comes back as a new process and passes `/health/deploy-ready`. Then, for 3 minutes, the API log shows no `Invalid API key attempt` from loopback. **Sign in and open a page or two during the watch.** Signed-in calls carry the Web's key, so a wrong key shows up here. | Automatic if a loopback key is refused: the Web goes back to the old key. Otherwise copy the printed backups back. |
| 4 | `RetireOldKey` | Removes the spare index's variables from every API `web.config`. The live API restarts. | The Web's key gets 200 and the old key 401. For 3 minutes the API log shows no loopback refusals. `api-keys` lists one MainIntegration key with main's date. | Automatic if the Web's key is refused or something still sends the old key: the old key goes back. |
| 5 | | | `https://sis.kefaloscheese.com/api/health` shows `api-keys` Healthy, with one `MainIntegration` entry and the new date. The script prints this from the laptop after every step. If it says Degraded, check whether the cause is TransferEventListener's own key. | |

`SwitchWeb` refuses to run if any API slot lacks the new key. Traffic switched back to that slot would
refuse the Web.

`RetireOldKey` refuses to run in three cases:
- a Web slot is not on the new key;
- the live Web has not started since its `web.config` was saved;
- the old key sits anywhere but the spare index.

`RetireOldKey` checks that a retired key is refused, and that check is itself logged as a loopback
refusal. A later `Inspect` counts it.

## Keeping only the key's hash on the API

`HashKey` replaces the key in every API `web.config` with its SHA-256 (`sha256:` and 64 hex digits). The
API can check a key against that, and a copy of the file no longer gives the key away. The Web keeps the
plain key, because it has to send it.

- Run it once, when no rotation is under way. It refuses if an API slot's build cannot read hashed keys.
- The live API restarts once, and the step checks that the Web's key is still accepted. If it is refused,
  the backups go back.
- **The backups it leaves still hold the plain key.** Delete them once the step has succeeded.
- `AddKey` writes the next key in the plain, so run `HashKey` again after each rotation's `RetireOldKey`.

## What the key may call

The key sent alone reaches only the GET routes in `Security:ApiKeyRoutes:MainIntegration` in
`ShopInventory/appsettings.json`: what the Web's report emails and the customer portal read. Pages a
person is signed in to are judged by that person's token.

A new background job may need another route. The refusal is a warning in the API log that ends "not one of
its routes". Add the route in `appsettings.json`. To fix a server at once, set
`Security__ApiKeyRoutes__MainIntegration__<next free number>` in the live API's `web.config`.

## Alongside the TransferEventListener rotation

`docs/operations/transfer-listener-api-key-rotation.md` rotates the listener's key in the same API
`web.config` files.
- Run one script at a time, and let each step finish. Either order works, because each script picks an
  index no other entry uses.
- Each API save restarts the live API. Both rotations on one evening means four API restarts.
- Next quarter, pick the two dates close together, so both rotations fit in one evening.

## Next time

- The key comes round about every 90 days, and `api-keys` gives 14 days' warning.
- The steps are the same each time: the new key goes into index 0, and the old one to the spare index.
- If there is no time to rotate, step 0 alone (a date-only renewal, as in October) keeps the key
  working. The key value stays the same.

## Related

- `ApiRateLimiting.AddApiRateLimiting` builds its lookup with `ToDictionary` on the key **value**.
  If two active entries carry the same value, the API will not start. The script always mints a fresh
  value. Never paste the same key into two indexes by hand.
- [`github-actions-deploy-runner.md`](github-actions-deploy-runner.md) covers what a restart costs and
  when the deploy saves the live slot's `web.config`.
