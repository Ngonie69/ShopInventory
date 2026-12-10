# GitHub Actions Deploy Runner

This runbook sets up automatic production deployment on merge to `main`. It covers the self-hosted
runner the deployment needs, the credential it uses, and the GitHub environment the job runs in.

Once it is in place, merging to `main` runs the tests and then deploys, outside trading hours. See
[When a merge deploys](#when-a-merge-deploys).

## When a merge deploys

A cutover drops every request in flight. `Update-Production.ps1` moves the public port binding from
the old IIS slot to the new one, and between the two nothing listens on the port: a new request gets
a 404 from HTTP.sys, and a request already running is cut off, which nginx reports as a 502. On
14 September 2026 three merges deployed between 16:00 and 16:40 CAT. The KEFSHOP till lost its
notification connection at the end of each, and a sale posted at 16:41 got a 502 while the API went
on writing it, so the customer left with no receipt.

| Trigger | What deploys |
| --- | --- |
| Tests pass on a push to `main`, outside 07:00–19:00 CAT | The commit that passed, straight away |
| Tests pass inside 07:00–19:00 CAT | Nothing. The run's summary says it waits for the evening deploy |
| Tests pass inside 07:00–19:00 CAT, on the date in `DEPLOY_ANYTIME_ON` | The commit that passed, straight away |
| The evening run, 19:30 CAT every day | `main`'s head, if Tests passed for it and it is not already live |
| **Run workflow** by hand | The chosen ref, straight away, whatever the time: the way to ship an urgent fix |

The window covers every shop's hours (the earliest opens at 08:00, the latest closes at 17:00, and
CORMACH2 trades on Sundays), an hour before opening for vans, and the 17:00 incoming-payment run and
18:00 consolidation. The rule is `scripts/DeployWindow/deploy_window.py`. Change the hours there, and
run `python scripts/DeployWindow/test_deploy_window.py`, which also fails if the workflow's cron no
longer matches the evening deploy time.

To let merges deploy straight away for one day, set the repository variable `DEPLOY_ANYTIME_ON` to
that day's date in CAT:

```bash
gh variable set DEPLOY_ANYTIME_ON --body 2026-09-30
```

It lapses at midnight CAT without anyone touching it; a stale date is harmless. Every merge that day
still cuts over mid-trading and drops the requests in flight, so warn the shops first.

The evening run knows what is live from `production-live-commit.txt` in the runner's work folder
(`RUNNER_WORKSPACE`), written after every deploy of both applications that verified. Delete the file
to make the next evening run deploy regardless. A deploy of the API or the Web alone does not write
it, so the evening run still ships whatever that deploy left behind.

Only one deploy runs at a time, and the others wait. GitHub keeps just one *waiting* run per
concurrency group, so a newer one cancels whichever is waiting. The group is therefore on the
`deploy` job, not the whole workflow. A run the window holds for the evening skips that job and
never joins the queue. Until 10 December 2026 it did: a merge's Tests run during trading hours
queued its hold behind a running deploy and cancelled a deploy started by hand. Two runs that will
both deploy can still meet behind a running one, and then the newer replaces the older. If you
start a deploy by hand while another is running, check afterwards that yours did not end
`cancelled`.

### What the cutover cost

Every deployment watches the public port across the switch — several probes a second at
`/health/live`, from the box itself — and reports what it saw, in the deploy log and as a **Cutover**
table in the run summary:

| Application | Active slot | Public port unanswered |
| --- | --- | --- |
| API | Green | up to 577ms (2/38 probes) |
| Web | Blue | none seen: all 41 probes answered, taken at most 58ms apart |

This measures the cutover; it does not change it. The point is to find out what the existing one
actually costs, over a run of deployments, so the question of whether a merge could ever ship during
trading hours can be settled with numbers rather than argued. **577ms is a real reading**, from the
API on 16 September 2026.

