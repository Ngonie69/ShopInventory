# WhatsApp in production

How the WhatsApp operator console is turned on for the live estate, and what to check when it stops
working. Sending invoices to customers rides on the same gateway; see
[Customer documents](#customer-documents). For starting OpenWA on a developer machine, see
[openwa-windows-startup.md](openwa-windows-startup.md).

## What has to be true

Five things, and the console only reports the first two. The other three fail silently, which is why
each has a check of its own below.

| | Must be true | What it looks like when it is not |
|---|---|---|
| 1 | OpenWA is running and reachable from the API | Gateway reads **Unreachable** |
| 2 | `OpenWA__*` is set on the API | Every action fails with *WhatsApp integration is disabled* |
| 3 | A session is paired to the business handset | Session sits at `qr_ready` or `disconnected` |
| 4 | OpenWA holds a webhook aimed at this API | **Session looks perfectly healthy and the inbox stays empty** |
| 5 | That webhook's secret matches `OpenWA__WebhookSecret` | Same as 4, plus `WhatsApp.InvalidWebhookSignature` in the API log |

Rows 4 and 5 are the ones that cost time. A paired session shows connected, the gateway shows ok,
the console shows no error anywhere, and not one message arrives — because OpenWA posts events only
to webhooks registered against that session, and it will not tell anybody it has none.

The API now registers that webhook itself whenever a session is created or started, and the console
shows a **Delivery** row beside the selected session saying whether OpenWA is actually holding it.

## Topology

OpenWA runs on **10.10.10.9 only**.

WhatsApp Web allows one linked browser session per number. A second OpenWA instance paired to the
same number fights the first for it: both flap between connected and disconnected and inbound
messages land on whichever won the race. So there is one gateway, and only .9's API talks to it:

```
  10.10.10.9                                  10.10.10.58
  ┌──────────────────────────────┐            ┌──────────────────────────┐
  │ IIS  ShopInventory-API :5106 │            │ No OpenWA__* settings.   │
  │ IIS  ShopInventory-Web  :5107│            │ A WhatsApp request it    │
  │                              │            │ serves answers "WhatsApp │
  │ OpenWA (Node + Chrome) :2785 │            │ integration is disabled" │
  └──────────────────────────────┘            └──────────────────────────┘
            ▲        │
            │        └─ webhook → http://10.10.10.9:5106/api/whatsapp/webhook/openwa
            └────────── OpenWA__BaseUrl = http://10.10.10.9:2785 (on .9 only)
```

.58 was left unconfigured on purpose on 2026-10-07. If it is ever configured, point it at
`http://10.10.10.9:2785` and pin its `-WebhookPublicUrl` to .9's URL as well: OpenWA matches webhooks
by URL alone, so a per-node URL registers a second webhook and delivers every message twice. If .9 is
down, WhatsApp is down; the rest of the app is not.

## Install

Once, on 10.10.10.9, in an elevated PowerShell.

OpenWA is a git submodule and a plain clone leaves it empty:

```bash
git -C C:\path\to\ShopInventory submodule update --init --recursive
```

Then:

```bash
.\scripts\Install-OpenWAProduction.ps1
```

That checks Node 20+, builds `dist\main.js`, installs the Chrome for Testing build its Puppeteer
expects (see [The gateway's Chrome](#the-gateways-chrome)), writes a production `OpenWA\.env`, starts
the service, registers the `ShopInventory-OpenWA` boot task, and firewalls port 2785 to the two API
nodes. It is re-runnable: an existing install keeps its data directory, its API key and its paired
session.

OpenWA mints a random admin API key on first start under `NODE_ENV=production` and writes it to
`OpenWA\data\.api-key`; read it there. Since Ngonie69/OpenWA#8 the startup log shows only its first
12 characters.

### Upgrading OpenWA

On 10.10.10.9, after the ShopInventory commit that moves the `OpenWA` pointer is on the checkout
there, run these in an elevated PowerShell:

```bash
git -C C:\path\to\ShopInventory submodule update --init OpenWA
```

```bash
.\scripts\Install-OpenWAProduction.ps1
```

From outside the checkout, launch it with `-File` instead:

```bash
powershell -ExecutionPolicy Bypass -File C:\ShopInventory\scripts\Install-OpenWAProduction.ps1
```

Before ShopInventory#763 that form failed at once under Windows PowerShell 5.1 with
`Split-Path : Cannot bind argument to parameter 'Path' because it is an empty string`. 5.1 leaves
`$PSScriptRoot` empty in a parameter's default value under `-File`, and every OpenWA script used it to
find the checkout. On an older checkout, run the script in-process and name the checkout yourself:
`& C:\ShopInventory\scripts\Install-OpenWAProduction.ps1 -RepositoryRoot C:\ShopInventory`.

The installer keeps stamps of the commit it built and of the `package-lock.json` and
`OpenWA\patches\*.patch` it installed from, and does only what changed:

- **A new commit.** It rebuilds while the gateway keeps running, then restarts it.
- **A new `package-lock.json` or patch.** It stops the gateway, because `npm ci` replaces files it
  holds open, then installs, builds and starts it. `npm ci` applies `OpenWA\patches` (patch-package)
  and fails if a patch no longer applies, which leaves the gateway stopped: see
  `OpenWA\patches\README.md`. The whatsapp-web.js patch (OpenWA#8) is what makes document sends work
  and gives every sent and received message its id. It replaces the hand edit made to `Utils.js` on .9
  on 2026-10-16.
- **A changed `.env`.** It restarts the gateway.
- **A Puppeteer that expects another Chrome.** It installs that Chrome for Testing build, points
  `.env` at it, and restarts the gateway. The first switch costs a QR scan: see below.
- **Nothing changed.** It leaves the gateway running.

A restart goes through the `ShopInventory-OpenWA` boot task, so the gateway runs as SYSTEM and
outlives your session. Every session that was running is started again by the gateway itself, three
seconds apart, and a paired one reconnects without a new QR code. A session someone pressed **Stop**
on stays stopped. (Before Ngonie69/OpenWA#3 the gateway started nothing: every restart left every
session `disconnected` until someone pressed **Start**.)

The boot task runs `scripts\Run-OpenWA.ps1` from this checkout, and a running task keeps the copy
it started with. A change to that script takes effect the next time the task starts. That happens
on an installer run that restarts the gateway, on a reboot, or with `.\scripts\Stop-OpenWA.ps1`
followed by `Start-ScheduledTask ShopInventory-OpenWA`. A re-run with nothing changed leaves the
old runner going.

The first run on an install made before the stamps adopts its dependencies when `npm ls` finds
them complete, so that upgrade is a rebuild and a restart, not a reinstall.

Confirm it took:

1. `GET http://127.0.0.1:2785/api/health` answers 200.
2. `fiscal-alerts` reads `ready` on `/whatsapp-inbox` within a few minutes, without anyone pressing
   **Start**.
3. `scripts/Test-WhatsAppDeliveryPath.ps1` passes.

### The gateway's Chrome

The gateway drives **Chrome for Testing**, not the machine's Google Chrome. The installer reads the
build the installed Puppeteer was released against from puppeteer-core's `revisions.js` (146.0.7680.31
for puppeteer-core 24.38.0) and installs exactly that one into `OpenWA\chrome` with
`npx @puppeteer/browsers`, on the gateway's own Node (`scripts\Install-OpenWAChrome.ps1`). The first
install downloads about 170 MB from `storage.googleapis.com` and takes about 410 MB on disk. On the
laptop the download took between 3 and 9 minutes.
`OpenWA\chrome\.shopinventory-chrome` records the build in use, and a re-run with the same Puppeteer
installs nothing. `PUPPETEER_EXECUTABLE_PATH` in `OpenWA\.env` and the boot task both point at it.

Chrome for Testing does not update itself, which is the point. Google Chrome does: on 2026-10-16
10.10.10.9 was running Chrome 155.0.8059.80 under a Puppeteer built for 146. That day a send failed
with `Attempted to use detached Frame` three and a half minutes after its session read `ready`, with
no navigation logged in between. On 14 Oct the gateway had crashed on `Runtime.callFunctionOn timed
out`. Both fit a browser that Puppeteer was not tested against. Neither proves it. Now the browser
changes only when an OpenWA upgrade moves Puppeteer. The installer then installs the new build beside
the old one. Moving to a newer Chrome is an ordinary upgrade, and sessions keep their login. Once the
gateway is running on the new build, delete the old `OpenWA\chrome\chrome\win64-*` folder that the stamp
does not name.

`-ChromePath` overrides all of it. The installer then installs no Chrome for Testing and runs the
gateway on the Chrome you name.

#### The first switch costs a QR scan

An older Chrome cannot read IndexedDB written by a newer one. It deletes that IndexedDB and starts
empty. WhatsApp Web keeps the linked device's login there, so every session profile that Chrome 155
has opened loses its pairing when Chrome for Testing 146 opens it.

This was tested on the laptop on 2026-10-16. Google Chrome 155.0.8059.80 wrote a profile: localStorage,
a persistent cookie, a service worker and an IndexedDB database on a test page, and 25 seconds of the
real web.whatsapp.com. Chrome for Testing 146.0.7680.31 then opened it headless, through the gateway's
own Puppeteer and launch arguments:

- localStorage, the cookie and the service worker survived. The `Last Version` file went to 146.
- **Every IndexedDB database was gone**, on both origins. Chrome logged `IndexedDB backing store had
  unknown schema, treating it as failure to open`, then `IndexedDB recovering from a corrupted (and
  deleted) database`. Among them were WhatsApp Web's eight: `wawc`, `wawc_db_enc`, `signal-storage`,
  `model-storage` and four more.
- Opening the same profile with Chrome 155 again did not bring them back. A copy taken before the
  downgrade, opened with Chrome 155, still had all of them.

`scripts\Probe-ChromeProfileDowngrade.js` repeats the test. Pairing itself was not tested: an unpaired
profile on the laptop rarely gets a QR. Expect each paired session on .9 to show a QR code after the
switch, and do not expect a WhatsApp login to outlive losing its keys.

So the installer will not make the switch on its own. When a profile under `OpenWA\data\sessions`
has a `Last Version` newer than the build it installs, it installs Chrome for Testing anyway, keeps
the gateway on the Chrome that the current `.env` names, and warns with the sessions it found. Then
choose:

1. **Switch and re-pair.** This is the recommended choice. Do it at a quiet time, with the business
   phone in hand:

   ```bash
   .\scripts\Install-OpenWAProduction.ps1 -AcceptSessionRepair
   ```

   It stops the gateway and ends any Chrome still holding a session profile. It copies each affected
   profile, without its caches, to `OpenWA\data\sessions-backup\<time>-chrome-<version>\`. Then it
   starts the gateway on Chrome for Testing. On **/whatsapp-inbox** each session shows a QR code: scan
   it from WhatsApp → Linked devices → Link a device. On the phone, remove the old linked-device entry
   that is now dead. Check **Delivery** reads *Registered*. The webhook is in OpenWA's database, not
   the profile, so it should survive; **Repair delivery** fixes it if not. Then send one document.
2. **Keep Google Chrome.** Name it, and the installer leaves Chrome for Testing out entirely:

   ```bash
   .\scripts\Install-OpenWAProduction.ps1 -ChromePath 'C:\Program Files\Google\Chrome\Application\chrome.exe'
   ```

   No QR scan is needed. The browser keeps updating away from Puppeteer, which is the instability
   this change is trying to remove.

**Going back after a switch.** The live profile's IndexedDB cannot be recovered. Restore the backup:
stop the gateway with `.\scripts\Stop-OpenWA.ps1`, then replace `OpenWA\data\sessions\session-<name>`
with the copy under `sessions-backup`. Re-run the installer with `-ChromePath` naming Google Chrome.
That works only while the phone still lists the old linked device. If you removed it when you re-paired,
the backup holds keys WhatsApp no longer accepts.

**If the download fails** (no route to `storage.googleapis.com`), the installer stops at the Browser
step before it writes `.env`. A running gateway is still on its old Chrome. A gateway that the same run
stopped for `npm ci` stays down. Run the installer again with `-ChromePath` to bring it up on Google
Chrome.

The 5.1 test of all of this, against a throwaway layout under `%TEMP%`, is below. It stops only its
own fake gateway, so it can run beside `Test-OpenWASupervisor.ps1` or a real gateway, as long as
nothing else listens on its port (2799, or `-Port`):

```bash
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\Test-OpenWAChromeInstall.ps1 -OpenWASource C:\path\to\checkout\OpenWA
```

## Point the API at it

On **each** API node, elevated. Generate one webhook secret and use the same string on both — the
load balancer sends a delivery to either node, and each verifies the signature with its own copy:

```bash
.\scripts\Set-OpenWAApiConfig.ps1 -OpenWaBaseUrl 'http://10.10.10.9:2785' -OpenWaApiKey '<from data\.api-key>' -WebhookSecret '<the same secret on both nodes>' -IncludeSlots -RestartAppPool
```

These are written to the API's `web.config`, not `appsettings.json`, because a publish overwrites
`appsettings.json` and does not touch `web.config`. They survive future deployments without further
action: `Update-Production.ps1` seeds each blue/green slot's `web.config` from the live site, so the
values carry across a cutover the same way the connection string does.

## Pair the handset

Needs the business phone in hand. It cannot be scripted.

1. Open the console at **https://sis.kefaloscheese.com/whatsapp-inbox** as an Admin.
2. **New** → name the session (letters, numbers and hyphens only) → **Create + start**.
3. On the phone: WhatsApp → Linked devices → Link a device → scan the QR.
4. The session moves to `ready`, and **Delivery** reads *Registered*.

If Delivery reads *Not registered*, the note under it says why and **Repair delivery** re-registers.

## Prove it works

```bash
.\scripts\Test-WhatsAppDeliveryPath.ps1 -ApiBaseUrl 'http://10.10.10.9:5106' -OpenWaBaseUrl 'http://127.0.0.1:2785' -OpenWaApiKey '<key>' -WebhookSecret '<secret>' -Username '<admin>' -Password '<password>'
```

It creates a throwaway session, confirms OpenWA holds a webhook aimed at this API, posts a signed
delivery and reads it back out of the inbox, checks a wrongly-signed one is refused, and deletes the
session it made. Run it after deploying, after rotating the secret, and after any OpenWA reinstall.

The last check matters: without it, a positive result would also be what you get from an API that
verifies no signature at all.

## When it breaks

**How you find out.** The `whatsapp` check in the `dependencies` section of `GET /api/health` (and on
the Admin dashboard) reads the session customer documents and the daily sales report go from. It is
`Degraded` while that session is not `ready` or the gateway cannot be reached, and its data says which
session, its status, and since when (`statusSinceUtc`, `downSinceUtc`). On .58 it reads `Healthy`,
"switched off on this node", because .58 has no `OpenWA__*` on purpose. .9's API also reads the session
every minute and, while it is down, raises the *WhatsApp documents are not being sent* bell for the
Admin role every six hours. After two hours down it emails `CustomerDocuments:AlertRecipients`, or
`SystemHealthAlert:AlertRecipients` when that is empty, then once a day while it lasts, and once more
when it is back. This happens whether or not automatic sending is on or anything is queued. From
2026-11-21 to 2026-12-03 the session sat logged out after .9 rebooted, and only the bell said so,
for twelve days.

**Session `qr_ready` (logged out).** WhatsApp dropped the linked device, usually after the gateway's
host restarted or the phone was offline too long. On `/whatsapp-inbox`, select the session and scan its
QR code with the business phone (WhatsApp → Linked devices → Link a device). The health check turns
`Healthy` within a minute or two and the *WhatsApp is back* email goes out. Customer documents that
waited are sent on their own. A morning sales report that was missed is not: **Send yesterday now** on
Settings → Daily Sales on WhatsApp covers yesterday only.

**Gateway Unreachable.** OpenWA is not running, or the firewall is not letting this node through.
On 10.10.10.9: `Invoke-WebRequest http://127.0.0.1:2785/api/health`. If that answers and the API
still cannot reach it, the rule is the problem. Logs are in `OpenWA\logs\`.

The boot task's runner, `scripts\Run-OpenWA.ps1`, supervises node. When node exits with any code
but 0 it is started again after 5 seconds, then 10, 20 and so on up to 5 minutes between tries. A
run that lasted 10 minutes counts as healthy, and the next crash starts again at 5 seconds. Before
each start the runner ends any Chrome still holding one of OpenWA's session profiles, which a crash
can leave behind.

The runner also restarts a node that is still running but has stopped answering, for example with a
wedged event loop or a puppeteer deadlock. No exit code reports that. Once node has answered
`http://127.0.0.1:<port>/api/health` with 200, the runner asks again every 30 seconds, with a
10-second timeout. After 15 failures in a row, about 10 minutes, it ends node and any Chrome on
OpenWA's session profiles, then restarts node with the same backoff as a crash. Ending Chrome can
lose a session's saved WhatsApp login, so the wait is long on purpose. It was 4 failures, about 2.5
minutes, until a deploy building on .9 on 15 Dec 2026 slowed node that long: the restart lost
fiscal-alerts' login, and it waited two days for its QR code to be scanned. Until the first 200
nothing is counted, because a restart on .9 took over a minute to answer. A gateway that is slow to
start is never ended for it. The port is taken from `PORT` in the environment, then `OpenWA\.env`,
then `data\.env.generated`, then 2785. `-Port` overrides all of these, and `-HealthCheckSeconds 0`
turns the check off. `/api/health` shows only that node's HTTP server is answering. A session whose
Chrome has hung while node still answers is not covered here. That is the session's own
`readyTimeoutMs` retry, below.

Every start, first answer, failed health check, exit code and restart is a line in
`OpenWA\logs\openwa-supervisor.txt`, and each run has its own `openwa-<time>.out.log` and `.err.log`. So:

- **The supervisor log shows restarts, and the gateway answers again.** It crashed and came back.
  The reason is at the end of the `.err.log` named in the line before the restart. Sessions that
  were running start again by themselves.
- **The supervisor log shows `Health check 1 of 4 failed` … `Ending it`, then a restart.** node was
  alive but stopped answering, and the runner ended it. The `.err.log` and `.out.log` named in the
  restart line end where it hung, with no crash message, because node never exited by itself. A
  `Health check` line followed by `answered … again` is a slow moment that passed. Nothing was ended.
- **The supervisor log shows a restart every few minutes.** The gateway crashes as soon as it starts.
  The gap has grown to 5 minutes, and it keeps trying. Read the newest `.err.log`. Each run has the
  same failure until the cause is fixed.
- **Nothing listens on 2785 and `Get-ScheduledTask ShopInventory-OpenWA` reads `Ready`, not
  `Running`.** The supervisor itself is gone. The last line of the supervisor log says why: a stop,
  or node exiting with code 0. If the log is missing, or has no line from that day, the runner on
  this host is older than the supervisor and ran node only once. That is how the gateway stayed down
  for two days from 14 Oct 2026. Start it with `Start-ScheduledTask ShopInventory-OpenWA`.
- **node is running and `/api/health` does not answer, and the supervisor log has no `Health check`
  lines.** Either node has not answered once since it started, which counts as still starting, or
  the runner on this host is older than the health check, which reaches .9 only when the task is
  restarted. The log's `Supervisor started` line names the URL it checks. If it has no such line,
  or names the wrong port, restart the task.

To stop the gateway on purpose, use `.\scripts\Stop-OpenWA.ps1` **from an elevated PowerShell**. It
writes `OpenWA\logs\stop-requested`, so the supervisor exits and does not restart node. Then it ends
node and the gateway's Chrome, and waits for the supervisor to go. It finds Chrome two ways: every
Chrome under node in the process tree, and any Chrome holding a profile under
`OpenWA\data\sessions`. A Chrome left running would keep its session's profile locked, and the next
start would fail with "The browser is already running". The gateway runs as SYSTEM, and an unelevated
console cannot read a SYSTEM process's command line. On 16 Oct 2026 a stop from such a console ended
node but missed its Chrome. So if the script finds node or Chrome processes it cannot read, and is not
elevated, it refuses, names them, and stops nothing. If you end `node.exe` any other way, for example
from Task Manager, the supervisor treats it as a crash and node is back within 5 seconds. Starting the
task clears the marker.

The stop ends only the gateway of one `OpenWA` folder: the one beside the script, or `-OpenWARoot`.
A gateway run from another folder, such as a test's fake one under `%TEMP%`, is left running, and so
is its supervisor. The runner starts node with the absolute path of `dist\main.js`, so node's command
line names its folder, and the runner's own command line names it with `-OpenWARoot`. Before 16 Oct
2026 node was started as `.\dist\main.js`, and a stop from any folder ended every gateway on the
machine. A runner started before then still starts node that way until the task is next restarted.
Its node is tied to its folder through the runner, its parent process. A `.\dist\main.js` node with
no runner above it cannot be tied to any folder, so every stop ends it as before and names it in a
warning. `Run-OpenWA.ps1` and `Start-OpenWA.ps1` likewise refuse to start a second gateway only
when one is already running from their own folder.

**Every action says "WhatsApp integration is disabled".** `OpenWA__Enabled` is missing from that
node's `web.config`. Note *that node's* — with two nodes behind a balancer, a half-configured pair
fails for about half of requests, which reads as intermittent rather than as missing configuration.

**Session connected, inbox empty.** This is rows 4 and 5. Look at the Delivery row for the session.
Then run the delivery-path check — it distinguishes "no webhook" from "wrong secret", which the
console cannot.

**`WhatsApp.InvalidWebhookSignature` in the API log.** OpenWA is delivering, and the secret it signs
with is not the one this node verifies against. Usually a secret rotated on the API without the
sessions being restarted. Press **Repair delivery** on each session, or restart them.

**Session dropped to `disconnected` after a reboot.** The boot task did not run, or Chrome could not
start under SYSTEM. `Get-ScheduledTask ShopInventory-OpenWA`, then the newest `OpenWA\logs\*.err.log`.
The stored session survives a restart, so this does not need a fresh QR scan. A session that had been
stopped by hand before the reboot stays stopped. That is deliberate, so press **Start**.

**Session stuck in `authenticating` or `initializing`.** WhatsApp Web loaded but never finished.
whatsapp-web.js can accept the stored login and then never report ready. The gateway restarts an
engine that is still in either state after five minutes (`readyTimeoutMs` in the session's config),
and goes through its reconnect backoff each time, so the session passes through `disconnected`
between tries. A session that has sat in either state for more than about half an hour therefore
means the gateway is older than Ngonie69/OpenWA#3. On that older gateway, press **Stop** and then
**Start**: Start alone answers "Session is already started".

**Every session shows a QR code after an installer run.** That run switched the gateway to Chrome for
Testing with `-AcceptSessionRepair`, and the older Chrome deleted the logins that the newer one had
written. It is expected: scan each one. See [The gateway's Chrome](#the-gateways-chrome).

**Session reads `failed`.** Its last start failed. From Ngonie69/OpenWA#9 on the gateway keeps
retrying it by itself. The wait between tries starts at 5 seconds, doubles, and stays at 5 minutes
(`reconnectBaseDelay` and `reconnectMaxDelay` in the session's config), so `failed` turns back
into `initializing` within five minutes. It stays `failed` only when the session's config sets
`maxReconnectAttempts` and they are used up. On an older gateway it means its five retries are used
up and nothing will try again. Either way, pressing **Start** tries at once. If it shows a QR code, the
phone has dropped the linked device: scan it from WhatsApp → Linked devices. If it fails again,
the reason is in the newest `OpenWA\logs\*.err.log`. *Execution context was destroyed* is
whatsapp-web.js losing a race with WhatsApp Web reloading itself. It is usually transient, and the
gateway already retries it.

**A session dropped while the host was busy, and came back needing a QR code.** On 2026-12-04
Windows' scheduled **Optimize drives** task ran a full defragmentation of C: on .9 from 10:50 to
11:32 UTC, and Chrome and node stalled. `fiscal-alerts` disconnected at 11:17 with reason `null`, and
the gateway (older than Ngonie69/OpenWA#9) went wrong three ways. Its newest `.err.log` shows each:

- `The browser is already running for …\session-<name>` on the first reconnects. whatsapp-web.js
  closes the browser itself on a disconnect, and the gateway launched the next one before the old
  one had exited. From #9 on it waits for the old Chrome's process to be gone.
- `Browser for <name> had not closed after 15000ms; ending process …`, then
  `Page.navigate timed out`. A browser the gateway restarts by itself now gets 60 seconds to exit
  before it is ended. **Stop** and delete keep 15 seconds, because the console is waiting on them.
- `Max reconnect attempts reached`, 73 seconds before the defrag ended. From #9 on there is no such
  limit unless the session's config sets one.

Nobody pressed **Start** until 2026-12-06, and by then the saved login was gone. Since 2026-12-07
the `\Microsoft\Windows\Defrag\ScheduledDefrag` task is disabled on .9. Windows sees the VMware disk
as a hard drive and fully defragmented it about every five weeks, cutting each run off after an hour
and retrying it two hours later, so it ran into business hours. A Windows feature update can enable
the task again: after one, check that `Get-ScheduledTask ScheduledDefrag` still reads `Disabled`.

**Stop fails with "OpenWA did not answer POST /api/sessions/…/stop within 30 seconds".** The gateway
is older than Ngonie69/OpenWA#4. To stop a session it closes that session's Chrome, and the older
gateway waits for Chrome to exit for as long as that takes, while the API gives up after 30 seconds
(`OpenWA:TimeoutSeconds`). The stop was not cancelled: it carries on, and the session reads `ready`
until Chrome has gone. From #4 on the gateway allows Chrome 15 seconds and then ends its process, so
a stop always answers. On the older gateway:

1. Wait a minute and look at the row again. `disconnected` means the stop went through.
2. Still `ready` after a few minutes means Chrome never exited. Stop the gateway with
   `.\scripts\Stop-OpenWA.ps1` from an elevated PowerShell, then start the `ShopInventory-OpenWA`
   task. A hung Chrome does not exit by itself, and while it runs the session cannot start again.
   The stop script ends the gateway's Chrome along with node, and the supervising runner ends any
   left on a session profile before it starts node. An older checkout does neither, so end it with
   the command below, using the session's name and an elevated console, before you start the task.
3. Either way, press **Start** when the session should be running. The stop marked it as stopped on
   purpose before it did anything else, so no restart brings it back by itself.

```powershell
Get-CimInstance Win32_Process -Filter "name = 'chrome.exe'" |
    Where-Object CommandLine -like '*session-fiscal-alerts*' |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
```

While it is stopped nothing is sent through it and nothing it receives reaches the inbox.

**Gateway Unreachable straight after a Stop, and every session with it.** The gateway is older than
Ngonie69/OpenWA#5. Pressing **Stop** while a session read `initializing` could close its Chrome
while WhatsApp Web was still downloading. whatsapp-web.js was reading that page with nothing waiting
on the result, the read was rejected, and Node ends a process on a rejection nobody handles. The
newest `OpenWA\logs\*.err.log` ends with
`TargetCloseError: Protocol error (Network.getResponseBody): Target closed`. The supervising runner
restarts it within seconds (see **Gateway Unreachable** above). An older runner ran the gateway only
once, and on that runner no session sends or receives until someone restarts it:

```powershell
Start-ScheduledTask ShopInventory-OpenWA
```

Sessions that were running start again by themselves. The one that was being stopped stays stopped.
From #5 on the gateway logs the rejection and carries on: look for
`Unhandled promise rejection` with context `Process` in the same log. One of those lines after a
Stop is this race and needs nothing done. Any other is a fault the gateway survived and is worth
reading.

**Start fails after a Stop, and the log says "The browser is already running".** The gateway is
older than Ngonie69/OpenWA#6. A start takes about a second to bring Chrome up, and a **Stop** or a
delete that arrived in that second closed nothing, because there was no Chrome to close yet. The
stop answered, the row read `disconnected`, and Chrome came up anyway with nothing holding it. It
keeps the session's profile locked, so every later **Start** answers "Internal server error" and the
newest `OpenWA\logs\*.log` has `The browser is already running for …\session-<name>`. The
five-minute restart of a stuck session could leave a Chrome behind the same way. On the older
gateway, end that Chrome with the command above (with the session's name), then press **Start**.
Run that command from an elevated console. Unelevated, it matches nothing, because the SYSTEM
gateway's Chrome hides its command line. The same message straight after a gateway restart means the
old gateway's Chrome outlived it. `Stop-OpenWA.ps1` from this repository ends that Chrome as well.

From #6 on a stop waits for Chrome to come up and closes it, so it can take a few seconds longer.
The start it overtook answers "Session '…' was stopped, deleted or restarted before it finished
starting". That message is the stop working and needs nothing done: press **Start** again when the
session should be running. A second **Start** pressed while the first is still getting going
answers "Session is already started".

**The inbox holds one message, or stops at a date, though people have written since.** The gateway
is older than Ngonie69/OpenWA#7 and the API older than ShopInventory#762. OpenWA keyed every
received message `msg_unknown`, so the API stored the first one it was ever sent and answered every
later one 409 (OpenWA retries three times, then drops it) or, once its one-hour claim had expired,
202 with that first message's receipt. Nothing was logged. #762 fixes it on the API side alone.

The lost messages can be recovered from WhatsApp itself: OpenWA keeps no copy of what it receives
(its `messages` table is outgoing sends only), but the session's linked device holds the chat
history. The scripts are in `scripts\WhatsAppInboundBackfill`, run on .9, in this order:

1. `Measure-WhatsAppInboundLoss.ps1` - read-only. What the inbox holds, every webhook POST in the
   IIS logs by day and status, and which sessions still have a profile on disk.
2. Deploy #762 and #765, so nothing more is lost while you recover, and install Ngonie69/OpenWA#8
   (see *Upgrading OpenWA*). The export loads OpenWA's own whatsapp-web.js. Before #8 that library
   reads every message id as empty, and the export skips every message and reports nothing.
3. `.\scripts\Stop-OpenWA.ps1` (not the console's **Stop**, which marks the session stopped), then
   `node Export-WhatsAppReceivedMessages.js --since 2026-09-01 --out C:\Temp\wa-backfill`, then
   `Start-ScheduledTask ShopInventory-OpenWA`. It opens each session's profile in its own Chrome,
   reads every chat active since `--since`, and writes each received message as the webhook body
   OpenWA would have posted. The gateway is down for the minute or two this takes; anything that
   arrives meanwhile is caught by the export.
4. `Import-WhatsAppBackfill.ps1 -ExportPath C:\Temp\wa-backfill` - a dry run. It reads the inbox
   read-only and writes `backfill-plan.csv`: each message as recoverable, already stored, a Status
   post, or the session's own.
5. The same with `-Apply`. Each recoverable message is posted, signed, to the API's own webhook, so
   the row is written by the handler that writes live messages, under the same key; then it reads
   the table again and reports message by message. Recovered rows carry `DeliveryId` `backfill-…`.
   A second run sends nothing, and a later redelivery by OpenWA replays instead of duplicating.

Until #765 the webhook took at most 1 MB, so a received attachment over about 750 KB was answered
413 and lost, live as well as here. It now takes 20 MB, the server's cap: an image of up to 5 MB, or
audio, video or a document up to about 15 MB, arrives whole and is kept in `RawPayload`. The dry run
counts the messages still over the limit (`-WebhookBodyLimitBytes 1MB` against an API older than
#765); `-DropOversizedMedia` stores those without the attachment.

## Customer documents

Invoices sent to customers on WhatsApp from a **dedicated number** paired as its own session: as the
Fiscal Tax Invoice PDF, or as the till slip the van's printer gives when the sale was filed with ZIMRA
as a 48 mm receipt (the partner's document type on Settings → Fiscalisation). Staff send from the
invoice drawer on `/invoices`, numbers are kept with the customer's consent on `/customers`, and
administrators run it from `/whatsapp-deliveries`.

Every send is a row in `CustomerDocumentDeliveries`. One clustered Quartz job,
`customer-document-delivery`, sends them one at a time with a randomised gap, and only once the
invoice's fiscal receipt is confirmed. No web request calls WhatsApp directly.

### Before the first send

1. **OpenWA must accept a request over 100 KB.** Express's default JSON limit is 100 KB, and the
   invoice PDF carries a 117 KB logo before any lines. OpenWA from Ngonie69/OpenWA#2 on reads
   `API_BODY_LIMIT` (16mb) and also answers `503`, not `500`, while a session is not ready. A gateway
   older than that refuses every send with `413`: the row is marked **Failed** and administrators get
   a *document too large* alert. Bring .9 up to date as described in
   [Upgrading OpenWA](#upgrading-openwa).
2. **Pair the dedicated number.** Use a SIM and phone that are used for nothing else, with WhatsApp
   Business, the profile name *Kefalos Cheese — Invoices* and the office number in the description.
   On `/whatsapp-inbox`: **New** → `customer-documents` → **Create + start**, then scan the QR code.
   Its webhook registers itself, so customers' replies land in the inbox. Keep the phone charged and
   online.
3. **Warm it up.** Have five to ten staff message the number first. A new number that only sends is
   the pattern WhatsApp bans.
4. **Nothing to choose.** Once the session reads `ready` the delivery job takes it within a minute,
   and `/whatsapp-deliveries` shows *Sending from customer-documents*, changed by *Chosen
   automatically*. With one ready session that one is used whatever it is called; with several, the one
   named `customer-documents` (`CustomerDocuments:PreferredSessionName`). Only when several are ready
   and none has that name does an administrator have to pick it under **Send documents from**, and they
   are sent a *no number to go from* alert if documents are waiting on it.
5. **Mind the warm-up.** Automatic sending is on unless someone has switched it off, held to the
   automatic cap (20 a day until raised) and the send window. For a number WhatsApp has never seen,
   switch **Send new invoices automatically** off for its first week, or keep the cap low: a new
   number that suddenly sends many documents to people who never wrote to it is the pattern WhatsApp
   restricts. Sends a person or a van rep asks for are not held to that cap.

### Van sales

After a sale the van app asks the API to send the invoice to the shop's saved number, without the
rep doing anything; the confirmation screen says where it went. A shop with no number yet shows
**Send the invoice on WhatsApp**: the rep types the number the customer gives and reads it back, once.
That number is saved on the shop, marked for automatic invoices, with the rep recorded as having taken
the consent, so no later sale asks again. The API queues each send against the sale
(`trigger: Counter`). It waits
as *Waiting for fiscal receipt*, reason "Waiting for the van sale to reach SAP", until the office has
posted the sale, then goes as that SAP invoice with the shop as the buyer, not the van. Counter sends
keep to the hourly, daily and per-number caps but not the automatic window. Each rep may type
`MaxVanSaleSendsPerUserPerDay` (80) numbers a day; sends to a saved number are not counted. A number
is changed, set to only-when-asked, opted out or removed on **Route Customers** on the Web; a shop
holds at most `MaxContactsPerOwner` (3), and a fourth given at the van is sent to without being saved.

A sale that never reaches SAP is held for a person after `MaxFiscalWaitHours` (24), like any other.

**Shops that want every invoice.** Save the shop's number on **Route Customers** with *Send their new invoices
to it automatically* ticked. The invoice scan then sends each of that shop's van invoices once SAP has it,
naming the shop, not the van. It reads the van invoice's sale reference to find the shop. If the rep
already sent the invoice to that number at the van, or someone sent it by hand, it is not sent again.
`/van-sales/invoices` shows what was sent in each invoice's drawer, with **Send via WhatsApp** for
staff who may send.

### Automatic sends

A second clustered job, `customer-invoice-scan`, looks for new SAP invoices every two minutes and
queues one for each number marked **Send new invoices automatically** on the invoice's own customer.
It reads past a DocEntry watermark kept in `SystemConfigs` as `CustomerDocuments.InvoiceScanCheckpoint`,
re-reading the last 20 in case two posts finished out of order. It sees every invoice, including
ones keyed straight into B1. It sends nothing itself: its rows go through the same fiscal check,
window and caps as a manual send, and only within the automatic cap.

- **The first pass sends nothing.** It records the newest invoice, so nothing from before the scan
  ran is ever sent. With automatic sending off it still moves the watermark, so turning it on later
  never sends the backlog.
- **What it leaves alone.** No row for cancelled or consolidated invoices, or for anything on a
  selling account (shop tills, cart vendors), whatever numbers are saved. A van invoice whose shop is
  found goes to the shop's numbers instead (see *Van sales*); one whose shop cannot be found, or whose
  sale row names another invoice, goes to no one automatically. A **Skipped** row
  with the reason for a reposted invoice, or one dated more than `AutoMaxDocumentAgeDays` (7) back.
  Either can still be sent by hand.
- **Is it running?** Under the automatic switch, `/whatsapp-deliveries` says when SAP was last
  checked. During an SAP outage it waits and starts again from the same invoice.
- **To start again from now**, delete the `CustomerDocuments.InvoiceScanCheckpoint` row. The next
  pass records the newest invoice and sends nothing older.

### Where its settings live

| Setting | Where | Changed by |
|---|---|---|
| `CustomerDocuments:Enabled`, the send window, gaps, hourly/daily/per-number caps, caption, the scan's interval and page size | `appsettings.json` | A deploy. The same on every node, and it decides whether the job is scheduled at all |
| The session, automatic sending on/off, the automatic daily cap | `SystemConfigs` | `/whatsapp-deliveries`, or nobody: with nothing saved the session is chosen automatically and automatic sending is on. Every node reads them on its next pass |
| `OpenWA__*`, including `OpenWA:DocumentTimeoutSeconds` (60) | `web.config` | `Set-OpenWAApiConfig.ps1`. A node without them sends nothing and claims nothing |

The job is declared from `appsettings.json` alone, never from `web.config`. `QuartzStoredJobReconciler`
deletes a job that the starting node does not declare, so a per-node setting would let .58 delete .9's
job. A node without the gateway settings runs the job, finds it cannot send, and leaves every row for a
node that can.

### Switching it off

| To | Do |
|---|---|
| Stop automatic sends at once | `/whatsapp-deliveries` → turn **Send new invoices automatically** off |
| Stop every send at once | `/whatsapp-deliveries` → **Send documents from** → *None — stop all sending*. Queued sends wait, and no session is chosen automatically until it is put back to *Automatic* or a number |
| Remove the job | `CustomerDocuments:Enabled = false` in `appsettings.json`, then deploy |

### Proving it works

Judge by what arrives on the phone, never by the row's status:

1. Save a staff member's number on a test customer and send one invoice from its drawer.
2. On the phone: the PDF opens, the file name is `Kefalos-Invoice-<number>.pdf`, the caption names
   the right customer and total, and the QR code verifies on ZIMRA's page.
3. Compare `CustomerDocumentDeliveries` with OpenWA's own message log for the session. Every **Sent**
   and **Sent (unconfirmed)** row should have an outgoing message to that chat with that file name.

**Sent (unconfirmed)** means WhatsApp took the message but OpenWA got no id back. It is finished and is
never sent again by itself. Before Ngonie69/OpenWA#8 every send read this way: released
whatsapp-web.js 1.34.7 looks the sent message up under a property WhatsApp Web renamed (`_serialized`,
now `$1`). With #8 installed a send should come back **Sent** with an id that acks can update. If they
still read unconfirmed, look for "returned a message without an id" in `OpenWA\logs`: WhatsApp has
renamed it again.

### When it goes wrong

`/whatsapp-deliveries` → **Needs a person** lists the three states that wait for someone:

- **Needs attention (Held).** The fiscal receipt could not be confirmed. Either the receipt's
  customer, total or date disagreed with the invoice, or it waited longer than
  `MaxFiscalWaitHours` (24). Check the invoice on `/fiscalisation` before resending. A receipt that
  disagrees is exactly the stale-repost link the check exists to stop.
- **Checking whether it went (Uncertain).** The call to OpenWA was cut off: a timeout, a 5xx, or a
  restart mid-send. After five minutes the job settles it from OpenWA's own message log. If the log
  shows the message, the row becomes Sent. If the log has no record of it, the row is queued again,
  because OpenWA writes its log row before it sends.
- **Failed.** OpenWA refused the request, or five attempts in a row could not reach it. The reason
  is on the row, quoted as the gateway gave it.

**Send again** creates a new row and never repeats the old one. For a send that may already have
arrived, it asks for a tick confirming the customer did not receive it.

Administrators get at most one notification per condition every six hours, never one per document.
The conditions are:

- the session is not ready, or the gateway cannot be reached (also emailed after two hours; see
  [When it breaks](#when-it-breaks));
- the gateway refused the job (`401`, `403` or `404`);
- a document is too large (`413`);
- a pass held sends or left them uncertain;
- the hourly or daily cap stopped sends that were due;
- more than `BacklogAlertThreshold` (50) sends are waiting.

## Rotating the webhook secret

1. `Set-OpenWAApiConfig.ps1 ... -WebhookSecret '<new>' -IncludeSlots -RestartAppPool` on both nodes.
2. Press **Repair delivery** on every session, or restart each one — the registration OpenWA already
   holds still carries the old secret, and nothing rewrites it on its own.
3. Re-run `Test-WhatsAppDeliveryPath.ps1`.

Doing step 1 alone drops every inbound message with a signature failure while the console keeps
showing a healthy, registered session.

## Rotating the admin API key

Before Ngonie69/OpenWA#8 every gateway start wrote the whole admin key into `OpenWA\logs\*.out.log`,
and one was pasted into chat on 2026-10-16, so rotate it once #8 is installed. On .9, in PowerShell from
the `OpenWA` folder, mint a new admin key with the old one, save it to `data\.api-key`, and revoke the
old one:

```powershell
$gw = 'http://127.0.0.1:2785'
$old = (Get-Content data\.api-key -Raw).Trim()
$new = Invoke-RestMethod -Method Post -Uri "$gw/api/auth/api-keys" -Headers @{ 'X-API-Key' = $old } -ContentType 'application/json' -Body '{"name":"Admin (rotated)","role":"admin"}'
[IO.File]::WriteAllText((Resolve-Path data\.api-key), $new.apiKey)
Invoke-RestMethod -Uri "$gw/api/auth/api-keys" -Headers @{ 'X-API-Key' = $new.apiKey } | ForEach-Object { $_ } |
    Where-Object { $_.keyPrefix -eq $old.Substring(0, 12) -and $_.id -ne $new.id } |
    ForEach-Object { Invoke-RestMethod -Method Post -Uri "$gw/api/auth/api-keys/$($_.id)/revoke" -Headers @{ 'X-API-Key' = $new.apiKey } }
```

It prints the old key with `isActive : False`. The API nodes (`OpenWA__ApiKey`) and Fiscalisation use
keys of their own, so nothing else changes. If either one's first 12 characters match the old key's,
mint an operator key the same way and re-run `Set-OpenWAApiConfig.ps1` with it. Then delete the
`logs\*.out.log` files written before #8, and run `Test-WhatsAppDeliveryPath.ps1`.

## Turning it off

```bash
.\scripts\Set-OpenWAApiConfig.ps1 -Disable -IncludeSlots -RestartAppPool
```

The console then refuses operator actions and says why, instead of hanging against a dead gateway.
Stop the gateway itself with `.\scripts\Stop-OpenWA.ps1`.
