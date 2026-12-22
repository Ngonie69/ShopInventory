# Disaster Recovery

What protects production today, how to check it, and what to do when something is lost. For the
target design (HA pair, WAL archiving, drill cadence) see [postgresql-ha.md](postgresql-ha.md).
That page describes a plan; this one describes what is actually running.

## What protects production today

Measured on 2026-09-22 by running the two scripts below on `10.10.10.9`. Rerun them before relying
on any row. They change nothing. The nightly dump row is as installed on 2026-11-23; the other rows
were not measured again that day.

| | State | Protects against |
|---|---|---|
| Streaming standby | `10.10.10.58` streams from `.9`, asynchronous, ~1 ms behind, slot `shopinventory_failback_1058`. It copies every database on the instance. | Losing `.9` (disk, VM, host). **Not** bad data: a wrong `DELETE` reaches `.58` in milliseconds. |
| WAL archiving | **Off.** `archive_mode=off`, nothing ever archived. | Nothing. There is no point-in-time recovery. |
| Nightly database dump | **Running since 2026-11-23, on `.9`'s own `C:` only.** `ShopInventory` and `ShopInventoryWeb`, daily at 01:30, 14 days kept in `C:\ShopInventoryBackups\sets`, restore check Sundays at 03:30. Nothing copies the sets off the server (see [Installed](#installed-on-2026-11-23)). | Bad data, back to the last 01:30. **Not** losing `.9`: the dumps are on the disk they protect. |
| AOMEI Backupper (Technician Plus 7.1.1) | One task, `System Backup(1)`, to `\\10.10.10.254\svr_backup\AOMEI_DATA\internaldev20241028`. **Last run 28/10/2024**, shows a warning. On 2026-11-23 AOMEI's task and schedule files were still dated 28/10/2024, and no `svr_backup` share was visible on the NAS. | Nothing current. |
| In-app backups (Settings → Backups) | Four, made by hand, last 2026-09-07. About ten small tables (users, config, webhooks, audit). Stored on `.9`'s own `C:`. `Restore` validates the zip and writes nothing back. | Nothing you could recover the business from. |
| VMware snapshots | `.9` is a VMware VM. Whether anything snapshots it is **unknown**. | Unknown. Ask whoever runs vSphere. |
| SAP | System of record for every document that reached it: invoices, credit notes, transfers, payments. | Posted documents. Not ShopInventory's own data: queues, van and desktop sales not yet posted, reservations, users, routes, config, fiscal state. |

In one line: **a dead `.9` is survivable by hand; a bad write costs what was written since 01:30.**
Both at once (a bad write, then `.9` lost before anyone restores) is not covered: the dumps die with
`.9`.

### Check it again

On `10.10.10.9`, in an elevated Windows PowerShell 5.1 session:

```powershell
.\scripts\Get-DisasterRecoveryState.ps1   # database, standby, archiving, backups, Quartz members
.\scripts\Get-AomeiBackupState.ps1        # AOMEI task, destination, newest image, results
```

Each writes a transcript beside itself. Things to read first:

- `standbys streaming from this server`: one `walreceiver` row from `10.10.10.58`, state `streaming`.
  An empty table means the standby is gone.
- `replication slots`: `retained_wal` near 0. A growing number means `.58` stopped reading and `.9`
  is keeping WAL for it. `.9` has one 300 GB `C:` drive, and a full disk stops the primary.
- `Quartz cluster members` and `ClusterNodes`: which machines run background jobs, and on which build.
- `Nightly pg_dump`: both tasks installed, the last dump `succeeded` under 26 hours ago, the last
  restore check `passed` under 8 days ago. Red on any of those means there is no recent restore point.

## Nightly dumps

Four scripts in `scripts/`, Windows PowerShell 5.1, tested against PostgreSQL 17 (production runs
17.7):