Read both columns. "None seen" is only as strong as the gap beside it: an outage shorter than that
could have fallen between two probes. A row saying "not measured" means the probe could not start —
the deploy says why, and goes ahead regardless, because measuring a cutover must never be the reason
one fails.

### What restarts the API

The probe measures the port, not the app behind it. While the API starts, requests wait about 10 s,
and up to 35 s straight after the package is copied. The Web's notification connections drop and
reconnect. Its caches cost little to refill: in the ten minutes after a restart, slow requests took
about 50 s longer than usual in total.

- **The cutover restarts the new slot.** Moving the public port binding changes both slots' site
  settings, and IIS restarts an in-process ASP.NET Core app when its site's settings change. The
  slot the deploy has just warmed starts again about 3 s after the switch. Expect that one start
  per deploy, about 10 s. Other sites on the server are not touched. The app pool's
  `disallowRotationOnConfigChange` only stops restarts for global changes, so it does not help here.
- **The live slot is left alone until the cutover.** The deploy writes the MainIntegration key's
  expiry into the live slot's web.config as well as the new slot's. It used to save the file every
  time, and a save restarts the app even when nothing changed. Up to December 2026, that froze the
  live API for 10–35 s about 40 s before every cutover. Now the file is saved only when the expiry
  differs, so the live API restarts there only on the deploy that renews the key.
- **The pools recycle at 03:00, not every 29 hours.** The 29 hours left by IIS's default land five
  hours later each day, so they reached working hours about twice a month. Each time, the API froze
  for about 20 s and every open Web page lost its connection. `Update-Production.ps1` now sets every
  pool it manages to recycle once, at 03:00. That is the quietest hour, after the 02:30 Cartrack
  rollup and before the 03:15 fleet sync. A pool restarts when its settings change, so the deploy
  that first applies this recycles each pool once, the live one included. Later deploys find the
  setting in place and write nothing.

`scripts/Test-DeployRestarts.ps1` checks both: an unchanged value must leave web.config alone, and
the recycle settings are written only when they differ.

## Why a self-hosted runner

Production is `10.10.10.9` and `10.10.10.58`, both private addresses. GitHub-hosted runners run in
Azure and cannot route to either, so no cloud runner can deploy this application regardless of how
the workflow is written. The runner has to live on a machine that can already reach production.

`Update-Production.ps1` transfers over WinRM (`Copy-Item -ToSession`), not SMB, so the runner needs
WinRM to both nodes and HTTPS out to `github.com`. It does not need a file share.

## The machine

The runner lives on **`10.10.10.9`**, the primary production node. It is always on and always on
the LAN, so a merge never parks a deployment waiting for a machine to wake up.

Three consequences of that choice, all invisible until the first real deployment, so all checked
by `-ValidateOnly` before anything is installed:

- **`dotnet publish` runs on a box that is serving traffic.** The build competes with the live
  application for CPU and disk. Deploy outside peak hours if this proves noticeable.
- **`10.10.10.9` deploys itself over a loopback WinRM session.** That works, but it is the one
  place a *local* (non-domain) deploy account quietly fails: the token filter strips its
  administrator rights and `Invoke-Command` returns access denied. Use a domain account.
