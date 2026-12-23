# Replacing the JWT signing key

The API signs staff access tokens with `Jwt:SecretKey`. The key van sales customers' tokens are signed
with is derived from it, so replacing it replaces both.

## Where the key lives

`Jwt__SecretKey` in each API slot's `web.config` (`C:\inetpub\ShopInventory-API-Blue` and `-Green`).
A deploy copies the live slot's `web.config` into the new slot, so the key survives deploys.

Nothing else uses it:
- The portal has a key of its own, `CustomerPortal__JwtSecret`.
- The tills, the handsets and the mobile app hold tokens, not the key.

`Replace` looks through the server's other IIS sites, scheduled tasks and machine variables first, and
refuses if it finds the key there.

## What it costs

- **The live API restarts once**, about 10 s and up to 35 s.
- **Every access token issued before the change is refused.** The portal, the tills, the handsets and
  the mobile app then renew by themselves, because a renewal does not depend on this key. Only somebody
  whose sign-in had run out anyway signs in again.
- A one-time code sent to a van sales customer just before the change has to be sent again.

Run it after 19:45 CAT, when the shops are closed and the 19:30 deploy has finished. The script refuses
while a deploy is running.

## Steps

Run both from a checkout of this repository on the laptop, on the office network or the VPN. Type the
KEFALOS login at the prompt.

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\Rotate-JwtSigningKey.ps1 -Step Inspect -ComputerName 10.10.10.9
```

It only reads. Go on if it ends with `Replace can run`.

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File .\scripts\Rotate-JwtSigningKey.ps1 -Step Replace -ComputerName 10.10.10.9
```

It ends with `Replace done` once the live API has refused the old key and taken the new one. If the API
does not take the new key, the script puts the old `web.config` files back and says so.

Then:
1. Open the portal and check that you are still signed in. Check a till and a handset when they are next used.
2. Delete the `web.config.bak-<time>` files the script listed. They hold the old key and the other settings.

`C:\inetpub\ShopInventory-backup-latest-API` still holds the old key until the next deploy replaces it.
Do not restore that `web.config` after a replacement.

A server that runs its own copy of the API has its own key. Run the steps there too.

## Tests

`scripts/Test-RotateJwtSigningKey.ps1` runs both steps against fake sites, with the undo paths. The Tests
workflow runs it in PowerShell 7 and Windows PowerShell 5.1.