| Script | Does |
|---|---|
| `Invoke-PostgresNightlyDump.ps1` | `pg_dump -Fc` of each database to `C:\ShopInventoryBackups\staging\<UTC time>Z\`, reads each file back with `pg_restore --list`, hashes it, copies the set to the share, checks every hash there, then writes `manifest.json`. A folder without a manifest is an incomplete copy. Prunes sets older than 14 days, only after a good night, never below 3 sets. |
| `Test-PostgresDumpRestore.ps1` | Restores the newest set into `restorecheck_<name>` databases, counts every table in the copy and in live, then drops the copies. It only ever creates or drops `restorecheck_*` databases. |
| `Register-PostgresNightlyDump.ps1` | Copies the scripts to `C:\ShopInventoryBackups\scripts`, locks that folder to administrators and the task account, and registers `\ShopInventory\PostgreSQL nightly dump` (daily 01:30) and `\ShopInventory\PostgreSQL restore check` (Sunday 03:30). |
| `PostgresBackup.Common.ps1` | Shared: finds `pg_dump`, reads the connection string from the live API slot's `web.config` on every run (so a password change needs nothing else). |

Results go to `last-run.json` (staging folder and share), `last-restore-check.json` (share), logs in
`C:\ShopInventoryBackups\logs`, and the Application event log, source `ShopInventoryBackup`:
1000 dump succeeded, 1001 dump failed, 1010 restore check passed, 1011 restore check failed.

**What the restore check fails on:** a hash that does not match the manifest, any `pg_restore`
error, a table listed in the dump but missing from the copy, a table empty in the copy while live
holds 1,000 rows or more, or a copy with under half the live rows. Rows written since the dump, a
queue that filled overnight, and a table a migration added after the dump are printed as notes.

**If the share is down** the dump still completes on `C:` (a local set with its own manifest, which
a restore can use) and the night is reported as failed with the reason.

### Install

On `.9`, elevated Windows PowerShell 5.1, from a checkout:

```powershell
# 1. Prove it by hand first, to the share, as yourself.
.\scripts\Invoke-PostgresNightlyDump.ps1 -Destination '\\10.10.10.254\svr_backup\ShopInventory-pgdump'
.\scripts\Test-PostgresDumpRestore.ps1   -Root        '\\10.10.10.254\svr_backup\ShopInventory-pgdump'