- **Sessions are addressed by name, not IP.** WinRM will not use Kerberos against an IP address,
  and falls back to NTLM, which it refuses for a host the client does not trust. The runner has no
  TrustedHosts, so `Update-Production.ps1` turns the address into a name first: this machine's own
  name for `10.10.10.9`, or for any other node a reverse DNS name inside this machine's own domain
  that resolves back to the same address. See
  [0x8009030e](#0x8009030e-a-specified-logon-session-does-not-exist).
- **The final health check runs from inside the network.** It fetches the public URL, which has to
  hairpin back through NAT or resolve through split-horizon DNS. Where that does not work the
  check fails on every deployment while the site is perfectly healthy. It also means the check no
  longer proves the path an actual user takes — the weakness you accept for hosting on production.

`10.10.10.58` needs nothing installed. It is deployed *to*, over WinRM, like today.

### A backup node failing does not fail the deployment

`10.10.10.9` is the primary — the node serving traffic — and `10.10.10.58` is a backup. They are not
treated alike, and the difference is the exit code:

- **The primary failing fails the run**, and the servers behind it are not attempted.
- **A backup failing does not.** The run continues to the remaining nodes, the summary names every
  node that did not take the deployment, and the run exits 0.

That asymmetry is deliberate. `10.10.10.58` failed on every pipeline deployment from the runner's
registration onwards — WinRM `0x8009030e`, because Negotiate cannot use Kerberos against an IP and
the runner did not trust the address — so "Deploy to production" was red whatever happened to the
node actually serving traffic. A pipeline that is always red is one nobody reads, and that is how a
genuine failure on the primary gets waved through.

Non-fatal is not silent. The closing summary lists `UPDATED` and `NOT UPDATED` per node on every
multi-server run, and a degraded run says so in its headline. Pass `-RequireAllProductionServers` to
make any node's failure fail the deployment again.

## Prerequisites

- Windows with PowerShell 5.1 or later.
- **.NET 10 SDK** on `PATH`. Note this is the SDK, not the ASP.NET Core Hosting Bundle that
  production already has — publishing needs the full SDK, and installing it on a production box is
  a real change to that box.
- **No global `dotnet-ef`.** `Update-Production.ps1` runs `dotnet tool restore` for the version pinned
  in `.config/dotnet-tools.json` before it builds the migration bundles, so the tool always matches the
  EF Core packages. The runner needs NuGet access for that, which publishing needs anyway.
- `git` on `PATH`.
- WinRM answering on `10.10.10.9` **and** `10.10.10.58`.
- One account with administrator rights on **both** nodes — the *deploy account*. A single account
  covering both is what lets one credential file serve the whole deployment; see
  [Both IIS nodes](#both-iis-nodes). Make it a domain account, per the loopback note above.
- An account for the runner service — the *service account*. It needs no rights on production at
  all, but you must be able to log in as it; see below. Name it in 20 characters or fewer — the
  SAM account name limit, local and domain alike. A local account is enough: everything this
  identity does is local, and the remote work uses the deploy credential, not this account.

## Two accounts, on purpose

The service account runs the runner process. The deploy account is the administrator on production.
They are deliberately different: the credential file is sealed with DPAPI under the service
account, and the administrator password lives *inside* that file. So the runner process itself is
unprivileged and merely holds a sealed secret, and the production password never enters GitHub.

The one hard rule: **the credential file must be created by the same account the runner service
runs as, on the same machine.** DPAPI will not decrypt it anywhere else.

## Install

`scripts/Install-DeployRunner.ps1` does the whole install. Check the machine first — this needs no
elevation and changes nothing, so it is safe to run before committing to anything:

```powershell
.\scripts\Install-DeployRunner.ps1 -ValidateOnly
```

Fix anything it reports, then install from an **elevated** PowerShell on `10.10.10.9`:

```powershell
.\scripts\Install-DeployRunner.ps1 -ServiceAccount "KEFALOS\<service-account>"
```

It downloads the runner and checks its SHA256 against the published release, registers it with the
`shopinventory-deploy` label, installs the service under that account, seals the deploy credential
*as* that account, and reads it back to prove the seal opens.

You are prompted for two things, both typed straight into Windows and neither written anywhere in
the clear:

1. The **service account's** password — for the service install.
2. The **deploy account's** credentials — the production administrator, which gets sealed.

The registration token is fetched through `gh` at run time rather than pasted in, so `gh` must be
authenticated with admin rights on the repository (`gh auth status`).

Rerunning is safe: it refuses to overwrite a configured runner, and asks before replacing an
existing credential file.

### If you would rather do it by hand

Use **Settings → Actions → Runners → New self-hosted runner** for the download and `config.cmd`
steps, adding `shopinventory-deploy` to the labels, and `--runasservice` with
`--windowslogonaccount` / `--windowslogonpassword` so the service runs as the service account —
not `NETWORK SERVICE`, which cannot create the seal. Then, **logged in as the service account**:

```powershell
New-Item -ItemType Directory -Force "C:\ProgramData\ShopInventory" | Out-Null
Get-Credential -Message "Deploy account: administrator on 10.10.10.9 and 10.10.10.58" | Export-Clixml -LiteralPath "C:\ProgramData\ShopInventory\deploy.credential.xml"
```

Lock it down, point the runner at it, and restart so the service sees the new variable:

```powershell
icacls "C:\ProgramData\ShopInventory\deploy.credential.xml" /inheritance:r /grant "KEFALOS\<service-account>:(R)"
[Environment]::SetEnvironmentVariable("SHOPINVENTORY_DEPLOY_CREDENTIAL", "C:\ProgramData\ShopInventory\deploy.credential.xml", "Machine")
Restart-Service actions.runner.*
```

The path is a machine variable rather than a GitHub secret deliberately. It is only a path, and the
credential it points at is useless off this machine, so nothing sensitive is stored in GitHub.

Verify the seal before relying on it — **as the service account**:

```powershell
(Import-Clixml -LiteralPath $env:SHOPINVENTORY_DEPLOY_CREDENTIAL).UserName
```

It should print the deploy account. Running the same line as any other account is expected to fail;
that failure is the protection working.

## Create the environment

In the repository, go to **Settings → Environments → New environment** and name it `production` —
the name must match exactly.

In that environment:

- Set **Deployment branches** to protected branches only.
- Leave **Required reviewers** off. It was on briefly on 14 September 2026 and taken off the same day:
  GitHub keeps one *pending* run per concurrency group, so each merge silently cancelled the previous
  unapproved deploy, and seven merges sat undeployed for four and a half hours. The deploy window in
  [When a merge deploys](#when-a-merge-deploys) is what keeps deploys out of trading hours now.

Three optional settings, all in the same environment:

- Secret `SHOPINVENTORY_WEB_SMTP_PASSWORD` — the POD report SMTP password. If it is absent the
  deployment still succeeds and production keeps the password it already has; the script only
  writes that setting when it is given one.
- Variable `PRODUCTION_HEALTH_URL` — overrides the post-deploy check, which defaults to
  `https://sis.kefaloscheese.com/health/ready`.
- Variable `ADDITIONAL_PRODUCTION_SERVERS` — the IIS nodes past the primary, comma separated.
  Defaults to `10.10.10.58`; set it to `none` to deploy `10.10.10.9` alone.

## First run

Trigger it by hand before trusting it on a merge. **Actions → Deploy to production → Run workflow**,
target `Both`, outside trading hours. A run by hand deploys at once, so watch it through.

A healthy run:

1. Checks out the exact commit that passed tests.
2. Confirms the runner has the SDK and the credential file.
3. Publishes both projects, then for each node in turn: backs up, migrates, copies to the idle
   slot, warms it, cuts over. The log names each node as it starts and finishes.
4. Verifies `https://sis.kefaloscheese.com/health/ready` from the runner, over the public address.

Step 4 exists because the script's own probe runs on the production box against `localhost`, so it
cannot see a broken binding, an expired certificate or a reverse-proxy rule — every way the site can
be down while the box insists it is up.

## What the workflow passes

The workflow calls the same script used by hand, with four switches added for unattended use:

| Switch | Why |
| --- | --- |
| `-CredentialPath` | Reads the sealed credential instead of prompting. |
| `-NonInteractive` | Fails immediately rather than prompting a console nobody is watching. |
| `-SuppressExitPrompt` | Skips the `Press Enter to exit` that would otherwise hang the job. |
| `-FailOnVerificationError` | Turns a failed post-cutover probe into a failed deployment. Interactively this stays a warning, because a person is there to judge it. |

The git safety check is **not** skipped. It still refuses to publish a dirty tree or a commit behind
`origin/main`.

## Troubleshooting

**Job never starts, stays queued.** The runner is offline or its labels do not match. Check
**Settings → Actions → Runners** and `Get-Service actions.runner.*`.

**"This runner is not provisioned for deployment."** Either the .NET 10 SDK is missing from the
service's `PATH`, or `SHOPINVENTORY_DEPLOY_CREDENTIAL` is unset or points at nothing. The step names
which. Note that a variable set after the service started is invisible to it until a restart.

**"Could not read the credential file."** The file was created by a different account than the one
the service runs as. Re-create it while logged in as the service account.

**"No deployment credential was supplied and -NonInteractive is set."** The credential path was
empty when the script ran. Same cause as above, one step earlier.

**Deployment succeeds, public verification fails.** The cutover worked and the application answers
on the box but not on its public address — look at the reverse proxy, the certificate and DNS
before touching the application. The site may genuinely be down; this is the check refusing to
report green over it.

Because the runner sits on `10.10.10.9`, rule out one thing first: the check runs from *inside* the
network and has to hairpin out and back. Confirm from the runner itself —

```powershell
Invoke-WebRequest https://sis.kefaloscheese.com/health/ready -UseBasicParsing
```

If that fails while the site is fine from outside, it is a NAT or split-horizon DNS problem, not a
deployment problem. Fix the resolution, or point `PRODUCTION_HEALTH_URL` at an address the runner
can actually reach — accepting that the check then proves less.

### Web publish fails with `__builder` or `section` errors that no developer can reproduce

**"The type or namespace name '__builder' could not be found" in a `*_razor.g.cs` file, or RZ2005
"The 'section' directive must appear at the start of the line", during "Publishing Web app...".**
The code compiles everywhere except here because this runner publishes with an older .NET 10 SDK.
On 2026-09-11 it was **10.0.103** (10.0.100 also installed) — the 10.0.1xx feature band — while
developers and CI build with 10.0.3xx and later, whose Razor parser accepts constructs the older one
rejects. Two of them held production back:

- A switch expression whose first arm starts with `<` (`{` then `< 1024 => ...`): the older parser
  reads the line as a markup tag and fails the whole page.
- A loop variable named `section` rendered as `@section.Label`: it reads that as the `@section`
  directive.

The provisioning step prints the SDK it publishes with and warns when it is in the 10.0.1xx band. The
lasting fix is on this machine: install a 10.0.3xx or later .NET 10 SDK (10.0.303 and 10.0.401 both
compile these constructs) so `dotnet --version` reports it, then restart the runner service. Until
then `scripts/check_razor_parser_hazards.py` runs in the Tests workflow and fails a pull request that
reintroduces either construct. To reproduce a publish failure locally, build `ShopInventory.Web` in
Release under a temporary `global.json` pinning a 10.0.1xx SDK — `10.0.100-rc.1.25451.107` fails
with the runner's exact errors.

### 0x8009030e, "A specified logon session does not exist"

**"Could not establish a deployment session", straight after "Connection successful!".** This is
not a bad password, even though it reads like one. Every run on 2026-09-10 failed this way, and the
sealed credential was fine throughout.

Negotiate can only use Kerberos against a name inside the domain. Against a bare IP, or a machine
that is not domain-joined, it falls back to NTLM, and WinRM refuses NTLM to any host that is not in
the client's `TrustedHosts`. The laptop the script used to run from had `10.10.10.9,10.10.10.58` in
its TrustedHosts, which is why this never showed up by hand. The runner has none.

`Update-Production.ps1` now addresses a node by name when that lets Kerberos in, so for
`10.10.10.9` this is handled. A node it cannot name that way still needs trusting on the runner. That
covers a node with no reverse DNS entry, one whose name is outside this machine's domain, and one
whose name does not resolve back to the same address. The script keeps the address for such a node,
so trust the **address**, from an elevated prompt:

```powershell
Set-Item WSMan:\localhost\Client\TrustedHosts -Value '10.10.10.58' -Concatenate -Force
```

`-ValidateOnly` now predicts this per node. The older check it had, `Test-WSMan`, is anonymous and
passes even where every authenticated session will fail.

**`10.10.10.58` specifically.** It reverse-resolves to `DEV-TEST-SERVER` / `dev-test-server.local`
and is not joined to the domain, so Kerberos can never authenticate it. The script keeps addressing
it as `10.10.10.58`, and it needs the TrustedHosts entry above. Its name is also worth a second look before trusting it with production
traffic.

**"Access is denied" from `Invoke-Command` against `10.10.10.9` specifically, while `10.10.10.58`
works.** The primary deploys itself over a loopback WinRM session, and Windows strips administrator
rights from a *local* account arriving that way. Use a domain account for the deploy credential.
`-ValidateOnly` confirms the listener answers but cannot detect this — it only shows up once a real
credential is used.

**Tests pass but no deployment appears.** First check the time. A merge whose Tests finish between
07:00 and 19:00 CAT deploys nothing until the 19:30 CAT run, and its run's *Decide whether to deploy*
summary says so. Otherwise, the deploy workflow triggers on the *Tests* workflow completing. If the
Tests run was skipped or cancelled rather than passing, there is nothing to trigger from. Use
**Run workflow** to deploy manually.

**The evening run deployed nothing.** Its summary says why: Tests had not passed for `main`'s head,
or that commit was already live. A red Tests run on the last merge of the day holds everything
merged before it too, until the next evening or a run by hand.

**"Deployment failed for 10.10.10.58".** The nodes deploy in order and the run stops at the first
failure, so `10.10.10.9` is already updated and `.58` is not — the two are serving different
builds. Fix the failing node and re-run; the primary simply redeploys the same commit. If it cannot
be fixed quickly, take `.58` out of the load balancer rather than leaving the mismatch in place.

**"Credential file not found for 10.10.10.58".** Only happens when
`-AdditionalSerializedCredentialPaths` is in use, and now means what it says: the path is wrong or
the file was moved. It no longer means the previous deployment ate it — the script re-seals a copy
for the child rather than handing over the original.

**"Credential file unusable for 10.10.10.58".** The file exists but does not decrypt or does not
hold a `PSCredential`. Almost always it was created by a different account than the one reading it;
`Export-Clixml` seals under the writing account. Re-create it as the runner's service account.

## Both IIS nodes

The deployment covers `10.10.10.9` and `10.10.10.58`. Both sit behind the load balancer, so both
have to move together or the two serve different builds to different users.

The node list is the repo variable `ADDITIONAL_PRODUCTION_SERVERS`, comma separated, defaulting to
`10.10.10.58`. Set it to `none` to deploy the primary alone.

They share one deploy account, and that is what lets a single credential file cover both. The
script deploys each node in turn by re-invoking itself as a child process, re-sealing a single-use
copy of the credential for each one. The unattended switches are passed down to those children too
— without that, a child would downgrade a failed health probe to a warning and the parent would
report the whole run as a success.

Per-node accounts are supported through `-AdditionalSerializedCredentialPaths`, one file per entry
in `-AdditionalProductionServers`. The script reads each one and re-seals a single-use copy for the
child, so the files survive and can be reused on every deployment.

Nodes are deployed **sequentially**, so for the couple of minutes between them the two are on
different builds. That is inherent to a rolling deploy and is why each node is individually
blue-green and health-checked before the next one starts.

## What this does not do

- **No automatic rollback.** Blue-green keeps the previous slot, but swapping back is manual. A
  failed run leaves production on whatever slot the cutover reached. With two nodes, a failure on
  the second leaves the first already updated.
- **No deploy on a red build.** By design — a failed or cancelled test run cannot reach production.
