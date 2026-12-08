# The attachment store and its spool

Every uploaded attachment (POD photos, crate PODs, van PODs, payment and purchase order documents) is
written below `FileStorage:UploadPath`, in `attachments\{EntityType}\{EntityId}\{guid}.{ext}`. Its row in
`DocumentAttachments` holds the full path in `StoredFileName`.

In production `uploads\attachments` is a link to a share on the NAS. Both API slots use the same upload
root. When the NAS cannot be reached, each file call through the link waits 20 to 60 seconds before it
fails.

## What happens when the store is down

- **The probe notices.** Once a minute the API writes a test file into `attachments` and each folder
  directly below it (`AttachmentStorageMonitor`). The `attachment-storage` check on `/api/health` reports
  the last result: `Degraded` after one failed write, `Unhealthy` after two. The alert mail goes out on
  `Unhealthy`.
- **Uploads go to the spool.** While the last test write has failed, or one has waited 15 seconds or
  more, uploads are written to `uploads\attachments-spool\{EntityType}\{EntityId}\` on the server's own
  disk instead, without trying the store. An upload that arrives before the probe notices tries the
  store, waits for it to fail, and then goes to the spool. Either way the upload succeeds, and the row
  points at the spooled file, so the attachment can be viewed at once.
- **Spooled files are moved back.** Every minute, once the store has taken a test write again, the API
  copies each spooled file into the same place under `attachments` (through a `.moving` file that is
  renamed when complete), points the row at the copy, and deletes the spooled file and any folder it
  leaves empty. A pass stops at the first copy the store refuses, and the next pass starts again from
  the oldest file. Only one process moves files at a time: a pass holds `attachments-spool\.mover.lock`,
  and a process that cannot take it leaves the pass to the other.
- **An upload is refused only if both fail.** If the spool cannot be written either, the upload gets
  the retryable 503 it got before the spool existed, and the handset sends it again later.

## Things to know

- **The spool is on one server.** A spooled file can only be served by the server that took it, until
  it has been moved. Only the primary takes uploads, so in practice this matters only if traffic moves
  to the standby during an outage.
- **The outage still alerts.** `attachment-storage` stays `Unhealthy` while the store is down, and its
  message counts the uploads waiting on the server. Bring the store back: the spool only buys time.
- **`Degraded` with `spoolMoveError`** means the store takes test writes but refused a move, for
  example a folder it will not create. Spooled files stay where they are and are still served; the
  move is retried every minute and the warning is logged once.
- **`spooledWithoutRecord`** counts spooled files no row points to: an upload still being written, or
  one whose request died between writing the file and saving its row. They are left alone and never
  alerted on. One that is hours old is an orphan and can be deleted.

## Checking it on the server

```powershell
$spool = 'C:\inetpub\ShopInventory-API\uploads\attachments-spool'
Get-ChildItem $spool -Recurse -File -Exclude .mover.lock | Measure-Object Length -Sum
```

The `attachment-storage` entry of `/api/health` gives the same count in `spooledUploads`. The API log has one line per spooled upload (`Kept an upload for ...` when the store was already known
to be down, a warning `The attachment store refused an upload ...` when it was tried first), and
`Moved N upload(s) kept on this server into the attachment store` for each pass that moved some.