# 2. Then schedule it, as an account that can write to the share.
.\scripts\Register-PostgresNightlyDump.ps1 -Destination '\\10.10.10.254\svr_backup\ShopInventory-pgdump' -Credential (Get-Credential)
```

Before step 1, check:

- **Room.** The dump stages on `C:` and refuses to start without the databases' total size plus 5 GB
  free; the restore check needs about the size again plus 10 GB. `Get-DisasterRecoveryState.ps1`
  prints both the database sizes and the free space.
- **The share.** The account the task runs as needs write access. SYSTEM can only reach the NAS if
  the share grants `KFL-DNS2$`.
- **Locks.** `pg_dump` holds ACCESS SHARE locks for its whole run, so an EF migration that alters a
  table waits for it. 01:30 is well clear of the 19:30 deploy window.
- **workshopdb** is not included. Add it with `-Databases ShopInventory, ShopInventoryWeb, workshopdb`
  once the Workshop app's owner agrees.

### Installed on 2026-11-23

Installed with a folder on `.9` as the destination, because the share in the commands above did not
exist: on that day `\\10.10.10.254\svr_backup` was not visible on the NAS (a TrueNAS box, back from
being off the network since 20 November). `POD-upload`, the one share the server's own account can
write to, can be listed without signing in, so it is no place for a dump of every customer and sale.

```powershell
.\Invoke-PostgresNightlyDump.ps1 -Destination 'C:\ShopInventoryBackups\sets'
.\Test-PostgresDumpRestore.ps1   -Root        'C:\ShopInventoryBackups\sets'
.\Register-PostgresNightlyDump.ps1 -Destination 'C:\ShopInventoryBackups\sets' -RunAsSystem
```

- **What ran.** The dump by hand took about two minutes and wrote 85 MB (`ShopInventory` 74 MB from
  842 MB on disk, `ShopInventoryWeb` 11 MB from 183 MB). The restore check passed: 153 and 35 tables,
  differing from live only by rows written since the dump. Then each task was started once under its
  own account, SYSTEM: the dump finished with result 0 and the restore check passed against its set.
- **Room.** Fourteen sets are a little over 1 GB, on a `C:` with 147 GB free.
- **Scripts.** The tasks run the copies in `C:\ShopInventoryBackups\scripts`. The four files they
  were installed from are in `C:\Deploy\ShopInventory-pgdump`.

**To copy the sets off the server**, make a share on the NAS that `KFL-DNS2$` can write to and
nobody can read without signing in, then run the third command again with that share as
`-Destination`. It replaces both tasks. The sets already in `C:\ShopInventoryBackups\sets` stay
where they are and are no longer pruned; copy or delete them by hand.

## Before you need it

These live only on `.9`. If the VM is lost, so are they. Copy them somewhere safe now, and again after
any change. They are secrets, so the copy needs the same care as a password vault.

- `web.config` of each live slot: `C:\inetpub\ShopInventory-API-Blue|Green` and
  `C:\inetpub\ShopInventory-Web-Blue|Green`. They hold the connection strings, the customer-portal
  signing secret, `OpenWA__*`, the SAP settings and the API keys.
- `firebase-service-account.json` from the live API slot (push notifications to the van app).
- The deploy credential files the runner uses (see
  [github-actions-deploy-runner.md](github-actions-deploy-runner.md)).
- The TransferEventListener install and config (`10.10.10.9:5050`, separate repo).
- The OpenWA install, if it runs on `.9` (see [whatsapp-production.md](whatsapp-production.md)). A
  new host will need the handset re-paired.

Also on `.9`, and also lost with it: `workshopdb` (~2 GB, the KefalosWorkshop app), `FDMS`,
`security3`. The standby copies them, since it replicates the whole instance, but nothing else does.

## Scenario A: `.9` is lost

Use this when `.9` is gone or cannot be brought back within an acceptable time: VM deleted, disk
dead, host unrecoverable, or ransomware on its file system. File-level ransomware does not spread
to `.58`, because physical replication ships WAL records, not files.

**Do not start this if `.9` might come back on its own.** Two writable primaries split the data,
and nothing merges them afterwards.

### 1. Fence `.9`

Make sure `.9` cannot accept writes before `.58` does:

- If `.9` still boots: `Stop-Service postgresql-x64-17` and stop both IIS app pools
  (`ShopInventoryAPI*`, `ShopInventoryWeb*`), then set the PostgreSQL service to **Disabled** so a
  reboot does not bring it back.
- If it does not: power the VM off in vSphere and disconnect its network adapter.

### 2. Check what `.58` holds

In `psql` on `.58`, against any database:

```sql
SELECT pg_is_in_recovery()             AS still_standby,   -- expect t
       pg_last_wal_receive_lsn()       AS received,
       pg_last_wal_replay_lsn()        AS replayed,        -- expect = received
       pg_last_xact_replay_timestamp() AS last_commit_replayed;
```

`last_commit_replayed` is the last moment of data you will have. Replication is asynchronous, so
anything committed on `.9` after it is lost. Record it; it is your measured RPO.

If `replayed` is behind `received`, wait for it to catch up before promoting.

### 3. Promote `.58`

```sql
SELECT pg_promote();          -- waits up to 60 s, returns t on success
SELECT pg_is_in_recovery();   -- must now be f
```

`.58` is now the primary. From here, `.9` must never start as a primary again (step 1 and step 8).

### 4. Put current code on `.58`

`.58` has ShopInventory API and Web sites in IIS, but on an **old build**: deploys have skipped it
since 2026-09-14 (`ADDITIONAL_PRODUCTION_SERVERS=none`). Its Web slot's `web.config` points at
**`.9`'s** `ShopInventoryWeb` database. Both must change before it takes traffic.

The runner lives on `.9`, so it went with it. Deploy by hand from a machine that can open a
deployment session to `.58`. `.58` is not domain-joined, so that machine needs `10.10.10.58` in its
`TrustedHosts` (see "Troubleshooting" in the runner doc):

```powershell
.\Update-Production.ps1 `
    -ProductionServer 10.10.10.58 `
    -DeployTarget Both `
    -ApiDbConnectionString "Host=localhost;Port=5432;Database=ShopInventory;Username=<user>;Password=<password>;..." `
    -WebDbConnectionString "Host=localhost;Port=5432;Database=ShopInventoryWeb;Username=<user>;Password=<password>;..."
```

- Take the rest of each string (pool sizes, timeouts) from the saved `.9` `web.config`.
- The Web database is **`ShopInventoryWeb`**, capital letters. A lowercase `shopinventoryweb` also
  exists and is stale; it is only named in a `web.config` left over from May.
- The deploy applies EF migrations. The promoted database is at `.9`'s schema, so there should be
  none. If it reports any, stop and find out why.
- Copy the saved secrets into `.58`'s live slots: the `web.config` values the deploy does not
  set itself, and `firebase-service-account.json` into the API slot.

### 5. Move traffic

`sis.kefaloscheese.com` resolves on the LAN to `10.10.10.10`, an nginx box that forwards to `.9`.
Change its upstream to `10.10.10.58` and reload nginx. **Its config has never been read into this
repo**: find the file and write the path here the first time you do this.

### 6. Bring back the other `.9` services

- **TransferEventListener**: install on `.58`, or on another host, and point its ShopInventory URL
  at the new API. Stock snapshots stop adjusting to SAP transfers until this is back.
- **OpenWA**: start it on `.58`, re-pair the handset, and recreate the webhook (row 4 of
  [whatsapp-production.md](whatsapp-production.md)). A paired session with no webhook looks healthy
  and delivers nothing.
- **Deploy runner**: register a runner on `.58` and change the workflow's primary server, or deploy
  by hand until `.9` is rebuilt. Until one of those is done, merges to `main` do not deploy.

### 7. Verify

- `https://sis.kefaloscheese.com/health/ready` says `Healthy`, and `/api/health` shows every check.
- `Get-DisasterRecoveryState.ps1`, run on `.58`, shows `is_standby = f`, `ClusterNodes` with `.58`
  on the new build stamp, and `.58` as the only Quartz member.
- A till sale and a van sale reach SAP. The durable queues (invoice, transfer, incoming payment)
  drain.

### 8. Rebuild `.9` as the new standby

Once `.9` is repaired or replaced, seed it from `.58` with
[postgresql-standby-seeding-10.10.10.58.md](postgresql-standby-seeding-10.10.10.58.md), with the two
hosts swapped. Never start `.9`'s old data directory as a primary: it forked from `.58` at the
promotion and is wrong from that point on.

## Scenario B: bad data

A bad migration, a mass update or delete, a script run against the wrong database, or a malicious
change through the application.

**The restore point is last night's dump** (01:30, since 2026-11-23; see
[Restoring from a nightly dump](#restoring-from-a-nightly-dump)). There is nothing in between: the
standby already holds the damage, and WAL archiving is off. For what the dump does not hold:

- **SAP** holds every document that was posted. ShopInventory data that mirrors SAP (documents,
  business partners, items, prices) can be rebuilt from it by the sync jobs.
- **The in-app JSON backups** hold users, config, webhooks and audit logs as of their date, and
  nothing else. They have to be reloaded by hand; the app's restore does not write.
- **The audit log and application logs** may be enough to reverse a narrow change by hand.

What to do first:

1. Stop the damage from spreading: stop the Quartz-running API app pool if a job is doing it, or
   revoke the account or key making the changes.
2. Work out the scope: which tables, which rows, since when.
3. Repair from the dump (below), from SAP, from the audit log, or by hand. Record what could not be
   recovered.

### Restoring from a nightly dump

The rows of the portal's `BrowserSessions` table are not in a dump, because they are live sign-ins. After a
restore of `ShopInventoryWeb`, everybody signs in to the portal again. The server runs its own copy of the
dump scripts, so a change to them takes effect only once `Register-PostgresNightlyDump.ps1` is run again.

1. Pick the last set from **before** the damage: the folder names under
   `C:\ShopInventoryBackups\sets` are the UTC time each dump started. Its `manifest.json` gives
   `startedUtc`. Everything written after that is not in it.
2. Restore it beside live, without touching live:

   ```powershell
   C:\ShopInventoryBackups\scripts\Test-PostgresDumpRestore.ps1 -SetPath 'C:\ShopInventoryBackups\sets\<set>' -Databases ShopInventory -Keep
   ```

   That leaves `restorecheck_shopinventory` holding the night's data, and prints how each table
   differs from live, which is a first measure of the damage.
3. **Narrow damage** (some rows of some tables): copy the rows back from `restorecheck_shopinventory`
   into `ShopInventory` with SQL. Anything written to those rows since the dump is lost, so check
   the audit log for it first.
4. **Wide damage** (a bad migration, a whole table): stop both API slots' and both Web slots' app
   pools, then swap the databases. Everything written since the dump is lost unless SAP or the
   audit log has it.

   ```sql
   ALTER DATABASE "ShopInventory" RENAME TO "ShopInventory_damaged_<yyyymmdd>";
   ALTER DATABASE "restorecheck_shopinventory" RENAME TO "ShopInventory";
   ```

   A rename fails while anything is connected to either database; the client-address list in
   `Get-DisasterRecoveryState.ps1` shows who is. The standby replicates the rename. Start the app pools and check `/health/ready`. Keep the
   damaged copy until the business has confirmed nothing else is missing.
5. Drop `restorecheck_shopinventory` when finished, if it was not swapped in.

## Scenario C: `.58` is lost

Production is unaffected, but it now has no standby, and `.9` keeps WAL for the slot
`shopinventory_failback_1058` until the slot is dropped or `.58` returns.

1. Watch `retained_wal` in the replication-slot section of `Get-DisasterRecoveryState.ps1`. `.9`
   had 131 GB free on 2026-09-22.
2. If `.58` will be back within days, leave the slot so it can catch up without reseeding.
3. If not, drop the slot on `.9`, as an operator decision:
   `SELECT pg_drop_replication_slot('shopinventory_failback_1058');`
4. Rebuild with [postgresql-standby-seeding-10.10.10.58.md](postgresql-standby-seeding-10.10.10.58.md).

## Scenario D: SAP is down

Not a data-loss event. ShopInventory degrades through its durable queues. See "Feature Degradation
Rules" in [postgresql-ha.md](postgresql-ha.md).

## Open items

In the order they close the biggest gap. Update this page as each one lands.

1. **Nightly `pg_dump`**: installed on `.9` on 2026-11-23, restore check passed (see
   [Installed](#installed-on-2026-11-23)). Still open: **a copy off `.9`**, which needs a share on
   the NAS that `KFL-DNS2$` can write to; and something that *tells* someone when a night fails.
   Today a failure lands in the event log (1001/1011) and in `Get-DisasterRecoveryState.ps1`, which
   only helps if someone looks.
2. **WAL archiving** to storage off `.9`, which gives point-in-time recovery. Needs a PostgreSQL
   restart on `.9`.
3. **AOMEI**: find out why `System Backup(1)` stopped in October 2024, and either schedule it
   (weekly whole-server image) or remove it so it stops looking like protection.
4. **VMware**: find out whether `.9` and `.58` are snapshotted, how often, and how long snapshots are
   kept.
5. **A copy outside the building.** `.9`, `.58` and the NAS may share one site.
6. **The nginx config** on `10.10.10.10`: read it and record the upstream in step 5 above.
7. **A drill.** Scenario A has never been run. Do it once against a copy, and record the time to
   `Healthy` and the RPO from step 2.
