# ShopInventory API Documentation

## Overview

| Property | Value |
|----------|-------|
| **Base URL** | `/api` |
| **Protocol** | HTTPS (enforced in production) |
| **Database** | PostgreSQL |
| **ERP Integration** | SAP Business One (Service Layer) |
| **Fiscal Integration** | ZIMRA FDMS via https://fiscal.kefaloscheese.com/ |
| **Payment Gateways** | PayNow, Innbucks, Ecocash |
| **API Format** | JSON |

## API Versioning

- Current default API version: `1.0`
- Base URL remains: `/api`
- If no API version is supplied, the server uses version `1.0`
- Clients can request a specific API version with the `X-API-Version` header or the `api-version` query string
- Breaking contract changes must be introduced in a new API version; existing version `1.0` endpoints remain supported for current clients
- Changes a caller has to act on are recorded in [CHANGELOG.md](CHANGELOG.md), including endpoints kept working under an older name

Examples:

- `GET /api/Health`
- `GET /api/Health?api-version=1.0`
- `X-API-Version: 1.0`

---

## Table of Contents

- [Authentication](#authentication)
- [Authorization & Permissions](#authorization--permissions)
- [Rate Limiting](#rate-limiting)
- [Security Headers & Middleware](#security-headers--middleware)
- [Idempotency](#idempotency)
- [Common Response Patterns](#common-response-patterns)
- [Endpoints](#endpoints)
  - [Auth](#1-auth)
  - [Password Management](#2-password-management)
  - [Two-Factor Authentication](#3-two-factor-authentication)
  - [Users](#4-users)
  - [User Management](#5-user-management)
  - [User Activity](#6-user-activity)
  - [Products](#7-products)
  - [Stock](#8-stock)
  - [Prices](#9-prices)
  - [Invoices](#10-invoices)
  - [Credit Notes](#11-credit-notes)
  - [Sales Orders](#12-sales-orders)
  - [Quotations](#13-quotations)
  - [Purchase Orders](#14-purchase-orders)
  - [Incoming Payments](#15-incoming-payments)
  - [Payment Gateways](#16-payment-gateways)
  - [Inventory Transfers](#17-inventory-transfers)
  - [Business Partners](#18-business-partners)
  - [Exchange Rates](#19-exchange-rates)
  - [GL Accounts](#20-gl-accounts)
  - [Cost Centres](#21-cost-centres)
  - [Documents](#22-documents)
  - [Reports](#23-reports)
  - [Item Volume Conversions](#23a-item-volume-conversions)
  - [Report Product Groups](#23b-report-product-groups)
  - [Statements](#24-statements)
  - [Notifications](#25-notifications)
  - [Webhooks](#26-webhooks)
  - [Backups](#27-backups)
  - [Rate Limit Management](#28-rate-limit-management)
  - [SAP Settings](#29-sap-settings)
  - [SAP User Accounts](#29a-sap-user-accounts)
  - [Desktop Integration](#30-desktop-integration)
  - [Trading Cut-off](#30a-trading-cut-off)
  - [Customer Portal](#31-customer-portal)
  - [Fiscalisation](#32-fiscalisation)
  - [Health](#33-health)
  - [Van Sales](#34-van-sales)
  - [Timesheets](#35-timesheets)
  - [Route Customers](#36-route-customers)
  - [Crates](#37-crates)
  - [Merchandiser](#38-merchandiser)
  - [Sync & SAP Connection](#39-sync--sap-connection)
  - [Call Timings](#39a-call-timings)
  - [WhatsApp](#40-whatsapp)
  - [Customer Documents on WhatsApp](#40a-customer-documents-on-whatsapp)
  - [Daily Sales on WhatsApp](#40b-daily-sales-on-whatsapp)
  - [Email](#41-email)
  - [Push Notifications](#42-push-notifications)
  - [Exception Center](#43-exception-center)
  - [Live Transactions](#43a-live-transactions)
  - [Approval Process](#44-approval-process)
  - [Fiscal Device Offline Leases](#45-fiscal-device-offline-leases)
  - [Batches](#46-batches)
  - [App Version](#47-app-version)
  - [Maintenance Mode](#47a-maintenance-mode)
  - [Purchasing Documents](#48-purchasing-documents)
  - [Van Sales Customer Ordering](#49-van-sales-customer-ordering)
  - [Credit Note Approvals (SAP)](#50-credit-note-approvals-sap)
  - [Held Transfers (SAP)](#50a-held-transfers-sap)
  - [Shops](#51-shops)
  - [Market Breakages](#52-market-breakages)
  - [Stock Write-offs](#53-stock-write-offs)
  - [Count Variance](#54-count-variance)
  - [Factory Transfers](#55-factory-transfers)
- [DTOs Reference](#dtos-reference)

---

## Authentication

The API supports two authentication methods:

### JWT Bearer Token

Include the token in the `Authorization` header:

```
Authorization: Bearer <access_token>
```

| Setting | Value |
|---------|-------|
| Issuer | `ShopInventoryAPI` |
| Audience | `ShopInventoryClients` |
| Access Token TTL | 60 minutes |
| Refresh Token TTL | 7 days |

**Login Flow:**

1. `POST /api/Auth/login` with username/password
2. If 2FA is enabled, response includes `RequiresTwoFactor: true` and a `TwoFactorToken`
3. Re-submit login with the 2FA code and token
4. On success, receive `AccessToken` + `RefreshToken`
5. Use `POST /api/Auth/refresh` before the access token expires

### API Key

Include the key in the `X-API-Key` header:

```
X-API-Key: <api_key>
```

API keys are configured server-side with assigned roles and optional expiration dates.

---

## Authorization & Permissions

### Roles

Users are assigned one role: `Admin`, `Manager`, `User`, `Cashier`, `StockController`, `DepotController`, `PodOperator`, or `ApiUser`.

### Policies

| Policy | Required Roles |
|--------|---------------|
| `AdminOnly` | Admin |
| `ApiAccess` | Admin, ApiUser, User, Cashier, StockController, DepotController, Manager, PodOperator |
| `ServiceKeyOnly` | An Admin or ApiUser **API key with no user token**. Integration callbacks only: `POST /api/DesktopIntegration/fiscal-transactions` and `POST /api/DesktopIntegration/webhook/transfer-event` |

`ApiAccess` admits every staff role, so no write may rely on it alone: each `POST`, `PUT`, `PATCH`
and `DELETE` also carries a permission, a narrower role gate or `ServiceKeyOnly`.
`scripts/check_api_write_gates.py` enforces this in CI; the few writes exempt from it (a user's own
password, 2FA and devices, POSTs that only read) are listed in that script with the reason for each.

### Fine-Grained Permissions

Endpoints may require specific permissions checked via the `[RequirePermission]` attribute:

| Category | Permissions |
|----------|-------------|
| **Dashboard** | `dashboard.view` |
| **Products** | `products.view`, `products.create`, `products.edit`, `products.delete`, `products.manage_prices` |
| **Invoices** | `invoices.view`, `invoices.create`, `invoices.edit`, `invoices.delete`, `invoices.void` |
| **Sales Quotations** | `quotations.view`, `quotations.create`, `quotations.edit`, `quotations.delete` |
| **Credit Note Approvals** | `creditnotes.approve`, `creditnotes.add_approved` |
| **Purchasing** | `purchasing.view`, `purchasing.create`, `purchasing.edit`, `purchasing.delete`, `purchasing.approve`, `purchasing.receive` |
| **Payments** | `payments.view`, `payments.create`, `payments.refund`, `payments.process_refunds` |
| **Inventory** | `stock.view`, `stock.edit`, `stock.transfer`, `stock.adjust`, `inventory.view`, `inventory.transfer`, `inventory.adjust` |
| **Reports** | `reports.view`, `reports.export` |
| **Customers** | `customers.view`, `customers.create`, `customers.edit`, `customers.delete` |
| **Users** | `users.view`, `users.create`, `users.edit`, `users.delete`, `users.manage_roles`, `users.manage_permissions` |
| **Settings** | `settings.view`, `settings.edit`, `settings.manage`, `settings.integrations` |
| **Audit** | `audit.view`, `audit.export` |
| **System** | `sync.view`, `sync.manage`, `system.admin`, `backups.view`, `backups.create`, `backups.restore`, `backups.delete` |

`ShopStock` is a shop's stock user, such as the factory shop's: `stock.transfer` and
`inventory.transfer` with the stock reads, scoped by `assignedWarehouseCodes` like a DepotController,
and no other office pages. It is a different account from a `StockController` (Stock Officer).

`Manager` runs the business and leaves the system to `Admin`. Its defaults read invoices, payments,
sales orders and quotations without raising them (`*.view`, plus `salesorders.approve`), and keep
purchasing, stock, credit note approvals, reports, customers and the van oversight. They hold nothing
in Users, Settings, Audit or System, and not `vansales.routes.manage`: selling routes, route
customers' app sign-ins, document templates, sync and the transfer listener are the administrator's.

---

## Rate Limiting

| Scope | Limit | Window |
|-------|-------|--------|
| Global, per caller | 100 requests | 60 seconds |
| Auth endpoints | 10 requests | 60 seconds |
| Queue limit | 10 (none on auth endpoints) | — |

When rate-limited, the API returns **HTTP 429 Too Many Requests** with a `Retry-After` header.

The global limit is counted per signed-in user. A request with an API key and no valid user token is
counted against the key, and one with neither against the client IP address. A key sent beside a user's
token does not change whose allowance is spent.

The auth limit (sign-in, two-factor, passkey sign-in, refresh, biometric sign-in, and the van sales
and customer sign-in, code and refresh routes) is counted per client IP address, not per API key, so
sign-ins the Web proxies count against the browser's own address. A request over it is refused at
once, not queued.

---

## Security Headers & Middleware

All responses include:

| Header | Value |
|--------|-------|
| `X-Frame-Options` | `DENY` |
| `X-Content-Type-Options` | `nosniff` |
| `X-XSS-Protection` | `1; mode=block` |
| `Content-Security-Policy` | Strict (relaxed for Swagger UI) |
| `Cache-Control` | `no-store, no-cache` for mutating requests; `public, max-age=300` for GET requests |

---

## Idempotency

For POST/PUT operations on critical endpoints, include an `Idempotency-Key` header to prevent duplicate submissions:

```
Idempotency-Key: <unique-uuid>
```

**Supported endpoints:**
- `/api/Invoice`
- `/api/SalesOrder`
- `/api/CreditNote`
- `/api/IncomingPayment`
- `/api/InventoryTransfer`
- `/api/Payment`

Idempotency keys expire after **60 minutes**.

### Recovering an order from its key

A replayed key does **not** return the original document. Within the 60 minute window the
middleware answers a repeat of the same `Idempotency-Key` with the first request's status code and a
bare `{ "message": ... }` body, and after the window expires the request reaches the handler, where
sales orders are deduplicated again on the persisted `clientRequestId`. Either way a client that
lost the original response — a timeout, a dropped connection, a process kill — cannot learn the
order number from a retry.

For mobile sales orders, ask instead:

```
GET /api/Merchandiser/mobile/orders/by-client-request/{clientRequestId}
```

Returns the caller's own mobile order created under that key, or **404** when no order exists yet —
which is the server confirming the request is still safe to send. A client must not read a transport
failure on this call as a 404.

`POST /api/SalesOrder` requires a key on every create, whatever the order's source. The middleware
lets merchandiser, sales rep, ADR and sales roles through without an `Idempotency-Key` header,
because their older clients send `clientRequestId` in the body instead — and the controller folds
the header into that field before validation, so either one satisfies the rule. A request carrying
neither is refused with **400**, naming both ways to supply it.

### Endpoints that replay the real document

These do their own durable idempotency in the handler, which persists the response and replays the
actual document on a repeated key:

| Endpoint | Key carrier |
| --- | --- |
| `POST /api/Invoice` | `clientRequestId` body field (or `Idempotency-Key` header) |
| `POST /api/CreditNote` | `clientRequestId` body field (or `Idempotency-Key` header) |
| `POST /api/CreditNote/from-invoice/{invoiceId}` | `clientRequestId` body field (or `Idempotency-Key` header) |
| `POST /api/IncomingPayment` | `clientRequestId` body field (or `Idempotency-Key` header) |
| `POST /api/InventoryTransfer` | `clientRequestId` body field (or `Idempotency-Key` header) |
| `POST /api/Quotation` | `clientRequestId` body field (or `Idempotency-Key` header) |
| `POST /api/crates/transactions/{id}/pods` | `clientRequestId` form field (or `Idempotency-Key` header) |
| `POST /api/crates/transactions/{id}/grvs` | `clientRequestId` form field (or `Idempotency-Key` header) |

`IdempotencyMiddleware` deliberately stands aside for these routes, because its own in-memory replay
would short-circuit the request and answer with a bare message instead of the document. Ownership is
per exact route, not per controller: every other route under the same controllers still relies on
the middleware.

Incoming payments are the route that needs this most, and the only one on the list with no key of
its own in SAP: `clientRequestId` is not forwarded to the Service Layer and there is no lookup by
reference, so the stored response is the only way a caller that lost its reply can learn the payment
exists rather than sending it a second time. Inventory transfers and quotations also look their key
up among their own records, so a resubmission is answered from those even after the key expires.

### Invoice creation: the key is written into SAP

`POST /api/Invoice` is the strictest case in the system, because a duplicate is a second fiscal
receipt that cannot be withdrawn from ZIMRA. An invoice that names no `U_Van_saleorder` of its own
is posted carrying one derived from the caller's key — `WEB-<key>`, or `WEB-<fingerprint>` when the
key is too long or carries characters SAP will not take — so the document can be found in SAP
afterwards by anyone holding the key, this server included. `clientRequestId` itself is never sent
to SAP, which is why the derived reference exists at all.

A caller may still supply its own `U_Van_saleorder`, and it is used as-is. It may not be one the
system generates for itself (`DS-`, `CONSOL-`, `WEB-`, or a reference belonging to a till sale):
those return **400 `Invoice.ReservedSaleReference`**.

Three answers to a retry, and they mean different things:

| Response | Meaning |
| --- | --- |
| **201** with the original body | The first attempt finished; this is its stored response, same `DocEntry`. |
| **200/201** "Invoice already exists" | SAP holds an invoice under this key. Nothing was posted again. |
| **409 `Idempotency.PostOutcomeUnknown`** | An earlier attempt sent a post whose outcome is not known, and SAP does not show the document yet. Nothing was sent. Retry shortly. |

A client that hangs up does not stop the post. Once the request has left for SAP it runs to
completion regardless of the caller — a closed tab, a proxy timeout, a navigation away — because an
invoice SAP has taken must not be one this side never learned the number of. If the reply is lost
anyway, the handler asks SAP on the key and returns the invoice it finds, so the caller is answered
with the document rather than sent to go and look for it. A request abandoned *before* the post is
simply dropped, and nothing is sent.

The last one is a wait, not a failure. A post whose reply was lost — a timeout, a dropped
connection — leaves its claim standing deliberately, because SAP may hold the invoice and simply not
be showing it yet; the retry asks SAP rather than posting again. Once SAP shows it, the retry is
handed that invoice. If SAP still shows nothing after
`Security:IdempotencyUnresolvedPostGraceMinutes` (default 15), the post never landed and the retry
posts normally. A refusal from SAP releases the claim immediately, so a document that only needs
fixing stays retryable under the same key.

### Credit notes: the same key, in NumAtCard

A credit note is the strictest case of all — a duplicate is a second ZIMRA credit receipt against
one return — and until recently it reached SAP carrying nothing that identified it. Both create
routes now write `CN-{key}` (or `CN-{fingerprint}` for a long or awkward key) into the credit note's
**`NumAtCard`**, derived from the caller's idempotency key, and ask SAP about that reference before
posting anything. `NumAtCard` rather than a UDF because it is a standard field on every marketing
document; this system writes nothing else into it, and a caller cannot set it.

The retry answers match the invoice route, with one difference: **409 `Idempotency.PostOutcomeUnknown`**
here means an earlier attempt's outcome is unresolved and nothing was sent again. Once
`Security:IdempotencyUnresolvedPostGraceMinutes` has passed the retry proceeds, and SAP is asked
about the reference before anything is posted — so it adopts the credit note if one exists and
raises one only if none does.

Two related guards, both of which used to fail open:

- A credit note SAP refuses returns **400 `CreditNote.SapRejected`** and releases the key, so the
  document can be corrected and sent again under it. A failure that is *not* SAP's own answer — a
  gateway error, a timeout — keeps the key instead, because the credit note may exist behind it.
- `POST /api/CreditNote/from-invoice/{invoiceId}` refuses when SAP cannot be asked what the invoice
  has already been credited. It used to fall back to the local database, which does not hold a
  credit note whose reply was lost, and so cleared a second full credit note against the invoice.

The local record is written before fiscalisation is attempted, and neither the post nor the save
runs on the caller's connection: a client that hangs up mid-request no longer leaves a credit note
in SAP that this side has no record of.

The key must stay stable across retries of one submission and be retired once it succeeds or once
the submission's content changes — reusing a key with a different payload returns **409
`Idempotency.RequestMismatch`**. Only successful submissions are recorded, so a refusal (negative
quantity, no variance, missing merchandiser POD) stays retryable once the cause is fixed.

---

## Common Response Patterns

### Paginated List Response

```json
{
  "page": 1,
  "pageSize": 20,
  "totalCount": 150,
  "totalPages": 8,
  "hasMore": true,
  "items": [ ... ]
}
```

### Error Response

```json
{
  "error": "Description of what went wrong",
  "details": "Additional context (optional)"
}
```

### Validation Error (400)

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
  "title": "One or more validation errors occurred.",
  "status": 400,
  "detail": "The request contains validation errors.",
  "instance": "/api/whatsapp/sessions",
  "errors": {
    "FieldName": ["Error message"]
  },
  "code": "FieldName",
  "errorDetails": [
    { "code": "FieldName", "description": "Error message", "type": "Validation" }
  ],
  "traceId": "00-..."
}
```

`errors` is the contract — the RFC 9457 / ASP.NET dictionary of field name to messages, and the
only member a client should read messages out of. Everything alongside it is a convenience:

| Member | What it is |
|--------|------------|
| `code` | The first error's code, for a client that branches on one |
| `errorDetails` | Every error with its code and `ErrorType`, for logging and diagnostics |
| `traceId` | Correlates the response with the server log |

`errorDetails` is deliberately not called `errors`: it used to be, and because
`ProblemDetails.Extensions` is `[JsonExtensionData]` the response carried the key twice — once as
the dictionary and once as this array. A strict parser may reject such a document outright, and
`JsonDocument`, which does not, resolved the name to the array rather than the dictionary.

Refusals that are not validation failures (`404`, `409`, and the rest) carry no `errors` dictionary
at all. Read `detail` for the sentence to show, `code` to branch on, `errorDetails` for the list.

---

## Endpoints

### 1. Auth

**Base route:** `/api/Auth`

#### POST `/api/Auth/login`

Login with username and password.

- **Auth:** None (Anonymous)
- **Request Body:**

```json
{
  "username": "string",
  "password": "string"
}
```

- **Response (200):**

```json
{
  "accessToken": "eyJhbG...",
  "refreshToken": "abc123...",
  "expiresAt": "2026-04-01T13:00:00Z",
  "tokenType": "Bearer",
  "user": {
    "username": "admin",
    "role": "Admin",
    "email": "admin@example.com",
    "assignedWarehouseCode": "WH01",
    "assignedWarehouseCodes": ["WH01", "WH02"]
  },
  "passwordChangeRequired": false,
  "passwordChangeReason": null,
  "passwordExpiresAt": "2026-06-30T22:00:00Z",
  "passwordExpiresInDays": 90,
  "passwordExpiringSoon": false,
  "passwordRulesChangeFrom": null
}
```

The six `password*` members report where the account stands against the password policy
(`docs/password-policy.md`). They are on every reply that hands out tokens — this one, the
two-factor and passkey completions, the biometric sign-in and `/api/Auth/refresh` — so a session
kept open for weeks still learns that its renewal has come due.

| Member | Meaning |
|--------|---------|
| `passwordChangeRequired` | The account has to choose a new password before doing anything else. The sign-in still succeeds and the tokens are real: take the user to your change-password screen. |
| `passwordChangeReason` | `Expired` (older than three months), `Required` (set by somebody else, or flagged by an administrator) or `RulesChanged` (not known to meet the rules in force since 1 January 2027; sent only while `EnforceOnApiClients` is on). `null` when nothing is owed. |
| `passwordExpiresAt` | The renewal date, UTC: midnight in Harare at the end of the last good day. `null` for a service account, whose password does not age. |
| `passwordExpiresInDays` | Whole days until then, rounded up; `0` once overdue. |
| `passwordExpiringSoon` | Inside the reminder period (14 days by default). Show a reminder; do not hard-code the number. |
| `passwordRulesChangeFrom` | When the Web portal asks for a new password, UTC, because this one is not known to meet the rules. `null` when it does. Other clients can ignore it: act on `passwordChangeRequired`. |

While a change is owed the access token carries a `pwd_change` claim. With
`Security:PasswordPolicy:EnforceOnApiClients` on, the API answers every request made with such a
token with **403** `Password.ChangeRequired` — problem details whose sentence is in `detail`,
`title` and `message` alike — except the routes that change a password
(`/api/Password/*`, `/api/Auth/change-password`, `/api/vansales/auth/password`), `/api/Auth/me`,
`/api/UserManagement/me` and `/api/Auth/logout`. The setting is off by default.

- **Response (2FA required):**

```json
{
  "requiresTwoFactor": true,
  "twoFactorToken": "temp-token..."
}
```

No `accessToken` comes back with that answer. The challenge token is not a session and authorises
nothing except the second step below.

#### POST `/api/Auth/login/two-factor`

Finish a login that came back `requiresTwoFactor`.

- **Auth:** None (Anonymous). Rate limited under the `auth` policy, same as `login`.
- **Request Body:**

```json
{
  "twoFactorToken": "temp-token...",
  "code": "123456",
  "isBackupCode": false
}
```

- **Response (200):** the ordinary login response — access token, refresh token and user.

`code` is the six-digit TOTP from the authenticator app, or one of the backup codes issued by
`/api/TwoFactor/enable` when `isBackupCode` is `true`. A backup code is spent on use.

Every refusal is a **403** naming what went wrong:

| `code` | When |
|---|---|
| `Auth.TwoFactorChallengeExpired` | The challenge token is unknown: more than five minutes old, replaced by a newer sign-in for the same user, or lost when the API restarted (challenges live in process memory, so a deploy between the two steps clears them). Also when two-factor was turned off after the password step. Sign in with the password again |
| `Auth.TwoFactorCodeInvalid` | The six-digit code matches none of the previous, current or next 30-second steps |
| `Auth.TwoFactorCodeAlreadyUsed` | The code is right but was already spent on an earlier sign-in |
| `Auth.TwoFactorBackupCodeInvalid` | `isBackupCode` is `true` and the code is not an unused backup code |
| `Auth.TwoFactorNoBackupCodes` | `isBackupCode` is `true` and the account has no backup codes left |
| `Auth.TwoFactorLockedOut` | Too many wrong codes (`Security:MaxFailedLoginAttempts`). The `detail` says how many minutes are left. This is also the answer to the wrong code that triggers the lockout |
| `Auth.TwoFactorNotConfigured` | Two-factor is on but the stored secret cannot be read; an admin has to reset it |
| `Auth.InvalidCredentials` | The user was deactivated between the two steps |

A wrong code leaves the challenge open, so a client can ask again. Until 2026-10-31 all of these were
one `Auth.InvalidCredentials`, on the reasoning that separating them would confirm the password.
It would not: `login` only issues a challenge token once the password is right, so step two has
nothing left to reveal about it. Every refusal stays a 403 because the KefShop till treats any
401/403 here as "code not accepted" and keeps the challenge open.

Both outcomes are audited: success as a login naming the user, failure as `LoginFailed` against
`"Unknown"` — the challenge token is not resolved to a user before it has been proved, so a failed
attempt cannot name the account it was aimed at.

#### POST `/api/Auth/refresh`

Exchange a refresh token for a new access token.

- **Auth:** None (Anonymous)
- **Request Body:**

```json
{
  "refreshToken": "abc123..."
}
```

- **Response (200):** Same as login response.

#### POST `/api/Auth/logout`

Revoke the current refresh token.

- **Auth:** Bearer
- **Request Body:**

```json
{
  "refreshToken": "abc123..."
}
```

#### POST `/api/Auth/change-password`

Change the caller's own password. The same change as `POST /api/Password/change`, without the
confirmation field; it is the route the merchandiser app posts to.

- **Auth:** Bearer
- **Request Body:**

```json
{
  "currentPassword": "string",
  "newPassword": "string"
}
```

- **Response (400):** `Password.ChangeFailed`, with the reason in `detail` — the current password
  was wrong, or the new one breaks the password policy.

#### GET `/api/Auth/me`

Get the current authenticated user's info.

- **Auth:** Bearer
- **Response (200):** `UserInfo` object.

#### POST `/api/Auth/register`

Register a new user (Admin only).

- **Auth:** Bearer + Admin role
- **Request Body:**

```json
{
  "username": "string",
  "email": "string",
  "password": "string",
  "role": "string"
}
```

#### Passkeys

WebAuthn, in the usual two-step shape: ask for options, then send back what the authenticator
signed. Registration needs a session; login cannot have one.

| Method | Endpoint | Auth | Description |
|--------|----------|------|-------------|
| GET | `/api/Auth/passkeys` | Bearer | The caller's registered passkeys |
| POST | `/api/Auth/passkeys/register/options` | Bearer | Begin registering one |
| POST | `/api/Auth/passkeys/register/complete` | Bearer | Finish registering it |
| POST | `/api/Auth/passkeys/login/options` | **anonymous** | Begin a passkey login |
| POST | `/api/Auth/passkeys/login/complete` | **anonymous** | Finish it — answers the same token pair as `/login` |

#### Mobile biometrics

| Method | Endpoint | Auth | Description |
|--------|----------|------|-------------|
| POST | `/api/Auth/mobile/biometric-login` | **anonymous** | Exchange a stored biometric credential for tokens |
| POST | `/api/Auth/mobile/biometric-preference` | Bearer | Record that this device may use biometrics |

The pair splits the way passkeys do: recording the preference is something a signed-in user does,
logging in with it is by definition something they cannot.

---

### 2. Password Management

**Base route:** `/api/Password`

#### POST `/api/Password/reset/request`

Request a password reset email.

- **Auth:** None (Anonymous)
- **Request Body:**

```json
{
  "email": "user@example.com"
}
```

#### GET `/api/Password/reset/validate?token={token}`

Validate a password reset token.

- **Auth:** None (Anonymous)

#### POST `/api/Password/reset/complete`

Complete the password reset.

- **Auth:** None (Anonymous)
- **Request Body:**

```json
{
  "token": "string",
  "newPassword": "string",
  "confirmPassword": "string"
}
```

#### POST `/api/Password/change`

Change the current user's password.

- **Auth:** Bearer
- **Request Body:**

```json
{
  "currentPassword": "string",
  "newPassword": "string",
  "confirmPassword": "string"
}
```

A new password has to satisfy the password policy (`docs/password-policy.md`): at least 8
characters, not a common password, nothing of the account's name, username, email address or phone
number, and not one of the account's last five. This route and the reset link also ask for an
upper-case letter, a lower-case letter, a digit and a symbol, as they always have. A refusal is a
**400** with every broken rule in `detail`.

A successful change revokes all of the account's refresh tokens, so every device signs in again,
clears a pending `passwordChangeRequired`, and restarts the three months.

#### Credentials

| Method | Endpoint | Auth | Description |
|--------|----------|------|-------------|
| GET | `/api/Password/credentials` | Bearer | The caller's sign-in credentials, and where their password stands: `passwordChangedAt`, `passwordExpiresAt`, `passwordExpiresInDays`, `passwordExpiringSoon`, `passwordChangeRequired`, `passwordChangeReason` |
| PUT | `/api/Password/credentials` | Bearer | Update them |

---

### 3. Two-Factor Authentication

**Base route:** `/api/TwoFactor`

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/TwoFactor/status` | Get current 2FA status for the authenticated user |
| POST | `/api/TwoFactor/setup` | Initiate 2FA setup, returns secret key + QR code URI |
| POST | `/api/TwoFactor/enable` | Verify the first code, turn 2FA on, and issue the backup codes |
| POST | `/api/TwoFactor/verify` | Verify a TOTP or backup code for the signed-in user |
| POST | `/api/TwoFactor/backup-codes/regenerate` | Replace the backup codes with a fresh set |
| POST | `/api/TwoFactor/disable` | Disable 2FA |

**All endpoints require Bearer authentication**, and every one of them acts on the caller's own
account — none takes a user id, so 2FA cannot be set up or removed for somebody else here.

##### Turning it on is two calls

`setup` generates a secret, stores it against the user as **pending**, and returns it. It does not
turn 2FA on: `enable` does, after the first code proves the authenticator was actually enrolled.
Storing the secret without arming the account is what lets a setup be abandoned — closing the tab
after scanning leaves the account exactly as it was.

**Setup Response:**

```json
{
  "secretKey": "BASE32SECRET",
  "qrCodeUri": "otpauth://totp/ShopInventory:user?secret=...",
  "manualEntryKey": "XXXX XXXX XXXX XXXX",
  "backupCodes": []
}
```

`backupCodes` is **always empty here**. The codes are generated by `enable` and shown once, in its
response. Running `setup` again on an account mid-enrolment issues a new secret and clears any codes
already stored; on an account where 2FA is already on it is refused — disable first.

##### POST `/api/TwoFactor/enable`

**Body:** `{ "code": "123456" }` — the first TOTP from the app now holding the pending secret.

**Response (200):**

```json
{
  "message": "Two-factor authentication enabled successfully",
  "backupCodes": ["A1B2-C3D4", "…"]
}
```

Ten codes, each eight hex characters as `XXXX-XXXX`, stored hashed. **This is the only time they are
readable** — no endpoint reads them back, so an operator who loses them regenerates rather than
recovers. `400` if setup was never started, if 2FA is already on, or if the code does not verify.

##### POST `/api/TwoFactor/backup-codes/regenerate`

**Body:** `{ "code": "123456" }` — a current TOTP, not a backup code.

**Response (200):** the same shape as `enable`, carrying ten fresh codes.

Replaces the whole set: every previously issued code stops working, which is the point when a
printed list has gone astray. Requires 2FA to be **on** — an account still mid-setup has no codes to
replace and is refused. Proving possession of the authenticator is required precisely because
someone holding a stolen backup code must not be able to mint themselves ten more.

---

### 4. Users

**Base route:** `/api/User`  
**Auth:** Bearer + Admin role

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/User` | List all users (paginated, searchable) |
| GET | `/api/User/{id}` | Get user by ID |
| GET | `/api/User/roles` | The roles a user can be given |
| POST | `/api/User` | Create a user |
| PUT | `/api/User/{id}` | Update user details |
| DELETE | `/api/User/{id}` | Delete a user |
| POST | `/api/User/{id}/change-password` | Admin-initiated password change. Held to the password policy; signs the account out everywhere and leaves its holder owing a password of their own at the next sign-in |
| POST | `/api/User/{id}/require-password-change` | For a password that may be known to the wrong person: signs the account out everywhere and makes its holder choose a new one at the next sign-in. Sets no password |
| POST | `/api/User/{id}/unlock` | Unlock a locked-out account |
| POST | `/api/User/{id}/deactivate` | Deactivate an account without deleting it |
| POST | `/api/User/{id}/activate` | Reinstate one |

**GET list query parameters:** `page` (1), `pageSize` (20), `search`, `role`

Deactivating is not deleting: the account stays, its history stays, and it can be reinstated.
[User Management](#5-user-management) does the same job under fine-grained permissions rather than
the `AdminOnly` policy this controller sits behind — prefer it unless you specifically want the
admin-only surface.

**User DTO:**

```json
{
  "id": 1,
  "username": "jdoe",
  "email": "jdoe@example.com",
  "role": "Cashier",
  "firstName": "John",
  "lastName": "Doe",
  "isActive": true,
  "emailVerified": true,
  "failedLoginAttempts": 0,
  "lockoutEnd": null,
  "createdAt": "2026-01-01T00:00:00Z",
  "lastLoginAt": "2026-04-01T08:30:00Z",
  "assignedWarehouseCodes": ["WH01"]
}
```

---

### 5. User Management

**Base route:** `/api/UserManagement`  
**Auth:** Bearer + specific permissions per endpoint

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/UserManagement` | `users.view` | List users with full details |
| GET | `/api/UserManagement/{id}` | `users.view` | Get user with permissions |
| POST | `/api/UserManagement` | `users.create` **or** `users.create_merchandiser_accounts` | Create user with granular permissions |
| PUT | `/api/UserManagement/{id}` | `users.edit` | Update user + permissions |
| DELETE | `/api/UserManagement/{id}` | `users.delete` | Delete user |
| GET | `/api/UserManagement/{id}/permissions` | `users.view` | One user's permissions |
| PUT | `/api/UserManagement/{id}/permissions` | `users.manage_permissions` | Replace them |
| GET | `/api/UserManagement/permissions/available` | `users.view` | Every permission that can be granted |
| POST | `/api/UserManagement/{id}/unlock` | `users.edit` | Unlock a locked-out account |
| POST | `/api/UserManagement/{id}/reset-2fa` | `users.edit` | Clear a user's 2FA enrolment |
| GET | `/api/UserManagement/merchandisers` | `users.create_merchandiser_accounts` | The merchandiser accounts the caller manages |
| PUT | `/api/UserManagement/merchandisers/{id}/assigned-customers` | `users.create_merchandiser_accounts` | Set one merchandiser's customers |
| PUT | `/api/UserManagement/drivers/assigned-customers` | `users.edit` | Set the drivers' customers globally |
| GET | `/api/UserManagement/me` | authenticated | The caller |
| GET | `/api/UserManagement/me/permissions` | authenticated | The caller's own permissions |

**Query parameters:** `page` (1), `pageSize` (**10**, not 20), `search`, `role`, `isActive`

`POST /api/UserManagement` takes **either** `users.create` or
`users.create_merchandiser_accounts` — that is what lets a supervisor create merchandiser accounts
without holding general user-creation rights. The two `me` routes need no permission at all: a user
can always ask what they are allowed to do.

**Create User Request:**

```json
{
  "username": "string",
  "email": "string",
  "password": "string",
  "firstName": "string",
  "lastName": "string",
  "role": "Cashier",
  "permissions": ["invoices.view", "invoices.create", "payments.view"],
  "assignedWarehouseCodes": ["WH01", "WH02"],
  "sendWelcomeEmail": true
}
```

**User Detail Response:**

```json
{
  "id": 1,
  "username": "jdoe",
  "email": "jdoe@example.com",
  "firstName": "John",
  "lastName": "Doe",
  "role": "Cashier",
  "isActive": true,
  "emailVerified": true,
  "twoFactorEnabled": false,
  "isLockedOut": false,
  "lockoutEnd": null,
  "permissions": ["invoices.view", "invoices.create"],
  "assignedWarehouseCodes": ["WH01"],
  "createdAt": "2026-01-01T00:00:00Z",
  "updatedAt": "2026-03-15T10:00:00Z",
  "lastLoginAt": "2026-04-01T08:30:00Z"
}
```

---

### 6. User Activity

**Base route:** `/api/UserActivity`

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/UserActivity` | `audit.view` | The audit log itself, paged and filtered |
| GET | `/api/UserActivity/dashboard` | `audit.view` | System-wide activity dashboard |
| GET | `/api/UserActivity/user/{userId}` | `audit.view` | Specific user's activity summary |
| GET | `/api/UserActivity/me` | ApiAccess | Current user's own activity |
| GET | `/api/UserActivity/filter-options` | `audit.view` | The usernames and actions present in the log |
| POST | `/api/UserActivity/figures` | `audit.view` | A period of the log, counted. Writes nothing |
| POST | `/api/UserActivity/page` | `audit.view` | One page of the log merged with rows the caller holds itself. Writes nothing |
| GET | `/api/UserActivity/entity/{entityType}/{entityId}` | `audit.view` | Everything recorded against one record |

`me` is the only one of these that is not gated on `audit.view`: reading your own trail is not
reading the audit log.

##### GET `/api/UserActivity`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `page` | `1` | |
| `pageSize` | `50` | |
| `userId` | — | A user's GUID |
| `username` | — | |
| `action` | — | |
| `entityType` | — | |
| `startDate` / `endDate` | — | Filter on the entry timestamp |

##### GET `/api/UserActivity/filter-options`

Takes the same optional `startDate` / `endDate`, and answers with the values actually present in the
audit log over that window:

```json
{
  "users": ["admin", "kmoyo"],
  "actions": ["Login", "LoginFailed", "InvoiceCreated"]
}
```

Both lists are distinct and sorted, and they are read from the log rather than from the user table
or an enum — so they name who and what is really there, including accounts since deleted and actions
no longer raised. That is what makes them safe to render as a filter: every option returns rows.
Narrow the dates and the lists narrow with them.

##### POST `/api/UserActivity/figures` and `/api/UserActivity/page`

For a caller that keeps an audit log of its own, as the Web does, and has to show the two as one.
Both take `startDate`, `endDate`, `username`, `action` and `ignoreCase`, and both count an action
once when it was recorded again within five seconds. A row's `key` is what `AuditDuplicateRule`
makes of it, and the two projects have to make the same one.

`figures` also takes `callerKeys`, the keys of the caller's own rows in the period, each once. It
answers with `totalActions`, `failedActions`, the count and last time of every username and action,
and the actions per hour in UTC. The rows it holds under one of the caller's keys are in none of
those: they come back in `shared`, for the caller to count together with its own.

`page` also takes `skip`, `take` (at most 1000) and `callerRows`, the `id`, `timestamp` and `key` of
the caller's rows down to the end of the page. Each row of the answer is either a whole `activity`
from this log or the `callerRowId` of one the caller sent. `hasMore` says whether another page follows.

##### GET `/api/UserActivity/entity/{entityType}/{entityId}`

Every audit entry recorded against one record, for the history panel on that record's page.
`entityType` is the string the writer recorded — `"User"`, `"Invoice"` — and `entityId` is free text
rather than a GUID route constraint, because not every audited entity is keyed on one: a SAP
document is keyed on its DocEntry, and a shop on its code.

**Dashboard Response:**

```json
{
  "fromDate": "2026-03-01",
  "toDate": "2026-04-01",
  "totalUsers": 25,
  "activeUsers": 18,
  "totalLogins": 450,
  "failedLogins": 12,
  "totalActions": 3200,
  "activityByUser": [...],
  "activityByType": [...],
  "hourlyActivity": [...]
}
```

---

### 7. Products

**Base route:** `/api/Product`  
**Auth:** Bearer + ApiAccess

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Product` | Get all products from SAP |
| GET | `/api/Product/groups` | SAP's item groups, so a group code can be shown as a name |
| GET | `/api/Product/van-sale-catalogue` | Every van-sale item — see [Van Sales](#34-van-sales) |
| GET | `/api/Product/warehouse/{warehouseCode}` | Products in a specific warehouse with batch info |
| GET | `/api/Product/warehouse/{warehouseCode}/paged` | The same, paginated (`page`, `pageSize`, `businessPartnerCode`, `priceListNum`, `vanSaleOnly`, `cursor`, `after`) |
| GET | `/api/Product/warehouse/{warehouseCode}/item/{itemCode}/batches` | Batch information for one item in one warehouse |
| GET | `/api/Product/{itemCode}` | Get a single product |

Batches are per item **and** warehouse — there is no route that gives an item's batches across
every warehouse.

**Product DTO:**

```json
{
  "itemCode": "PRD001",
  "itemName": "Widget A",
  "barCode": "1234567890",
  "itemType": "itItems",
  "managesBatches": true,
  "quantityInStock": 150.0,
  "quantityAvailable": 120.0,
  "quantityCommitted": 30.0,
  "price": 25.99,
  "defaultWarehouse": "WH01",
  "uoM": "Each",
  "batches": [
    {
      "batchNumber": "B2026-001",
      "quantity": 80.0,
      "status": "Released",
      "expiryDate": "2027-06-01",
      "admissionDate": "2026-01-15"
    }
  ]
}
```

---

### 8. Stock

**Base route:** `/api/Stock`  
**Auth:** Bearer + ApiAccess

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Stock/warehouses` | Get all warehouses (cached 5 min) |
| GET | `/api/Stock/warehouse-codes` | Get just warehouse codes |
| GET | `/api/Stock/warehouse/{warehouseCode}` | Get all stock in a specific warehouse |
| GET | `/api/Stock/warehouse/{warehouseCode}/paged` | The same, paginated (`page`, `pageSize`) |
| GET | `/api/Stock/warehouse/{warehouseCode}/items` | Stock for named items only — `itemCodes` is a comma-separated list |
| GET | `/api/Stock/warehouse/{warehouseCode}/as-at` | What the warehouse held at a past moment (`at`, UTC), per item, rebuilt from the stock ledger: the morning snapshot plus every journalled movement after it. `recorded` is false where no finished snapshot covers the moment |
| GET | `/api/Stock/warehouse/{warehouseCode}/movements` | The stock ledger's movements between two moments (`fromUtc`, `toUtc`, at most 31 days, 2,000 rows), optionally for one `itemCode`; with an item, also each morning's opening figure inside the window |
| GET | `/api/Stock/warehouse/{warehouseCode}/movement-totals` | The same window (`fromUtc`, `toUtc`, at most 31 days) totalled per item: units sold net of returns, transferred in, transferred out, and the hourly SAP corrections' net |
| GET | `/api/Stock/warehouse/{warehouseCode}/sales` | Sales out of a warehouse (`fromDate`, `toDate`) |
| POST | `/api/Stock/warehouse/{warehouseCode}/sales` | The same query with `fromDate` and `toDate` in the body |

There is no batch route on this controller. Batch detail is
`GET /api/Product/warehouse/{warehouseCode}/item/{itemCode}/batches`.

**Warehouse DTO:**

```json
{
  "warehouseCode": "WH01",
  "warehouseName": "Main Warehouse",
  "location": "Harare",
  "street": "123 Industrial Rd",
  "city": "Harare",
  "country": "ZW",
  "isActive": true
}
```

**Stock Quantity DTO:**

```json
{
  "itemCode": "PRD001",
  "itemName": "Widget A",
  "barCode": "1234567890",
  "warehouseCode": "WH01",
  "inStock": 150.0,
  "committed": 30.0,
  "ordered": 50.0,
  "available": 120.0,
  "uoM": "Each",
  "packagingCode": "PKG001",
  "packagingMaterialStock": 500,
  "packagingLabelStock": 1200,
  "packagingLidStock": 800
}
```

---

### 9. Prices

**Base route:** `/api/Price`  
**Auth:** Bearer + ApiAccess

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Price/cached` | Get cached prices (as of the last catalogue sync from Settings → Data Sync) |
| GET | `/api/Price` | Get all prices directly from SAP |
| GET | `/api/Price/grouped` | Prices grouped by item |
| GET | `/api/Price/{itemCode}` | Prices for one item |
| GET | `/api/Price/currency/{currency}` | Prices in one currency |
| GET | `/api/Price/businesspartner/{cardCode}` | Customer-specific pricing |
| GET | `/api/Price/pricelists` | The price lists |
| GET | `/api/Price/pricelists/{priceListNum}/items` | Items on one price list |
| GET | `/api/Price/pricelists/{priceListNum}/items/{itemCode}` | One item's price on one list |
| POST | `/api/Price/sync` | Force a price sync from SAP (price lists, partner price lists and item prices; not special prices) |
| POST | `/api/Price/special-prices/sync` | Sync the special prices from SAP, on their own |
| POST | `/api/Price/pricelists/sync` | Sync the price lists |
| POST | `/api/Price/pricelists/{priceListNum}/sync` | Sync one price list |

Every route here takes `ApiAccess` and nothing more — the sync routes are **not** Admin-only, and a
full `/api/Price/sync` runs under a 30-minute timeout. Special prices are synced apart from it, by
`/api/Price/special-prices/sync` under a 15-minute timeout: there are far fewer of them, so they can
be refreshed without walking every price list. The two hold separate locks and can run side by side.

**Price DTO:**

```json
{
  "itemCode": "PRD001",
  "itemName": "Widget A",
  "price": 25.99,
  "currency": "USD",
  "priceListNum": 1,
  "priceListName": "Base Price List"
}
```

---

### 10. Invoices

**Base route:** `/api/Invoice`  
**Auth:** Bearer + **roles** as noted

This controller gates on `[Authorize(Roles = …)]`, not on `[RequirePermission]`. The
`invoices.view` / `invoices.edit` / `invoices.delete` permission constants exist, but nothing on
this controller reads them — granting one to a user changes nothing here.

| Method | Endpoint | Roles | Description |
|--------|----------|-------|-------------|
| POST | `/api/Invoice` | Admin, Cashier | Create a new invoice (posts to SAP) |
| POST | `/api/Invoice/validate` | Admin, Cashier | Validate an invoice before posting |
| GET | `/api/Invoice/paged` | Admin, Cashier, StockController, Manager | List invoices, paginated |
| GET | `/api/Invoice/{docEntry}` | Admin, Cashier, StockController, Manager | Get invoice by SAP DocEntry (`inDocumentCurrency`) |
| GET | `/api/Invoice/by-docnum/{docNum}` | Admin, Cashier, StockController, Manager, Driver, PodOperator, Operator, SalesRep, ApiUser | Get invoice by SAP DocNum |
| GET | `/api/Invoice/date-range` | Admin, Cashier, StockController, Manager | Get invoices by date range (`fromDate`, `toDate`, `page`, `pageSize`) |
| GET | `/api/Invoice/open` | Admin, Cashier, StockController, Manager, PodOperator | Open invoices (`cardCodes`, repeated; `inDocumentCurrency`) |
| GET | `/api/Invoice/customer/{cardCode}` | Admin, Cashier, StockController, Manager, Driver, PodOperator | A customer's invoices |
| GET | `/api/Invoice/{docEntry}/pdf` | Admin, Cashier, StockController, Manager | Download the invoice as a PDF |
| GET | `/api/Invoice/{itemCode}/batches/{warehouseCode}` | Admin, Cashier, StockController, Manager | Batches available to allocate against a line (`strategy`, default `FEFO`) |
| POST | `/api/Invoice/{docEntry}/fiscalize` | Admin, Cashier | Fiscalise a posted invoice |
| POST | `/api/Invoice/{docEntry}/cancel` | `invoices.void` | Cancel the invoice, reversing it in full with a credit note |

**`inDocumentCurrency`** (false) on `/open` and `/{docEntry}`: SAP states every invoice in US dollars, ZiG ones
included, and that is what these return. Pass `true` for a ZiG invoice's amounts in ZiG; `amountsCurrency` on
the invoice is then `ZiG`. When it is absent the amounts are in dollars, whatever `docCurrency` says.

**Query parameters for `/paged`:** `page` (1), `pageSize` (20; at most 200 unfiltered, 5,000
filtered), `docNum`, `cardCode`, `fromDate`, `toDate`, `vanSalesOnly`, `search`, `fiscalStatus`,
`includeSummary` (false), `refresh` (false), `fiscalisableOnly` (false)

SAP filters, counts and pages the list. `search` is an exact doc number or text anywhere in the
customer code or name. `includeSummary=true` adds `summary` — `count`, `total`, `vat` and `customers`
over every match, added up by SAP (`$apply`); totals mix currencies.

SAP holds no fiscal state, so `fiscalStatus` (`Fiscalised`, `Not Fiscalised`, `Unknown`) and
`fiscalisableOnly` read the matches from SAP — the newest 5,000, flagged by `scanLimitReached` — look
up their fiscal state, and keep that scan for two minutes so later pages do not read SAP again;
`refresh=true` reads it afresh. On that path `summary.fiscalisableCount` is set, and
`fiscalisableOnly=true` answers every match that could be fiscalised (posted, not reposted, not
fiscalised), unpaged.

There is **no update and no delete route**: an invoice is created by posting it to SAP, and
correcting one is a credit note.

**Cancelling an invoice**

`POST /api/Invoice/{docEntry}/cancel` withdraws a posted invoice in full. It does not delete or
void anything in SAP — the document has been fiscalised and ZIMRA has seen it — it raises the
credit note that reverses every line at its full quantity, with the reason written to each line's
`U_Reasons` field, and fiscalises that credit note in turn.

```json
{ "reason": "Cancellation", "comments": "Customer collected nothing", "clientRequestId": "..." }
```

`reason` must be one of the values from `GET /api/CreditNote/reasons`; anything else is refused
before the credit note is built, with the allowed values named in the message. `clientRequestId`
(or an `Idempotency-Key` header) makes a retry replay instead of posting a second credit note.

The response carries the credit note it raised and `notifiedWarehouses`. Cancelling also pushes an
`InvoiceCancelled` event over the [notifications hub](#realtime) to `warehouse:{CODE}` — the till that issued
the receipt — and raises the stored notification everyone who works invoices sees. Both give the invoice's
total in the currency they name: ZiG for a ZiG invoice, or `USD` when SAP gave no ZiG total. An empty
`notifiedWarehouses` means the invoice could not be traced to a till and nobody was pushed.

A partial credit is not a cancellation: use `POST /api/CreditNote/from-invoice/{invoiceId}`.

**Proof of delivery and attachments** — also on this controller:

| Method | Endpoint | Roles | Description |
|--------|----------|-------|-------------|
| POST | `/api/Invoice/{docEntry}/pod` | Admin, Cashier, PodOperator, Operator, Driver, SalesRep | Upload a POD against an invoice |
| POST | `/api/Invoice/{docEntry}/crate-pod` | Admin, Manager, Merchandiser, PodOperator, Operator, Driver | Upload a crate POD |
| POST | `/api/Invoice/pods/validate-bulk` | Admin, Cashier, PodOperator, Operator, Driver, SalesRep | Check a batch of invoices for existing PODs before uploading |
| GET | `/api/Invoice/pods` | Admin, Cashier, PodOperator, Operator, Driver, SalesRep, Manager | List PODs |
| GET | `/api/Invoice/pod-upload-status` | Admin, Cashier, PodOperator, Driver, SalesRep, Manager, ApiUser | Upload-status report |
| GET | `/api/Invoice/pod-dashboard` | Admin, Cashier, PodOperator, Driver, SalesRep, Manager | POD dashboard figures — every location's for a PodOperator or Manager, the caller's own uploads for anyone else |
| GET | `/api/Invoice/{docEntry}/attachments` | Admin, Cashier, PodOperator, Operator, Driver, SalesRep, Manager | An invoice's attachments |
| GET | `/api/Invoice/{docEntry}/attachments/{attachmentId}/download` | Admin, Cashier, PodOperator, Operator, Driver, SalesRep, Manager | Download one |

**Create Invoice Request:**

```json
{
  "cardCode": "C0001",
  "docDate": "2026-04-01",
  "docDueDate": "2026-04-30",
  "numAtCard": "PO-12345",
  "comments": "Standard order",
  "docCurrency": "USD",
  "salesPersonCode": 1,
  "u_Van_saleorder": "VSO-001",
  "lines": [
    {
      "itemCode": "PRD001",
      "quantity": 10,
      "unitPrice": 25.99,
      "warehouseCode": "WH01",
      "taxCode": "X1",
      "discountPercent": 0,
      "uoMCode": "Each",
      "uoMEntry": 1
    }
  ]
}
```

**Additional query parameters for creation:**
- `autoAllocateBatches` (bool, default: `true`) — auto-allocate batch numbers for batch-managed items
- `allocationStrategy` (`FEFO` | `FIFO`) — batch allocation strategy
- `warehouseCode` — required for batch-managed items

**Invoice Response:**

```json
{
  "docEntry": 12345,
  "docNum": 1001,
  "docDate": "2026-04-01",
  "docDueDate": "2026-04-30",
  "cardCode": "C0001",
  "cardName": "ABC Trading",
  "numAtCard": "PO-12345",
  "comments": "Standard order",
  "docStatus": "Open",
  "docTotal": 259.90,
  "paidToDate": 0,
  "vatSum": 40.28,
  "docCurrency": "USD",
  "customerVatNo": "VAT123456",
  "customerTinNumber": "TIN789",
  "lines": [
    {
      "lineNum": 0,
      "itemCode": "PRD001",
      "itemDescription": "Widget A",
      "quantity": 10,
      "unitPrice": 25.99,
      "lineTotal": 259.90,
      "warehouseCode": "WH01",
      "discountPercent": 0
    }
  ]
}
```

> **Note:** Invoice creation performs stock validation, batch allocation (FEFO/FIFO), stock locking, SAP posting, and optional fiscalisation in a single transaction.

---

### 11. Credit Notes

**Base route:** `/api/CreditNote`  
**Auth:** Bearer + permissions as noted

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/CreditNote` | `invoices.view` | List credit notes (paginated) |
| GET | `/api/CreditNote/reasons` | `invoices.view` | The reasons SAP allows on a credit note line |
| GET | `/api/CreditNote/{id}` | `invoices.view` | Get by ID |
| GET | `/api/CreditNote/number/{creditNoteNumber}` | `invoices.view` | Get by credit note number |
| GET | `/api/CreditNote/by-invoice/{invoiceId}` | `invoices.view` | Credit notes for an invoice |
| GET | `/api/CreditNote/customers` | `invoices.view` | A customer's credit notes over a period, lines included, from SAP — the customer portal's list |
| GET | `/api/CreditNote/{docEntry}/pdf` | `invoices.view` | Download a credit note as a PDF |
| POST | `/api/CreditNote` | `invoices.create` | Create credit note |
| POST | `/api/CreditNote/from-invoice/{invoiceId}` | `invoices.create` | Create one from an invoice |
| PATCH | `/api/CreditNote/{id}/status` | `invoices.edit` | Change its status |
| POST | `/api/CreditNote/{id}/approve` | `invoices.edit` | Approve it |
| POST | `/api/CreditNote/bulk-cancel` | `invoices.edit` | Cancel many at once |
| POST | `/api/CreditNote/duplicate-cancelled` | `invoices.create` | Re-raise cancelled credit notes |
| DELETE | `/api/CreditNote/{id}` | `invoices.delete` | Delete one |

**Query parameters:** `page` (1), `pageSize` (20), `status`, `cardCode`, `fromDate`, `toDate`,
`includeLines` (default **false**), `vanSalesOnly`, `creditNoteNumber`, `customer`, `fiscalStatus`,
`sortBy` (`Number`), `sortDescending` (true)

The list answers **headers only** unless `includeLines=true` is passed, so anything that aggregates
by item — and not just the ones that read `lines` directly — totals zero against the default.

Any of `creditNoteNumber`, `customer`, `fiscalStatus` or `sortBy` asks for the Credit Notes page's
view: the whole date range is read, filtered, sorted and then paged, and `totalCount` counts what the
filters left. `creditNoteNumber` and `customer` (code or name) match anywhere, ignoring case;
`fiscalStatus` is `Fiscalised`, `Not Fiscalised` or `Unknown`; `sortBy` is `Number`, `Date` or
`Total`, with the SAP document entry, descending, breaking ties.

**A customer's credit notes**

`GET /api/CreditNote/customers?cardCodes=C20417&cardCodes=C20418&fromDate=2026-10-01&toDate=2026-11-06`
— one or more accounts (a multi-account customer's main and sub accounts) and a period of at most
366 days, both dates required and inclusive. Read from SAP, not the projection the list above serves
from, because a customer opens a credit note for what the projection does not keep: the items, the
quantities and how much of it is used. Cancelled memos and the documents that cancelled them are left
out; the rest come newest first:

```json
{ "creditNotes": [ {
  "docEntry": 61377, "docNum": 30377, "docDate": "2026-10-22T00:00:00Z",
  "cardCode": "C20417", "cardName": "Greenfield Supermarket", "currency": "USD",
  "docTotal": 312.00, "vatTotal": 40.70, "appliedAmount": 150.00, "creditLeft": 162.00,
  "creditedInvoiceDocNum": 10431, "reason": "Wrong item delivered",
  "isFiscalised": true, "fiscalReceiptNumber": 47902,
  "fiscalVerificationCode": "AB12-CD34-EF56-7890", "fiscalVerificationUrl": "https://fdms.zimra.co.zw/…",
  "lines": [ { "itemCode": "MOZ-2000", "description": "Mozzarella 2 kg", "quantity": 12, "uoMCode": "EA",
               "unitPrice": 18.50, "lineTotal": 222.00, "reason": "Wrong item delivered" } ] } ] }
```

- Every amount is in the note's own `currency` — `DocTotalFc` and friends on a ZiG memo, never its USD
  value under a ZiG label. Line `unitPrice` and `lineTotal` are after the line discount, VAT included.
- `appliedAmount` is SAP's `PaidToDate` (what has been set against invoices or refunded); a closed memo
  is fully applied. `creditLeft` is the rest.
- `reason` is the lines' `U_Reasons`, SAP's own list. The header comments are staff notes and are not
  sent.
- `creditedInvoiceDocNum` is 0 when the memo was not raised against an invoice, or against one on
  another account. `fiscalReceiptNumber` is 0 with no receipt.
- A fiscal receipt is shown only when the fiscal log row is this account's — by card code, or by total
  on a row that recorded none. SAP reissued DocNums in September 2026, so a DocNum alone can name
  another customer's memo, and its QR is not printed or linked.

`GET /api/CreditNote/{docEntry}/pdf?cardCode=C20417` prints the memo on the invoice's A4 sheet, titled
**Credit Note**, with the invoice it credits, the reason, the customer's VAT and TIN, the items and the
fiscal block, and no deposit instructions. With `cardCode`, a memo on any other account — or a
cancelled one — answers **404 `CreditNote.NotFound`**, exactly as one that does not exist; without it
(staff) any memo prints. File name `CreditNote_{docNum}.pdf`.

**Credit Note Types:** `Return`, `PriceAdjustment`, `Discount`, `Damaged`, `Other`, `Cancellation`  
**Credit Note Statuses:** `Draft`, `Pending`, `Approved`, `Cancelled`, `Applied`

`Cancellation` is set by `POST /api/Invoice/{docEntry}/cancel` and marks a credit note that
withdrew an invoice in full rather than took stock back off a sale that stands.

**Reasons**

`/api/CreditNote/reasons` answers SAP's own list, read live from the running company database:

```json
{ "reasons": [ { "value": "Cancellation", "description": "Customer order not collected" } ] }
```

These are the valid values of `U_Reasons`, a **line-level** user field on `RIN1`. SAP rejects any
value it does not define, and the list is not the same in every company database — production
carries the `Re-Invoice …` and `Cancellation …` entries that the test database has never had — so
neither the picker nor the payload may hard-code it. `value` is what goes on the line;
`description` is what a person reads. The API caches the list for six hours.

**Create Credit Note Request:**

```json
{
  "cardCode": "C0001",
  "cardName": "ABC Trading",
  "type": "Return",
  "originalInvoiceId": 1,
  "originalInvoiceDocEntry": 12345,
  "reason": "Damaged goods returned",
  "comments": "",
  "currency": "USD",
  "restockItems": true,
  "restockWarehouseCode": "WH01",
  "lines": [
    {
      "itemCode": "PRD001",
      "itemDescription": "Widget A",
      "quantity": 2,
      "unitPrice": 25.99,
      "discountPercent": 0,
      "taxPercent": 15.5,
      "warehouseCode": "WH01",
      "returnReason": "Damaged in transit",
      "batchNumber": "B2026-001"
    }
  ]
}
```

---

### 12. Sales Orders

**Base route:** `/api/SalesOrder`  
**Auth:** Bearer + permissions as noted

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/SalesOrder` | `salesorders.view` | List sales orders |
| GET | `/api/SalesOrder/{id}` | `salesorders.view` | Get by ID |
| GET | `/api/SalesOrder/local/{id}` | `salesorders.view` | Get the **local** order by its local id |
| GET | `/api/SalesOrder/number/{orderNumber}` | `salesorders.view` | Get by order number |
| GET | `/api/SalesOrder/{id}/pdf` | `salesorders.view` | Download as a PDF |
| GET | `/api/SalesOrder/local/{id}/pdf` | `salesorders.view` | Download the local order as a PDF |
| POST | `/api/SalesOrder` | `salesorders.create` | Create sales order |
| PUT | `/api/SalesOrder/{id}` | `salesorders.edit` | Update sales order |
| PATCH | `/api/SalesOrder/{id}/status` | `salesorders.edit` | Change its status |
| POST | `/api/SalesOrder/{id}/approve` | `salesorders.approve` | Approve it |
| POST | `/api/SalesOrder/{id}/post-to-sap` | `salesorders.post_to_sap` | Post an approved order to SAP |
| POST | `/api/SalesOrder/{id}/convert-to-invoice` | `invoices.create` | Convert to an invoice |
| DELETE | `/api/SalesOrder/{id}` | `salesorders.delete` | Cancel it |
| POST | `/api/SalesOrder/backfill-web-order-tax` | Admin role | One-off tax repair (`dryRun` **true**, `maxPostedOrders` 200) |

**Query parameters:** `page` (1), `pageSize` (20, at most 10,000), `status`, `cardCode`, `fromDate`,
`toDate`, `source`, `search`, `vanSalesUsersOnly`, `openOnly` (false), `includeSummary` (false),
`keepOpenOrders` (false), `orderNumber`, `orderDate`, `deliveryDate`, `currency`, `total`, `sapDocNum`,
`sortBy` (`Ordered`), `sortDescending` (true)

`status` is the status the list shows: `Pending` includes an approved order not yet in SAP, and
`Approved` is posted orders only. `openOnly=true` returns only orders still waiting on someone (Draft,
Pending, OnHold, and an approved order not yet in SAP), from the local tables alone.
`includeSummary=true` adds `summary` — `total`, `draft`, `pending`, `approved`,
`oldestPendingCreatedAt`, `currencies` and `statuses`, all time for the `source` and
`vanSalesUsersOnly` given, whatever the other filters.

The rest serve Mobile Orders, which pages here rather than holding every order, and apply to the
local list (a `source` or `openOnly` request) only. `keepOpenOrders=true` with `fromDate` still
returns an open order dated earlier. `cardCode`, `orderNumber`, `total` and `sapDocNum` match
anywhere in the value, ignoring case (`total` ignores thousands separators); `currency` matches
exactly, ignoring case; `orderDate` and `deliveryDate` match the calendar day. `sortBy` is one of
`Ordered`, `Number`, `Customer`, `Delivery`, `Status`, `Total`, `SapDoc`; a missing delivery date
sorts as the earliest, and id descending breaks ties.

Approving, posting and deleting are three separate permissions, not one: `salesorders.approve`
decides, `salesorders.post_to_sap` commits, and neither implies the other. The backfill defaults to
`dryRun=true` — it reports what it would change unless you say otherwise.

**Sales Order Statuses:** `Draft`, `Pending`, `Approved`, `PartiallyInvoiced`, `Invoiced`, `Cancelled`

**Create Sales Order Request:**

```json
{
  "deliveryDate": "2026-04-15",
  "cardCode": "C0001",
  "cardName": "ABC Trading",
  "customerRefNo": "REF-001",
  "comments": "",
  "salesPersonCode": 1,
  "salesPersonName": "John Sales",
  "currency": "USD",
  "discountPercent": 5,
  "shipToAddress": "123 Delivery St",
  "billToAddress": "456 Billing Ave",
  "warehouseCode": "WH01",
  "lines": [
    {
      "itemCode": "PRD001",
      "itemDescription": "Widget A",
      "quantity": 50,
      "unitPrice": 25.99,
      "discountPercent": 0,
      "taxPercent": 15.5,
      "warehouseCode": "WH01",
      "uoMCode": "Each"
    }
  ]
}
```

**Credit limit check**

An order is refused when it would take the customer past the credit limit set on the SAP business
partner. The check runs twice: when the order is created, and again immediately before it is posted
to SAP — a mobile order is priced after capture, so the post is the first point its real value is
known.

Exposure is `OCRD.Balance + this order`, measured against `OCRD.CreditLine` — only what the customer
actually owes counts, so orders already raised but not yet invoiced do not refuse a new one. Where
the account names a consolidating parent (`OCRD.FatherCard`), the parent's limit is measured against
the whole group's combined exposure; an account's own limit still applies alongside it. Accounts
with no limit set are not restricted.

Open orders are left out because SAP will not raise an invoice for a customer that is over its limit
— an order allowed here cannot turn into debt past the limit later, so the two checks cover the
document flow between them. Setting `CreditLimit:IncludeOpenOrders` to `true` adds open orders back
into exposure (and into the refusal message), refusing the order at capture instead of at invoicing.
It is off by default.

Refusals come back as `400` with code `SalesOrder.CreditLimitExceeded` and a message naming the
account, the limit, the balance and the amount over — safe to show to the user as-is:

```json
{
  "status": 400,
  "code": "SalesOrder.CreditLimitExceeded",
  "errors": {
    "SalesOrder.CreditLimitExceeded": [
      "This order would take PinTail Trading (SAI034) over its credit limit. Credit limit USD 30,000.00, current balance USD 35,759.10, this order USD 1,200.00 — USD 6,959.10 over. Take a payment against the account or reduce the order before submitting it again."
    ]
  }
}
```

If SAP cannot be reached the order is allowed through and a warning is logged, so a SAP outage does
not stop order capture.

**Evening credit review**

A Quartz job (`credit-limit-review`) sweeps every customer once at 19:15 CAT — after the day's
invoicing and payments are in — and raises a notification naming the accounts and groups already
sitting over their limit, whose orders will be refused at capture the next day. The worst ten are
named in the notification; the full list goes to the log at Warning. It is silent when nothing is
over. The notification reaches Admin, Cashier and SalesRep users.

**Credit control endpoints**

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/credit-control/over-limit` | `customers.view` | Accounts and groups currently over their credit limit |
| GET | `/api/credit-control/headroom` | `customers.view` or `salesorders.approve` | How much credit room named customers have left |

Same finding as the evening review, on demand and in full. Served from a 10-minute cache; pass
`?refresh=true` to re-read SAP, which is what to do after taking a payment. Concurrent callers
share one sweep rather than each triggering their own.

`headroom` answers from that same sweep, so asking about the customers on a page of pending orders
costs no extra SAP reads. Pass `?cardCodes=SPA077&cardCodes=FOO030` or a comma-separated list, up to
100 per call. Each account reports the limit that actually governs it — for a consolidated account
that is the parent's, under `creditAccountCardCode`, because that is the limit the order will be
refused on and the account a payment has to be made against. `hasLimit: false` means no limit is set
on the account or its parent, which is not the same as no room left; `headroom` is negative when the
account is already over.

It exists because a refusal arrives too late to act on: on 2026-08-20 the same order was pushed at
SPA077 four times, each attempt spending 8 to 26 seconds re-pricing against live SAP before the
credit gate refused it, and the fourth — already cut from 1,050.48 to 794.82 — was still 8.75 over.
The account had 786.07 of room throughout.

```json
{
  "generatedAt": "2026-07-29T09:15:04Z",
  "fromCache": false,
  "customersRead": 1840,
  "limitsMeasured": 612,
  "breachCount": 2,
  "totalOver": 9959.10,
  "breaches": [
    {
      "cardCode": "SAI034",
      "cardName": "PinTail Trading (Pvt) Ltd T/A Sai Mart",
      "currency": "USD",
      "isGroup": false,
      "accountCount": 1,
      "creditLimit": 30000.00,
      "balance": 35759.10,
      "openOrders": 0.00,
      "exposure": 35759.10,
      "amountOver": 5759.10
    }
  ]
}
```

`isGroup: true` means the row is a consolidated group: `cardCode` is the parent and the figures
cover all `accountCount` accounts under it. A breached group is reported once, not once per member.
`generatedAt` is when the SAP sweep ran, not when the request was served — a cached answer can be
several minutes old, which is worth knowing before chasing an account.

Configurable under `CreditLimit` in `appsettings.json`: `Enabled`, `IncludeOpenOrders`,
`EveningReviewEnabled`, `ReviewTimeCAT`, `ReviewNotificationAccountLimit`, `ReviewCacheMinutes`.

---

### 13. Quotations

**Base route:** `/api/Quotation`  
**Auth:** Bearer + permissions as noted

The `quotations.*` family is separate from `invoices.*`, which these endpoints used to borrow. A
quotation is an offer that binds nobody, so raising one is not the trust that raising an invoice is:
Admin, Cashier and SalesRep hold view/create/edit by default, Manager holds view alone, and only Admin
holds delete.
A sales rep therefore quotes a customer and converts the quote to a sales order without ever gaining
the right to invoice.

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/Quotation` | `quotations.view` | List local quotations |
| GET | `/api/Quotation/sap` | `quotations.view` | List SAP quotations |
| GET | `/api/Quotation/sap/{docEntry}` | `quotations.view` | One SAP quotation |
| GET | `/api/Quotation/sap/{docEntry}/pdf` | `quotations.view` | A SAP quotation as a PDF |
| GET | `/api/Quotation/{id}` | `quotations.view` | Get by ID |
| GET | `/api/Quotation/number/{quotationNumber}` | `quotations.view` | Get by quotation number |
| GET | `/api/Quotation/{id}/pdf` | `quotations.view` | Download as a PDF |
| POST | `/api/Quotation` | `quotations.create` | Create quotation |
| PUT | `/api/Quotation/{id}` | `quotations.edit` | Update quotation |
| PATCH | `/api/Quotation/{id}/status` | `quotations.edit` | Change its status |
| POST | `/api/Quotation/{id}/approve` | `quotations.edit` | Approve it |
| POST | `/api/Quotation/{id}/apply-standard-vat` | `quotations.edit` | Re-apply the standard VAT rate to every line |
| PUT | `/api/Quotation/{id}/reprice` | `quotations.edit` | Reprice it against current prices |
| POST | `/api/Quotation/{id}/convert-to-sales-order` | `quotations.create` | Convert to a sales order |
| POST | `/api/Quotation/sap/{docEntry}/convert-to-sales-order` | `quotations.create` | Convert the quotation posted to SAP as this DocEntry |
| DELETE | `/api/Quotation/{id}` | `quotations.delete` | Delete it |

**Query parameters:** `page` (1), `pageSize` (20), `cardCode`, `fromDate`, `toDate`; the local list
also takes `status`

The `sap/*` routes read SAP directly and are keyed by `docEntry`; everything else is the local
quotation, keyed by its own id. A `{docEntry}` and an `{id}` are not interchangeable.

**Quotation Statuses:** `Draft`, `Pending`, `Approved`, `Converted`, `Expired`, `Cancelled`

**Create Quotation Request:**

```json
{
  "validUntil": "2026-05-01",
  "cardCode": "C0001",
  "cardName": "ABC Trading",
  "customerRefNo": "RFQ-001",
  "contactPerson": "Jane Buyer",
  "comments": "",
  "termsAndConditions": "Payment within 30 days",
  "salesPersonCode": 1,
  "currency": "USD",
  "discountPercent": 0,
  "warehouseCode": "WH01",
  "lines": [
    {
      "itemCode": "PRD001",
      "itemDescription": "Widget A",
      "quantity": 100,
      "unitPrice": 24.99,
      "discountPercent": 5,
      "taxPercent": 15.5,
      "warehouseCode": "WH01"
    }
  ]
}
```

---

### 14. Purchase Orders

**Base route:** `/api/PurchaseOrder`  
**Auth:** Bearer + purchasing permissions

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/PurchaseOrder` | `purchasing.view` | List local purchase orders |
| GET | `/api/PurchaseOrder/sap` | `purchasing.view` | List SAP purchase orders |
| GET | `/api/PurchaseOrder/sap/{docEntry}` | `purchasing.view` | One SAP purchase order |
| GET | `/api/PurchaseOrder/{id}` | `purchasing.view` | Get by ID |
| GET | `/api/PurchaseOrder/number/{orderNumber}` | `purchasing.view` | Get by order number |
| POST | `/api/PurchaseOrder` | `purchasing.create` | Create purchase order |
| PUT | `/api/PurchaseOrder/{id}` | `purchasing.edit` | Update purchase order |
| PATCH | `/api/PurchaseOrder/{id}/status` | `purchasing.edit` | Change its status |
| POST | `/api/PurchaseOrder/{id}/approve` | `purchasing.approve` | Approve it |
| POST | `/api/PurchaseOrder/{id}/receive` | `purchasing.receive` | Receive goods |
| DELETE | `/api/PurchaseOrder/{id}` | `purchasing.delete` | Delete it |
| POST | `/api/PurchaseOrder/documents/upload` | `purchasing.upload_documents` | Attach a document (multipart; `poReferenceNumber`, `description`) |
| GET | `/api/PurchaseOrder/documents` | `purchasing.view` or `salesorders.view` | Attached documents (`poReferenceNumber`) |

**Query parameters:** `page` (1), `pageSize` (20), `cardCode`, `fromDate`, `toDate`, `status`,
`includeSummary` (false)

Both lists are paged where they are read: the local one by the database, the SAP one by SAP
(`$filter`, `$count`, `$top`/`$skip`, newest DocEntry first). A SAP order reads as `Approved` (open),
`Received` (closed) or `Cancelled`, so a SAP `status` of anything else answers no orders without
asking SAP. `includeSummary=true` adds `summary` — `total`, `draft`, `pending`, `approved` (approved
plus partially received) and `received` — over every order the filters match; on the SAP list it costs
up to two more SAP counts.

Documents are keyed by the **PO reference number**, not by the order's id, so one can be uploaded
before the order exists here. The other four purchasing documents are in
[Purchasing Documents](#48-purchasing-documents).

**Purchase Order Statuses:** `Draft`, `Pending`, `Approved`, `PartiallyReceived`, `Received`, `Cancelled`, `OnHold`

**Receive Goods Request:**

```json
{
  "comments": "Received at dock 3",
  "warehouseCode": "WH01",
  "lines": [
    {
      "lineNum": 0,
      "itemCode": "PRD001",
      "quantityReceived": 45,
      "warehouseCode": "WH01",
      "batchNumber": "B2026-005"
    }
  ]
}
```

---

### 15. Incoming Payments

**Base route:** `/api/IncomingPayment`  
**Auth:** Bearer + ApiAccess

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/IncomingPayment` | Create incoming payment (posts to SAP) |
| GET | `/api/IncomingPayment` | List incoming payments |
| GET | `/api/IncomingPayment/{docEntry}` | Get by SAP DocEntry |
| GET | `/api/IncomingPayment/docnum/{docNum}` | Get by document number |
| GET | `/api/IncomingPayment/customer/{cardCode}` | Customer's payments (paginated) |
| GET | `/api/IncomingPayment/daterange` | Payments between two dates (`fromDate`, `toDate`, both required) |
| GET | `/api/IncomingPayment/today` | Today's payments |
| GET | `/api/IncomingPayment/queue/{externalReference}` | Queue status for a deferred payment |
| POST | `/api/IncomingPayment/{docEntry}/attachment` | Upload an attachment against a payment |

There is no route that lists the payments against a given invoice — reach them through the
customer's payments and match on the invoice yourself.

A payment that is not in US dollars also carries `docTotalInDocumentCurrency`, its total in `docCurrency`.

**Incoming Payment DTO:**

```json
{
  "docEntry": 5001,
  "docNum": 2001,
  "docDate": "2026-04-01",
  "docDueDate": "2026-04-01",
  "cardCode": "C0001",
  "cardName": "ABC Trading",
  "docCurrency": "USD",
  "cashSum": 0,
  "checkSum": 0,
  "transferSum": 259.90,
  "creditSum": 0,
  "docTotal": 259.90,
  "remarks": "Bank transfer payment",
  "transferReference": "TRF-2026-001",
  "transferDate": "2026-04-01",
  "transferAccount": "_SYS00000000089",
  "paymentInvoices": [
    {
      "lineNum": 0,
      "docEntry": 12345,
      "sumApplied": 259.90,
      "invoiceType": "it_Invoice"
    }
  ]
}
```

**Daily incoming payments and their G/L accounts**

**Base route:** `/api/daily-incoming-payments`
**Auth:** Bearer + Admin, Manager or Cashier role to read; Admin to change a mapping

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/daily-incoming-payments?from=2026-09-14&to=2026-09-20&cardCode=CIS006&status=Posted` | The daily payments for a range of trading days, newest first. `cardCode` and `status` are optional. A payment that posted and was then cancelled in SAP has the status `Cancelled` and a `cancelledSeenAtUtc` |
| GET | `/api/daily-incoming-payments/{id}` | One payment with the invoices it settles and the till, van or consolidated sale behind each |
| GET | `/api/daily-incoming-payments/gl-mappings` | Every partner's cash and electronic G/L accounts, run (`Shops` 17:00 / `Vans` 20:00) and email recipients |
| PUT | `/api/daily-incoming-payments/gl-mappings/{cardCode}` | Create or replace a partner's mapping: `{ "cashAccount": "700300", "electronicAccount": "701100", "run": "Shops", "notifyEmails": "a@x.com, b@x.com", "isActive": true }`. Both accounts are checked in SAP first |
| PUT | `/api/daily-incoming-payments/gl-mappings/{cardCode}/active` | Switch one partner's daily payment on or off: `{ "isActive": true }`. No SAP call; 404 if the partner has no mapping |

Each partner is switched on or off on its own by its mapping's `isActive`; there is no switch for every
partner at once. The `daily-incoming-payment` job reads the mappings on every run, so a change needs no
restart. A partner that is off, or has no mapping, is not paid: its invoices post to SAP and stay open.
Switching one on pays its open invoices up to `DailyPaymentLookbackDays` (7) old. A payment claimed before
its partner was switched off is held (`Pending`, "Daily payments for … are switched off") rather than
posted, and released the next day if the partner stays off.
A partner gets one SAP payment a day **for each method of payment** its invoices were paid in, named by the
payment's `method`: `Cash`, `Swipe`, `Ecocash` or `Innbucks`. It is empty on a payment made before the methods
were split, which carries them all. A sale paid two ways is on two payments, each applying what its own method
paid, and its `paymentStatus` is `PartlyPosted` until both are in SAP. The payments post, fail and are handed to
the next day separately.
Cash posts to the cash account; Ecocash, Innbucks and swipe each post to the electronic account as transfer
money. A payment's `reference`, `DAYPAY-yyyyMMdd-CARDCODE-METHOD`, starts its SAP `Remarks` and is its
`JournalRemarks`; its `CounterReference` is the day's, `DAYPAY-yyyyMMdd-CARDCODE`, so one look-up finds them
all. The mapping's recipients get one email for the payments that posted together, with the totals and the
invoice list.

The `daily-payment-cancelled-check` job asks SAP every `DesktopSalePosting:CancelledPaymentCheckMinutes` (30;
0 turns it off) whether any daily payment of the last `CancelledPaymentCheckDays` (60) has been cancelled
there. Each one found is announced once, on the bell to admins and cashiers and by email to
`CancelledPaymentAlertRecipients`, or `SystemHealthAlert:AlertRecipients` when that is empty. The payment keeps
its claim on its invoices and is never sent again: finance enters it in SAP.

---

### 16. Payment Gateways

**Base route:** `/api/Payment`  
**Auth:** Bearer + ApiAccess

| Method | Endpoint | Auth | Description |
|--------|----------|------|-------------|
| GET | `/api/Payment/providers` | **anonymous** | Get available payment providers |
| POST | `/api/Payment/initiate` | `ApiAccess` | Initiate a payment transaction |
| GET | `/api/Payment/{id}/status` | `ApiAccess` | Check payment status |
| GET | `/api/Payment/transactions` | `ApiAccess` | Transaction history (`provider`, `status`, `page` 1, `pageSize` 50) |
| POST | `/api/Payment/{id}/cancel` | `ApiAccess` | Cancel a payment |
| POST | `/api/Payment/{id}/refund` | **AdminOnly** | Refund one (`amount`; a partial refund when given) |
| POST | `/api/Payment/callback/paynow` | **anonymous** | PayNow's callback |
| POST | `/api/Payment/callback/innbucks` | **anonymous** | Innbucks' callback |
| POST | `/api/Payment/callback/ecocash` | **anonymous** | Ecocash's callback |

The three callbacks are anonymous because the gateway is not a user; they are the routes to point a
provider's webhook configuration at. `/refund` is the one route on this controller behind
`AdminOnly`.

**Supported Providers:** `PayNow`, `Innbucks`, `Ecocash`

**Initiate Payment Request:**

```json
{
  "provider": "Ecocash",
  "amount": 259.90,
  "currency": "USD",
  "phoneNumber": "+263771234567",
  "email": "customer@example.com",
  "invoiceId": "INV-1001",
  "customerCode": "C0001",
  "reference": "Payment for INV-1001",
  "returnUrl": "https://app.example.com/payment/complete",
  "callbackUrl": "https://api.example.com/api/Payment/callback"
}
```

**Initiate Payment Response:**

```json
{
  "transactionId": "txn-uuid-here",
  "externalTransactionId": "ECO-12345",
  "status": "Pending",
  "provider": "Ecocash",
  "paymentUrl": null,
  "qrCode": null,
  "ussdCode": "*151*2*1*amount#",
  "instructions": "Approve the payment on your phone",
  "expiresAt": "2026-04-01T12:30:00Z"
}
```

**Payment Statuses:** `Pending`, `Processing`, `Success`, `Failed`, `Cancelled`, `Refunded`, `Expired`

---

### 17. Inventory Transfers

**Base route:** `/api/InventoryTransfer`  
**Auth:** Bearer + ApiAccess

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/InventoryTransfer` | Submit an inventory transfer for approval (`stock.transfer` or `inventory.transfer`) |
| GET | `/api/InventoryTransfer/detail/{docEntry}` | Get one transfer's details |
| GET | `/api/InventoryTransfer/{warehouseCode}` | Transfers for a warehouse — the bare `{}` segment is a **warehouse code, not a DocEntry**. The last 90 days unless `fromDate` / `toDate` say otherwise |
| GET | `/api/InventoryTransfer/{warehouseCode}/paged` | The same, paginated |
| GET | `/api/InventoryTransfer/{warehouseCode}/date/{date}` | A warehouse's transfers on one date |
| GET | `/api/InventoryTransfer/{warehouseCode}/daterange` | A warehouse's transfers between two dates |
| GET | `/api/InventoryTransfer/pending` | Transfers held for approval (`status`, `warehouseCode`, `mineOnly`, `page`, `pageSize`, `fromDate`, `toDate`) |
| GET | `/api/InventoryTransfer/pending/{id}` | One held transfer, posting status included |
| POST | `/api/InventoryTransfer/pending/{id}/decision` | Approve or reject a held transfer |
| POST | `/api/InventoryTransfer/pending/{id}/post` | Retry the SAP post for an approved transfer |
| POST | `/api/InventoryTransfer/pending/{id}/cancel` | Cancel a held transfer |
| GET | `/api/InventoryTransfer/pending/{id}/stock-check` | Measure a held transfer's lines against the depot's stock now |
| POST | `/api/InventoryTransfer/pending/{id}/post-in-stock` | Post only the lines in stock, leaving the short ones out |
| PUT | `/api/InventoryTransfer/pending/{id}/lines` | Change, take out or add lines of a transfer awaiting approval, or approved and not yet posted |
| POST | `/api/InventoryTransfer/pending/{id}/withdraw` | Withdraw an approved transfer that failed to post |
| POST | `/api/InventoryTransfer/pending/{id}/record-sap-document` | Record a transfer found in SAP after a timed-out post |
| POST | `/api/InventoryTransfer/request` | Raise a transfer request — ask a warehouse for stock |
| GET | `/api/InventoryTransfer/requests` | List transfer requests, newest first (`page`, `pageSize`, `status`; `fromWarehouse` and `toWarehouse` keep requests whose header names that warehouse at that end) |
| PATCH | `/api/InventoryTransfer/request/{docEntry}` | Change an open request's lines, warehouses, due date and comments. Admin, StockController, WashBay, DepotController, ShopStock, Manager |
| POST | `/api/InventoryTransfer/request/{docEntry}/convert` | Authorize a request and generate the SAP transfer. Admin, StockController, WashBay, DepotController, ShopStock |
| GET | `/api/InventoryTransfer/request/{docEntry}/stock` | The source warehouse's live stock of each item on a request, and which lines it cannot fill (`fromWarehouse`, `item`). Admin, StockController, WashBay, DepotController, ShopStock, Manager |
| POST | `/api/InventoryTransfer/request/{docEntry}/close` | Close a request in SAP without converting it. Admin, StockController, WashBay, DepotController, ShopStock |
| GET | `/api/InventoryTransfer/requests/{warehouseCode}` | A warehouse's transfer requests: those raised in the last 90 days (or since `fromDate`), and every one still open |
| GET | `/api/InventoryTransfer/request/{docEntry}` | One transfer request |
| GET | `/api/InventoryTransfer/request-edits` | List changes held for approval (`status`, `requestDocEntry`, `page`, `pageSize`) |
| GET | `/api/InventoryTransfer/request-edits/{id}` | One held change |
| POST | `/api/InventoryTransfer/request-edits/{id}/decision` | Approve or reject a held change |
| POST | `/api/InventoryTransfer/request-edits/{id}/cancel` | Withdraw a change the caller proposed, while it waits for approval (`canCurrentUserWithdraw`). 409 `InventoryTransfer.PendingEditBusy` while an approval is being recorded or written to SAP |

##### POST `/api/InventoryTransfer/request`

Raise a request for stock. This is the asking end of the flow the rest of the `/request/*` routes
serve: it creates the SAP transfer request, and nothing moves until somebody with the authority
converts it.

**Body:** `CreateTransferRequestDto`.

```json
{
  "toWarehouse": "CORMACH2",
  "fromWarehouse": "KEFSHOP",
  "docDate": "2026-09-04",
  "dueDate": "2026-09-08",
  "comments": "Weekend cover",
  "lines": [
    { "itemCode": "CHE011", "quantity": 24, "uoMCode": "Each" }
  ]
}
```

`toWarehouse` and at least one line are required, and every line needs `itemCode` and `quantity`.
Everything else is optional: `docDate` defaults to today, and `fromWarehouse` is a default that each
line may override with its own `fromWarehouseCode` / `toWarehouseCode` — one request can therefore
draw from several warehouses, which is what makes a single request for a week's shortfall possible
rather than one request per source.

The requester is taken from the caller's token, not from the body. `requesterEmail`,
`requesterName`, `requesterBranch` and `requesterDepartment` are carried onto the SAP document as
descriptive fields; they do not decide who the request belongs to and cannot be used to raise one as
somebody else.

**Response:** `201 Created`, `Location` naming `GET /api/InventoryTransfer/request/{docEntry}`, body
`{ "message": "...", "transferRequest": { … } }`.

**Listing transfer requests:** `status` filters on the SAP document status — `open`, `closed`, or
`all` (the default; the SAP literals `bost_Open` and `bost_Close` are accepted too). Any other value
returns 400. SAP holds around eleven thousand requests, most of them closed, so pass `status=open`
when listing requests to be actioned, and page rather than walking the whole set — a page of 100
takes roughly 5–10 seconds because every row is enriched with its approval state.

Enrichment reports approval state; it never opens it. `approvalStatus` and `approvalStages` are
populated only for requests raised through this API, which open an approval request as they are
created. A request raised directly in SAP has none, so it comes back with `approvalStatus: null` and
an empty `approvalStages`, and `documentStatus` is the only status it carries.

`POST /api/InventoryTransfer/request/{docEntry}/convert` never posts past the request's approval,
whoever calls it and wherever the request was raised. Admin, StockController and WashBay may convert
from any source warehouse; a DepotController or ShopStock only from one in their
`assignedWarehouseCodes` (otherwise 403). Then:

- **Approved already:** the SAP transfer is generated in this call. The person who raised the
  request may do this; the approval was someone else's.
- **Pending, and the caller is an authorizer on a pending stage:** their approval is recorded for
  that stage, and the transfer is generated in the same call when it was the last one. The person
  who raised the request is refused with 403 `InventoryTransfer.SelfApprovalNotAllowed`.
- **Pending, and the caller holds no pending stage:** nothing posts. The call answers 200 with
  `transfer: null` and a message naming the stages it is awaiting.
- **Not approved:** 409 `InventoryTransfer.ApprovalAlreadyDecided`.

A request raised directly in SAP has no approval until it is first converted; that opens one,
routed by whoever raised it (the audit log, or the requester email in its comments), never by the
person converting. Every submission and conversion is recorded in the audit log.

A request converts once. The transfer it becomes carries `ITR-{docEntry}` in SAP's `U_OrderNumber`,
and every conversion looks for that first. When SAP already holds it (an earlier conversion posted
and then failed to close the request, or its reply was lost) the request is closed and the call
answers with that transfer, posting nothing; the message says so. Only one conversion of a request
runs at a time, whoever asks: a second answers 409 `InventoryTransfer.ConversionInProgress`. If SAP
cannot be searched, nothing is posted and the call answers `InventoryTransfer.SapConnectionError`.
Transfers converted before the marker existed, or in the SAP client, carry none and are not found.

**SAP's own approval.** When the request's route is one an active SAP approval template on inventory
transfers covers — and neither end, nor any line's warehouse, is a depot (KEFGRC, CORMACH, KEFBYC and
their shops) or a van — a conversion whose approval here is complete does not post. It saves the
transfer to SAP as a draft carrying `ITR-{docEntry}`, and the call answers 200 with `transfer: null`
and these fields (null or empty when SAP's approval does not apply):

| Field | Meaning |
|---|---|
| `sapApproval` | `Saved` (sent to SAP just now), `AwaitingSapClient` (the draft waits to be added in the B1 client, which is what starts SAP's approval), `Pending` (SAP's approver has it), `Added` (SAP approved it and this call added it; `transfer` is set) |
| `sapDraftDocEntry`, `sapDraftDocNum` | The SAP draft |
| `sapApprovalTemplates` | The SAP templates covering the route |

Converting again finds the draft by its marker and never saves a second one. Once SAP has approved it,
the call adds it through the SAP-held transfers add (§50a), which closes the request. A draft SAP's
approver rejected answers 409 `InventoryTransfer.SapApprovalRejected`. If SAP's templates cannot be
read (and none were read in the last 12 hours), nothing is posted: `InventoryTransfer.SapConnectionError`.
See `docs/sap-transfer-approvals.md`. The request reads (`GET .../requests`, `.../requests/{warehouseCode}`,
`.../request/{docEntry}`) carry `sapApprovalTemplates` and `sapApprovalKnown` on each open request.

`POST /api/InventoryTransfer/request/{docEntry}/close` turns a request down, and closes the SAP
document either way. For a request raised directly in SAP that is the whole of it — there is no
approval to decide, so nothing is routed and no stage can refuse the caller. For a request raised
through this API the rejection is recorded against its approval process first, and the document is
closed once that rejection is final; a stage still waiting on further refusals leaves it open. Both
paths enforce the same source-warehouse scope as `convert`. If SAP will not close the document the
call answers 400 `InventoryTransfer.TransferRequestCloseFailed` rather than reporting a request
closed that is still open — repeating the call records the same decision again and retries the
close.

**Create Transfer Request:**

```json
{
  "fromWarehouse": "WH01",
  "toWarehouse": "WH02",
  "docDate": "2026-04-01",
  "dueDate": "2026-04-05",
  "comments": "Restocking branch warehouse",
  "lines": [
    {
      "itemCode": "PRD001",
      "quantity": 20,
      "fromWarehouseCode": "WH01",
      "toWarehouseCode": "WH02"
    }
  ]
}
```

#### Approval gate on direct transfers

`POST /api/InventoryTransfer` validates quantities, warehouse codes and stock, then holds the
transfer locally and opens the configured approval process. A DepotController's transfer always
routes to Stock Officer approval, including transfers between warehouses assigned to that depot
controller. No interactive inventory transfer posts directly to SAP from this endpoint.

A held transfer returns `202 Accepted`:

```json
{
  "message": "Inventory transfer submitted for approval. It will post to SAP once all approval stages are complete.",
  "requiresApproval": true,
  "transfer": null,
  "statusUrl": "https://…/api/InventoryTransfer/pending/3f2a…",
  "pendingTransfer": {
    "id": "3f2a…",
    "status": "AwaitingApproval",
    "fromWarehouse": "WH01",
    "toWarehouse": "WH02",
    "approvalStatus": "Pending",
    "approvalStages": [{ "stageName": "Stock Officer Approval", "status": "Pending" }]
  }
}
```

The transfer posts to SAP on the **final** approval, and only then does `transfer` carry a
`docEntry` / `docNum`. Stock is re-validated immediately before posting, because it can move while
the transfer waits. Send `Idempotency-Key` (or `clientRequestId`) to make resubmission safe — a
repeat returns the existing held transfer rather than opening a second approval.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/InventoryTransfer/pending` | List held transfers. `status` (default `AwaitingApproval`, or `all`), `warehouseCode`, `mineOnly`, `page`, `pageSize` |
| GET | `/api/InventoryTransfer/pending/{id}` | Held transfer with lines and per-stage approval progress |
| POST | `/api/InventoryTransfer/pending/{id}/decision` | Approve or reject. Admin, StockController, WashBay, DepotController, ShopStock, Manager. The person who raised the transfer, or who sent it back by raising its lines, cannot approve it (403 `InventoryTransfer.SelfApprovalNotAllowed`); they may reject it. Send the held transfer's `linesVersion` to have the decision refused (409 `InventoryTransfer.LinesChangedSinceOpened`) if its lines have changed since you read them |
| POST | `/api/InventoryTransfer/pending/{id}/post` | Retry the SAP post after a `PostFailed`. Any attempt after the first looks the transfer up in SAP by its draft number (`U_OrderNumber`) and records the document it finds instead of posting again. A failed lookup posts nothing. A timeout recorded before posts carried the draft number is refused with 409 `InventoryTransfer.PostOutcomeUnsearchable`: record its number or withdraw it. For a **factory** transfer (`transferType: "Factory"`) it is the next step through SAP's approval, also allowed at `HeldInSap`: it sends the transfer to SAP as a draft (or posts it where no SAP template covers the route), reports where the draft stands, and adds it once SAP has approved it. `status` in the answer says where it now is; `transfer` is set once it is in SAP |
| POST | `/api/InventoryTransfer/pending/{id}/cancel` | Withdraw. Submitter or Admin only, while `AwaitingApproval` |
| GET | `/api/InventoryTransfer/pending/{id}/stock-check` | Each line against the source warehouse now: `InStock`, `Short` (with the available figure) or `Unread` |
| POST | `/api/InventoryTransfer/pending/{id}/post-in-stock` | Post the lines the depot can fill from an `Approved`/`PostFailed` transfer; short lines are left out and kept in `DroppedLinesJson`. Refused after a timed-out post until SAP is checked |
| PUT | `/api/InventoryTransfer/pending/{id}/lines` | `{ "lines": [{ "lineNum", "quantity" }], "addedLines": [{ "itemCode", "quantity", "uoMCode"? }], "reason"?, "linesVersion"? }`. Change an `AwaitingApproval`, `Approved` or `PostFailed` transfer before it posts: a quantity may go up or down, `0` takes a line out, at least one line stays, and items not already on a kept line can be added. Lowering or taking out lines keeps the approval and leaves it `Approved` for **post**. Raising a line, or adding an item beyond what the transfer was approved with, clears every decision and sends it back to `AwaitingApproval`; the approvers are notified again, and the editor cannot approve it. Every change is audited with the reason. A raised line loses its batch selection, which the post picks again; a serial-numbered line can only be taken out. Clears the failure. Refused after a timed-out post until SAP is checked, and while a post is running. See [Changing a transfer that is waiting for approval](#changing-a-transfer-that-is-waiting-for-approval) |
| POST | `/api/InventoryTransfer/pending/{id}/withdraw` | `{ "reason" }`. Close a `PostFailed` transfer instead of retrying it; the approval time is kept |
| POST | `/api/InventoryTransfer/pending/{id}/record-sap-document` | `{ "sapDocNum" }`. Close a transfer against the document SAP created when its post timed out; the number is checked against SAP first |

**Decision body:**

```json
{ "decision": "Approved", "stageId": null, "remarks": "Confirmed against stock count", "linesVersion": "9F2C41D07A3BE655" }
```

`decision` is `Approved` or `NotApproved`. Omit `stageId` to let the API pick the caller's pending
stage. `POST /api/approval-process/transfers/{id}/decision` is an equivalent route.

##### Changing a transfer that is waiting for approval

`PUT /api/InventoryTransfer/pending/{id}/lines` works on an `AwaitingApproval` transfer as well as an
approved one.

- **Who.** The person who raised it, whatever warehouse it draws on, and anyone who runs its source
  warehouse. Only the person who raised it or an administrator may ask for more: raise a quantity, add an
  item, or take out the last line of one of its warehouses. Anyone else gets 403
  `InventoryTransfer.LineIncreaseNotAllowed`, and may still lower a quantity or take a line out.
- **Asking for less** keeps every approval given so far, and the transfer goes on waiting.
- **Asking for more** clears every decision and asks the approvers again. An administrator's change does not
  approve a waiting transfer, though it does keep an approved one approved.

Each held transfer carries `canCurrentUserEditLines` and `canCurrentUserAskForMore` for the caller, and
`linesVersion`, which changes whenever its lines do. Send `linesVersion` back with a decision or a change and
either is refused with 409 `InventoryTransfer.LinesChangedSinceOpened` if somebody changed the lines in
between; leave it out and it applies to whatever is there. Deciding, changing and withdrawing a transfer at
the same moment give all but one of them 409 `InventoryTransfer.PendingTransferBusy`. `canCurrentUserWithdraw`
says whether the caller may withdraw it with `/cancel`.

**Statuses:** `AwaitingApproval` → `Approved` → `Posted`, or `Rejected` / `Cancelled`.
`PostFailed` means the approval stands but SAP rejected the post; `lastError` explains why and the
`/post` endpoint retries.

**Depot and factory transfers (2026-11-16).** `transferType` is `Depot` when any warehouse on the
transfer — header or line — is a depot centre or shop or a van, and `Factory` otherwise. The factory
shop (`KEFSHOP`) is not a depot: its transfers are factory transfers. A depot transfer goes through the app's approval as above. A factory transfer does
not: its approval opens settled (template `SAP approval (factory transfer)`, no stages, nobody alerted)
and SAP's own transfer approval templates decide it instead. On submission, a factory transfer on a
route one of SAP's active templates covers is saved to SAP as a draft carrying its draft number in
`U_OrderNumber` and waits at `HeldInSap`; on any other route it posts at once. A B1 user adds the draft
in the B1 client, which is what starts SAP's approval (SAP never starts one for a Service Layer
document); `POST .../post` then reads where it stands — `sapApprovalState` `AwaitingSapClient`,
`Pending`, `Approved` or `Rejected` — and adds it once SAP has approved it. A draft SAP rejects makes the
transfer `Rejected`. The held transfer carries `sapDraftDocEntry`, `sapDraftDocNum`,
`sapApprovalTemplates` and `sapCheckedAtUtc`. Transfers raised before this read `Depot`.

#### Changing a transfer request

`PATCH /api/InventoryTransfer/request/{docEntry}` rewrites an open request. `lines` is the complete
set of lines the request should be left with — anything omitted is removed — and either warehouse
may be reassigned by naming it. Omit a warehouse, or send it blank, to leave the request's own.
A line with no `lineNum` is added, and names its `itemCode`; it takes the request's warehouses, or
the new ones when the change moves it. An item already on a kept line cannot be added again:

```json
{
  "lines": [{ "lineNum": 0, "quantity": 6 }, { "lineNum": null, "itemCode": "YOG143", "quantity": 12 }],
  "fromWarehouse": "WH02",
  "toWarehouse": null,
  "dueDate": "2027-01-20",
  "comments": "Needed for the long weekend",
  "reason": "WH01 cannot cover this"
}
```

`dueDate` (`yyyy-MM-dd`) and `comments` are optional. Leave either out to keep the request's own; an empty
`comments` clears it. The due date cannot be before the day the request was raised. SAP keeps the requester's
name and email in the same field as the comments, so `comments` replaces only what the request returns as
`commentText`: the requester's details are carried over, count towards SAP's 254 characters, and cannot be
typed in. Any of these that cannot stand returns `400`.

The SAP write sends `B1S-ReplaceCollectionsOnPatch: true`. Without it the Service Layer merges the
lines it is sent into the document and keeps the rest, so a removed line stayed on the request.

A warehouse change is written to the header and to every kept line, since it is the line's own
warehouse that moves the stock. A closed request returns `409`
`InventoryTransfer.TransferRequestNotEditable`; a change that would leave the request moving stock
from a warehouse to itself returns `400`.

Callers assigned the request's source warehouse write straight to SAP (`200`). Anyone else has the
change held for approval (`202`, `requiresApproval: true`) and it reaches SAP only on the final
approval — the held record carries `proposedFromWarehouse` / `proposedToWarehouse`, `proposedDueDate` and
`proposedComments` so the approver sees what would change. One held change per request; a second returns `409`
`InventoryTransfer.TransferRequestEditInFlight`.

#### Checking a request's stock before converting it

`GET /api/InventoryTransfer/request/{docEntry}/stock` reads the source warehouse's stock of every item
on the request, live from SAP. `available` is SAP's In Stock less what tills have sold there that SAP
has not received yet (`heldByTills`), since the conversion refuses to take those units. A line is
`Short` when everything the request asks of its item in that warehouse is more than is available,
`Unread` when the warehouse did not answer — which is never reported as zero stock.

For an edit in progress, `fromWarehouse` checks every line against another warehouse, and each `item`
(up to 50) reads an item the request does not carry yet; those appear under `items` only.

```json
{
  "docEntry": 7001, "docNum": 89450, "checkedAt": "2026-10-20T10:00:00",
  "stockWasFullyRead": true, "unreadableWarehouses": [], "linesShort": 1,
  "lines": [{ "lineNum": 0, "itemCode": "YOG145", "warehouseCode": "KEFGRC", "quantity": 685,
              "available": 677, "state": "Short" }],
  "items": [{ "warehouseCode": "KEFGRC", "itemCode": "YOG145", "inStock": 685, "heldByTills": 8,
              "available": 677 }]
}
```

#### Warehouse scoping

**Depot controllers** may only action transfers whose **source** warehouse is one of their
`assignedWarehouseCodes` — converting or rejecting a transfer request, and deciding on or posting a
held direct transfer. Violations return `403` with
`InventoryTransfer.WarehouseNotAssigned`, or `InventoryTransfer.NoAssignedWarehouses` when the
account has no warehouses at all. Administrators are unrestricted, and other roles are not
warehouse-scoped.

When a DepotController creates an actual transfer, it is always routed to approval rather than
posted directly. It remains unposted until a StockController approves it, regardless of whether the
source and destination warehouses are assigned to the DepotController.

A depot controller may also only **name** their own warehouses: `fromWarehouse` and `toWarehouse` on
a request change must each be one of their `assignedWarehouseCodes`, or the call is refused with
`403` `InventoryTransfer.WarehouseNotAssigned`. Unlike the rules above this is never routed to
approval — a warehouse they do not run is not something an approver can bless. The proposer's scope
is re-checked when an approved change is applied, so a reassignment stops working the moment the
warehouse leaves their account (the held change goes to `ApplyFailed` with `lastError` explaining).

---

### 18. Business Partners

**Base route:** `/api/BusinessPartner`  
**Auth:** Bearer + ApiAccess

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/BusinessPartner` | Get all business partners from SAP |
| GET | `/api/BusinessPartner/type/{cardType}` | Filter by type |
| GET | `/api/BusinessPartner/search?q={q}` | Search by code or name |
| GET | `/api/BusinessPartner/batch?cardCodes={a,b,c}` | Read up to 200 named partners in one call |
| GET | `/api/BusinessPartner/groups` | The BP group codes `groupCode` points at |
| GET | `/api/BusinessPartner/paymentterms/{groupNumber}` | One payment terms group |
| GET | `/api/BusinessPartner/{cardCode}` | Get specific business partner |

**Card Types:** `cCustomer`, `cSupplier`, `cLead`

##### GET `/api/BusinessPartner/batch`

| Parameter | Notes |
|-----------|-------|
| `cardCodes` | Repeat the parameter, or comma-separate, or both |

`?cardCodes=SPA059&cardCodes=NRI049` and `?cardCodes=SPA059,NRI049` are the same request. Codes are
trimmed, blanks dropped, and duplicates removed case-insensitively before the read.

**At most 200 codes**, or `400 BusinessPartner.TooManyCodes` — the cap is on the de-duplicated list,
so it counts what will actually be fetched. This exists so a page rendering a list of documents can
resolve every partner name it needs in one call instead of one call per row; a SAP read costs the
same whether it names one partner or a hundred, and the per-row shape is what makes a list page slow.

**Response:** `BusinessPartnerListResponseDto`, the same shape the list endpoint returns. Codes that
name no partner are simply absent — a batch read is not an assertion that every code exists, and
failing the whole call over one dead code would make the caller fall back to reading one at a time.

##### GET `/api/BusinessPartner/groups`

**Response:**

```json
{
  "count": 12,
  "groups": [
    { "code": 100, "name": "Retail" },
    { "code": 101, "name": "Wholesale" }
  ]
}
```

`code` is SAP's `BusinessPartnerGroups.Code`, which is what the `groupCode` on a partner points at —
the two are the same number, so this is how a group code is turned into a name.

##### GET `/api/BusinessPartner/paymentterms/{groupNumber}`

`groupNumber` is route-constrained to an integer, so a non-numeric segment does not reach the action
at all — that is a routing 404 with no body, not the domain 404 the string-keyed routes on this
controller return.

**Response:**

```json
{
  "groupNumber": 3,
  "paymentTermsGroupName": "30 Days",
  "numberOfAdditionalDays": 30,
  "numberOfAdditionalMonths": 0
}
```

`404 BusinessPartner.PaymentTermsNotFound` for a group SAP does not hold. Read live from SAP like
the rest of this controller, so it answers `BusinessPartner.SapDisabled` when the integration is
switched off.

**Business Partner DTO:**

```json
{
  "cardCode": "C0001",
  "cardName": "ABC Trading",
  "cardType": "cCustomer",
  "groupCode": 100,
  "phone1": "+263771234567",
  "phone2": null,
  "email": "accounts@abc.co.zw",
  "address": "123 Main St",
  "city": "Harare",
  "country": "ZW",
  "currency": "USD",
  "balance": 1500.00,
  "isActive": true,
  "priceListNum": 1,
  "priceListName": "Base Price",
  "vatRegNo": "VAT123456",
  "tinNumber": "TIN789012"
}
```

---

### 19. Exchange Rates

**Base route:** `/api/ExchangeRate`  
**Auth:** Bearer + ApiAccess

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/ExchangeRate` | Get all active exchange rates |
| GET | `/api/ExchangeRate/{fromCurrency}/{toCurrency}` | Current rate between two currencies |
| GET | `/api/ExchangeRate/{fromCurrency}/{toCurrency}/history?days={days}` | Rate history (default 30 days) |
| GET | `/api/ExchangeRate/convert?from={from}&to={to}&amount={amount}` | Convert an amount |
| GET | `/api/ExchangeRate/monitor` | SAP rate monitor per watched currency (ZiG): today's rate, how far ahead SAP has rates keyed, health, changes, recent alerts and the price lists that are a fixed multiple of another list. Read from what the monitor recorded; never calls SAP |
| POST | `/api/ExchangeRate/monitor/check` | Run a rate monitor pass against SAP now (the job runs every `ExchangeRateMonitor:IntervalMinutes`, 15). Returns per currency whether SAP was read and how many new alerts were raised. Roles: Admin, ApiUser, Cashier, StockController (not Manager: a pass can raise alerts) |

SAP's rate is "1 USD = 30 ZiG" in production: the local currency is USD and rates are quoted
indirectly. Both are read from SAP (`CompanyService_GetAdminInfo`), not assumed. Rates are keyed per
day in SAP; a day with none makes SAP refuse every document in that currency dated that day
(`-4006 "Update the exchange rate"`), which the monitor warns about `RunningOutWarningDays` (7) ahead.

**Exchange Rate DTO:**

```json
{
  "id": 1,
  "fromCurrency": "USD",
  "toCurrency": "ZIG",
  "rate": 25.75,
  "inverseRate": 0.0388,
  "effectiveDate": "2026-04-01",
  "source": "RBZ",
  "isActive": true,
  "createdAt": "2026-04-01T08:00:00Z"
}
```

---

### 20. GL Accounts

**Base route:** `/api/GLAccount`  
**Auth:** Bearer + ApiAccess

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/GLAccount` | Get all G/L accounts from SAP |
| GET | `/api/GLAccount/type/{accountType}` | Filter by type |
| GET | `/api/GLAccount/{accountCode}` | Get specific account |
| GET | `/api/GLAccount/{accountCode}/ledger` | Journal postings for one account |

**Account Types:** `at_Revenues`, `at_Expenses`, `at_Other`

**Ledger query:** `?fromDate=yyyy-MM-dd&toDate=yyyy-MM-dd`, defaulting to the current month to date.
Returns the period's journal lines with a running balance, plus `sapBalance` and
`computedBalanceToday` — the account's balance as SAP reports it and as the journal sums to, so the
two can be compared. `reconciliationDifference` is their difference and is expected to be zero;
`isReconciled` is false when the check could not be run at all, which is not the same as agreeing.
Capped at 5,000 lines; `isTruncated` says the tail was dropped. There is no total line count — the
capped read never sees one — so a truncated period is only ever "more than the limit".

---

### 21. Cost Centres

**Base route:** `/api/CostCentre`  
**Auth:** Bearer + ApiAccess

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/CostCentre` | Get all active cost centres from SAP |
| GET | `/api/CostCentre/dimension/{dimension}` | Filter by dimension (1-5) |
| GET | `/api/CostCentre/{centerCode}` | Get specific cost centre |

**Cost Centre DTO:**

```json
{
  "centerCode": "CC001",
  "centerName": "Head Office",
  "dimension": 1,
  "isActive": true,
  "validFrom": "2025-01-01",
  "validTo": null,
  "displayName": "CC001 - Head Office"
}
```

---

### 22. Documents

**Base route:** `/api/Document`  
**Auth:** Bearer + ApiAccess (Admin for every template write; Admin/Manager to verify a signature)

#### Templates

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Document/templates` | List templates (`documentType`, `activeOnly` default **true**, `page` 1, `pageSize` 20) |
| GET | `/api/Document/templates/{id}` | Get template by ID |
| GET | `/api/Document/templates/default/{documentType}` | Get default template for a document type |
| GET | `/api/Document/templates/placeholders/{documentType}` | The placeholders a template of that type may use |
| POST | `/api/Document/templates` | Create template (Admin) |
| PUT | `/api/Document/templates/{id}` | Update template (Admin) |
| DELETE | `/api/Document/templates/{id}` | Delete template (Admin) |
| POST | `/api/Document/templates/{id}/set-default` | Make it the default for its document type (Admin) |

The list filter is `documentType`, not `type`.

#### Generating and sending

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/Document/generate` | Render a document |
| POST | `/api/Document/generate/download` | Render it and return the file |
| POST | `/api/Document/email` | Render it and email it |
| GET | `/api/Document/history` | What was generated (`documentType`, `entityId`, `page` 1, `pageSize` 20) |

Generating, downloading and signing need read access to the entity named by `documentType` and the id;
emailing needs read and write access both, because it sends the document and the entity's attachments
out. The rules are the attachment rules (`DocumentAttachmentAccessService`): refused with **403**.

#### Signatures

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/Document/signatures` | Sign a document |
| GET | `/api/Document/signatures` | Signatures on one (`documentType` and `documentId`, both required) |
| POST | `/api/Document/signatures/{id}/verify` | Verify one |

#### Email templates

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Document/email-templates` | List (`activeOnly`, default **true**) |
| GET | `/api/Document/email-templates/{templateCode}` | One, **by its code** |
| POST | `/api/Document/email-templates` | Create one (Admin) |
| PUT | `/api/Document/email-templates/{id}` | Update one, **by its id** (Admin) |

`GET` takes a template *code* and `PUT` takes an *id* — the same path segment, two different keys.

**Document Types:** `Invoice`, `CreditNote`, `SalesOrder`, `Quotation`, `PurchaseOrder`, `Statement`, `DeliveryNote`

**Template DTO:**

```json
{
  "id": 1,
  "name": "Standard Invoice",
  "documentType": "Invoice",
  "htmlContent": "<html>...</html>",
  "cssStyles": "body { font-family: sans-serif; }",
  "headerContent": "<div>Company Logo</div>",
  "footerContent": "<div>Terms & Conditions</div>",
  "paperSize": "A4",
  "orientation": "Portrait",
  "isDefault": true,
  "isActive": true
}
```

#### Attachments

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Document/attachments` | List attachments for an entity — `entityType` and `entityId` are **query parameters**, not path segments |
| GET | `/api/Document/attachments/{attachmentId}/download` | Download one attachment |
| POST | `/api/Document/attachments` | Upload attachment (multipart form) |
| DELETE | `/api/Document/attachments/{attachmentId}` | Delete attachment |

---

### 23. Reports

**Base route:** `/api/Report`  
**Auth:** Bearer + `reports.view` permission  
**Cache:** No HTTP response cache. The API keeps the SAP data a report read for 3 minutes, and a
computed report for 2, so the same report asked for again within that window does not read SAP again.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Report/negative-stock-trend` | Stock SAP is holding below zero, day by day (`days`, default 30) |
| GET | `/api/Report/sales-summary` | Sales summary for a date range |
| GET | `/api/Report/top-products` | Top selling products |
| GET | `/api/Report/top-customers` | Top customers |
| GET | `/api/Report/slow-moving-products` | Products with no movement (`daysThreshold`, default 30) |
| GET | `/api/Report/stock-summary` | Stock on hand **and its value**, optionally for one warehouse |
| GET | `/api/Report/stock-movement` | Stock movement over a date range |
| GET | `/api/Report/low-stock-alerts` | Low stock alert items (`warehouseCode`, `threshold`) |
| GET | `/api/Report/receivables-aging` | Customer aging analysis |
| GET | `/api/Report/payment-summary` | Payments over a date range |
| GET | `/api/Report/order-fulfillment` | Order fulfilment |
| GET | `/api/Report/credit-notes` | Credit notes over a date range |
| GET | `/api/Report/purchase-orders` | Purchase orders over a date range |
| GET | `/api/Report/merchandiser-purchase-orders` | Merchandiser-raised purchase orders |
| GET | `/api/Report/profit-overview` | Profit overview |
| GET | `/api/Report/sales-performance` | Admin, Manager. Shops, vending and vans over `fromDate`–`toDate` (inclusive CAT days, under 186), each against the same number of days just before: a `scorecard` row per line of business and currency (takings tax-inclusive, change, share, transactions; `credited` for shops and vending, null for vans), currency `totals`, then `shops` and `vending` from the Shop & Vending review (outlets, best sellers, findings) and `vans` from the van performance report (routes with change, call compliance and strike rate, reps, most widely sold items, `unconfirmedSales` — van reservations that expired instead of confirming — and van findings), and `partners`: every SAP business partner (CardCode) in each line of business and currency, with sales, takings, the period before, change, share of its line, `credited` and margin for shops and vending — for vans one row per van account, which every van sale is invoiced to, naming the reps who sold on it. Each partner is named as SAP names it (CIS006 is "Factory Kefalos shop POS USD"), read from SAP's partner master; when SAP cannot be reached `partnerNamesFromSap` is false and each keeps the name recorded on its sales. A line's partners add up to its scorecard row. Shop and vending figures are read under the caller's scope |
| GET | `/api/Report/sales-performance/schedule` | Admin. When the management sales performance email goes out (daily at 07:30 CAT for the day before, Mondays for the week just ended, the 1st for the month just ended), to whom, which admin it is read as, and the last period each cadence was sent for |
| PUT | `/api/Report/sales-performance/schedule` | Admin. Save the schedule (`dailyEnabled`, `weeklyEnabled`, `monthlyEnabled`, `recipients`); the saving admin becomes the account the scheduled email is read as. Takes effect on the next 07:30 run |
| POST | `/api/Report/sales-performance/email` | Admin, Manager. Email the management sales performance now under the sender's scope: `cadence` `daily`, `weekly` or `monthly` for the last complete period, or `custom` with `fromDate`/`toDate`; `recipients`, or the schedule's list when empty. One message per recipient, the Shop & Vending review PDF attached |
| GET | `/api/Report/item-volume-sales` | Net quantity, converted volume and net revenue per item and business partner. Each account, in `accountTotals` and in every period, carries `channel`: its trade channel from SAP's `OCRD.U_Channel` (`Shops`, `General Trade`, `Vending` …; `Shop` and `Shops` read as `Shops`; empty for none). `channelsRead` is false when SAP could not be asked for them — the figures stand, with every `channel` empty. `itemTotals` adds an item across every account whatever its channel; the channels sell different ranges, so break it down by `channel` rather than reading it as one ranking |

**Common query parameters:** `fromDate`, `toDate`, `warehouseCode`, `top` (for top N)

Inventory valuation lives on `stock-summary` — `totalStockValueUsd` / `totalStockValueZig` overall
and `totalValueUsd` / `totalValueZig` per warehouse. There has never been an `inventory-value` route.

**Item Volume & Revenue**

Backs both the item volume report and the customer revenue report — they read the
same invoice and credit-note lines, so one call serves both.

| Parameter | Notes |
|-----------|-------|
| `fromDate`, `toDate` | Default to the last 30 days. Both invoices and credit notes are selected on their own `DocDate`. |
| `grouping` | `Daily`, `Weekly`, `Monthly`, `Quarterly` or `Total`. Default `Monthly`. `Total` returns the whole window as one period, starting on `fromDate` rather than at the head of a calendar period. |
| `accountCodes` | Repeatable. Required. A `PREFIX001-019` token is expanded into its members. |
| `itemCodes` | Repeatable. Empty means every item the selected accounts traded. |

Quantities and amounts are **net**: a credit note dated in the window is deducted
from it. Volume is net quantity multiplied by the item's active factor from
`/api/ItemVolumeConversion`; an item with no active factor contributes **no**
volume and is listed in `itemCodesWithoutFactor`, so `summary.netVolume` is a
floor whenever `summary.itemsWithoutFactorCount` is non-zero.

```json
{
  "generatedAtUtc": "2026-08-05T06:14:22Z",
  "fromDateUtc": "2026-07-01T00:00:00Z",
  "toDateUtc": "2026-07-31T00:00:00Z",
  "grouping": "Monthly",
  "requestedAccountCodes": ["CIS006", "MAC006"],
  "requestedItemCodes": [],
  "itemCodesWithoutFactor": ["NEW001"],
  "summary": {
    "requestedAccountCount": 2,
    "activeAccountCount": 2,
    "itemCount": 34,
    "invoiceCount": 412,
    "creditNoteCount": 37,
    "invoicedQuantity": 29300.00,
    "creditedQuantity": 1156.00,
    "netQuantity": 28144.00,
    "netVolume": 12480.500,
    "itemsWithoutFactorCount": 1,
    "quantityWithoutFactor": 1204.00,
    "netRevenueUsd": 32180.00,
    "netRevenueZig": 41200.00
  },
  "itemTotals": [
    {
      "itemCode": "YOG143",
      "itemName": "Greek Yoghurt 500ml",
      "invoicedQuantity": 4120.00,
      "creditedQuantity": 86.00,
      "netQuantity": 4034.00,
      "volumeFactor": 0.6,
      "hasVolumeFactor": true,
      "netVolume": 2420.400,
      "netRevenueUsd": 10085.00,
      "netRevenueZig": 0
    }
  ],
  "accountTotals": [],
  "periods": [],
  "documentLines": []
}
```

---

### 23a. Item Volume Conversions

**Base route:** `/api/ItemVolumeConversion`  
**Auth:** Bearer + API access

The volume one sold unit of an item represents, used by
`/api/Report/item-volume-sales`. Seeded from the business' catalogue on start,
insert-only, so a factor edited here is never overwritten.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/ItemVolumeConversion` | List factors. `search` matches code and name; `includeInactive` defaults to true |
| PUT | `/api/ItemVolumeConversion/{itemCode}` | Create or replace a factor |
| DELETE | `/api/ItemVolumeConversion/{itemCode}` | Remove a factor |

Item codes are stored upper-cased, so `PUT /api/ItemVolumeConversion/yog143`
updates the same row as `YOG143`.

```json
{
  "itemName": "Greek Yoghurt 500ml",
  "volumeFactor": 0.6,
  "notes": "500ml tub",
  "isActive": true,
  "updatedBy": "ngoni"
}
```

Clearing `isActive` retires the factor: the item is still reported, but as
unconverted rather than at a stale factor.

**Sales Summary Response:**

```json
{
  "totalInvoices": 245,
  "totalSalesUSD": 125000.50,
  "totalSalesZIG": 3218762.88,
  "totalVatUSD": 19375.08,
  "totalVatZIG": 498908.25,
  "averageInvoiceValueUSD": 510.20,
  "averageInvoiceValueZIG": 13138.22,
  "uniqueCustomers": 48,
  "dailySales": [
    {
      "date": "2026-04-01",
      "invoiceCount": 12,
      "totalSalesUSD": 5230.50,
      "totalSalesZIG": 134685.38
    }
  ],
  "salesByCurrency": [
    {
      "currency": "USD",
      "invoiceCount": 180,
      "totalSales": 125000.50,
      "totalVat": 19375.08
    }
  ]
}
```

**Low Stock Alert Response:**

```json
{
  "reportDate": "2026-04-01",
  "totalAlerts": 15,
  "criticalCount": 3,
  "warningCount": 12,
  "items": [
    {
      "itemCode": "PRD005",
      "itemName": "Widget E",
      "warehouseCode": "WH01",
      "currentStock": 5,
      "reorderLevel": 50,
      "minimumStock": 10,
      "alertLevel": "Critical",
      "suggestedReorderQty": 100
    }
  ]
}
```


---

### 23b. Report Product Groups

**Base route:** `/api/report-product-groups`  
**Auth:** Bearer + API access; changes are Admin only

Named sets of products the Shop & Vending month-on-month report follows on its own, such as
"Complimentary lines" or a new ice cream range. A member is an item (`kind` 0, by item code,
stored upper-cased) or a whole SAP item group (`kind` 1, by group number, so new items in that
group join without an edit). Membership is current, not dated: the report applies today's members
to both months it compares. Three groups are seeded by the migration that creates the tables
(Complimentary lines = SAP item group 150, Shamiso new flavours, Shamiso ice cream (all)); a group
deleted here stays deleted.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/report-product-groups` | List groups with their members, by `sortOrder` then name. `includeInactive` defaults to true |
| POST | `/api/report-product-groups` | Admin. Create a group. 409 when the name is taken (compared without case) |
| PUT | `/api/report-product-groups/{id}` | Admin. Replace a group's details and its whole member list |
| DELETE | `/api/report-product-groups/{id}` | Admin. Delete a group and its members. To keep it on file instead, save it with `isActive` false |

```json
{
  "name": "Shamiso new flavours",
  "description": "The flavoured 5 litre Shamiso ice creams added in 2026.",
  "sortOrder": 2,
  "isActive": true,
  "members": [
    { "kind": 0, "code": "ICS024", "name": "5 Litre Shamiso Vanilla" },
    { "kind": 1, "code": "150", "name": "Complimentary Products" }
  ]
}
```
---

### 23c. Sales Tracker

**Base route:** `/api/sales-tracker`  
**Auth:** Bearer + API access, Admin only

Each shop (by warehouse code) and vending centre (by its business partner code) against its month's
target, day by day and cumulatively, from the counter sales (van sales are left out). Figures are US
dollars with VAT; other currencies are listed apart and not counted. Alongside: each vending centre's
average sales per vendor (vendors are the route customers under the centre's partner), and the units
and before-VAT value of the "Shamiso new flavours" report product group per outlet.

A month's target is spread over its `targetDays`: all the month's days at the month's length; fewer
(26 in a 31-day month) spreads it over Monday to Saturday, closed on 25 December and 1 January, so
Sundays and those days carry no target. December 2026's targets are seeded by the migration that
creates the table.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/sales-tracker?date=2026-12-08` | The month to `date`; yesterday (CAT) when left out. A day not yet over shows its sales so far against its whole target |
| GET | `/api/sales-tracker/workbook?date=` | The same as an Excel workbook: Summary, Charts (Excel charts of the running total, each day, each outlet's achievement, the vendors' average day and the top products), Daily, Day by day, Vending productivity, Vendors, Shamiso, Top products (the ten best sellers by dollar sales before VAT for all shops, each shop, all vending and each centre) and Targets sheets |
| GET | `/api/sales-tracker/email-preview?cadence=daily&date=` | The email as it would be sent, as `text/html`. `monthly` runs to `date`'s month end, or yesterday if sooner |
| GET | `/api/sales-tracker/targets?month=2026-12-01` | The month's targets, with every active shop and vending centre that has none yet |
| PUT | `/api/sales-tracker/targets` | Replaces the month's whole set: each outlet listed is set, any other the month had is cleared |
| GET | `/api/sales-tracker/email-schedule` | Whether the daily and monthly emails are on, the recipients, CC and BCC, and the last day and month sent |
| PUT | `/api/sales-tracker/email-schedule` | Switches them and saves `recipients`, `cc` and `bcc` (at most 25 in all; at least one recipient to switch either on). `cc` or `bcc` left out stays as saved; an empty list clears it |
| POST | `/api/sales-tracker/email` | Sends now to the saved recipients, CC and BCC, or to `recipients` alone when given, whether or not the schedule is on. `cadence` is `daily` (default) or `monthly`; `asOf` defaults to today so far, or last month; a day after today is refused |

The `sales-tracker-email` job has two triggers, both CAT. At 17:30, with `daily` on, it sends the
month to today: the day's sales so far against its whole target, with the time in the heading. A missed
17:30 is not sent late; the next day's month to date carries its sales. At 07:45, with `monthly` on, it
sends the month just ended on the 1st (catching up for three days if a run was missed). Each is sent
once per day or month, with the workbook attached: one email per recipient, or, with anyone on `cc` or
`bcc`, one email to them all.

```json
{
  "month": "2026-12-01",
  "targets": [
    { "business": "shops", "code": "KEFSHOP", "label": "Kefalos Factory Shop",
      "targetExclVat": 108627.02, "targetInclVat": 125464.21, "targetDays": 26, "sortOrder": 1 },
    { "business": "vending", "code": "COR008", "label": "Cortina Bulawayo Vending",
      "targetExclVat": 88831.23, "targetInclVat": 102600.07, "targetDays": 31, "sortOrder": 1 }
  ]
}
```

`targetExclVat` is worked out at the VAT rate when left out; `targetDays` defaults to the month's length.

---

### 23d. Rep Budgets

**Base route:** `/api/rep-budgets`  
**Auth:** Bearer + API access. The report: Admin, Manager, SalesRep or Sales. Setting budgets and the email: Admin only

Each key-account store against its month's budget, chain by chain and rep by rep, as the chains' budget
workbooks lay it out. Actuals are SAP AR invoices less credit notes, before VAT (`DocTotal − VatSum`),
read by the stored queries `REPBUD_INV_NET` and `REPBUD_RIN_NET` for the store's customer. The budget to
date is the month's budget over its days, times the days so far (the workbooks' "Cum Budget"); a store
with no budget still counts its sales in the actual. A whole chain belongs to one rep; a rep reads only
their own chains, and an Admin or Manager reads every rep.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/rep-budgets/report?date=2026-12-14` | The month to the end of `date`; yesterday (CAT) when left out, and a day after today is refused. Per rep, chain and store: budget, budget to date, actual to date, the day's sales, credit notes, variance and % to date, % of the month, needed per day, projected month and last month's actual |
| GET | `/api/rep-budgets/report/workbook?date=` | The same as the Excel workbook the email attaches: a Summary sheet, then one sheet per chain in the budget workbooks' columns |
| GET | `/api/rep-budgets/setup?month=2026-12-01` | Every chain, its stores with their SAP customer and the month's and last month's budget, and the users who can own a chain (SalesRep, Sales, Manager) |
| PUT | `/api/rep-budgets/chains` | Creates (no `chainId`) or changes a chain and replaces its stores and their budgets for `month`. A store left out is retired and its budget for that month removed; other months are never touched. A customer may belong to one active store only |
| POST | `/api/rep-budgets/workbook` | Reads a month's store budgets out of a budget workbook (`contentBase64`, at most 5 MB) and matches each store to a chain store or an SAP customer by name. Saves nothing |
| GET | `/api/rep-budgets/customers` | Every SAP customer's code and name, for matching a store |
| GET | `/api/rep-budgets/email-schedule` | Whether the daily email is on, whether reps get their own copy, the management recipients, and the day last sent for |
| PUT | `/api/rep-budgets/email-schedule` | Switches it and saves the recipients; switching on needs a recipient or `sendToReps` |
| POST | `/api/rep-budgets/email` | Sends the report to a day (`asOf`, yesterday by default) now: to `recipients` when given, otherwise as the schedule sends it, whether or not it is on |
| GET | `/api/rep-budgets/email-preview?date=` | The management copy of the email as it would be sent, as `text/html` |

The `rep-budget-email` job runs at 08:00 CAT and, with the email on, sends yesterday's report once per
day: the whole report to the management recipients, and to each rep with an email address (when
`sendToReps` is on) only their own chains. The workbook is attached.

```json
{
  "chainId": null,
  "name": "Spar",
  "repUserId": "3f1c2d4e-0000-0000-0000-000000000000",
  "isActive": true,
  "month": "2026-12-01",
  "stores": [
    { "id": null, "label": "Mabelreign", "cardCode": "SPA001", "budget": 7468.29 },
    { "id": null, "label": "N and R Enterprises Pvt Ltd Renkini", "cardCode": "SPA033", "budget": null }
  ]
}
```

The workbook reader looks on the first visible sheet for a "&lt;Mon&gt; Budget" heading (`Dec Budget`) in
the first 20 rows, takes each store's name from the first filled cell to its left, and stops at a row
starting "Total". A matching "&lt;Mon&gt; Actual" column, when there is one, comes back as `sheetActual`, as
a check against the report.

---

### 24. Statements

**Base route:** `/api/Statement`  
**Auth:** Bearer + ApiAccess

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Statement/{cardCode}` | The statement as data |
| GET | `/api/Statement/{cardCode}/pdf` | The same statement as a PDF |
| GET | `/api/Statement/generate/{cardCode}` | The same PDF, older path |

All three take the same query parameters:

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | three months ago | Date only; a time component is dropped |
| `toDate` | today | Date only |
| `cardCodes` | — | Extra accounts to consolidate into one statement; repeatable |

`fromDate` after `toDate` is refused rather than answered empty.

##### One statement, two accounts

`cardCodes` exists because one shop is one SAP card code **per currency** — "SPA059" and
"SPA059 USD" are the same customer keeping two ledgers. Passing the others in `cardCodes` builds a
single consolidated statement over all of them; the route's own `{cardCode}` is always included, and
the set is trimmed and de-duplicated case-insensitively, so naming it twice is harmless.

`customer.accountStructure` reports which happened — `"Multi"` when more than one code went into the
statement, `"Single"` otherwise — so a reader can tell a consolidated statement from a plain one
without counting the codes back.

##### The PDF paths are one action

`{cardCode}/pdf` and `generate/{cardCode}` are two routes on the same method and answer identically;
the second is the older spelling, kept because callers still use it. Both return
`application/pdf` as a file download.

##### GET `/api/Statement/{cardCode}`

**Response:** `CustomerStatementResponseDto` — `customer`, `fromDate`, `toDate`, `generatedAt`,
`openingBalance`, `totalDebits`, `totalCredits`, `totalInvoices`, `totalPayments`,
`totalCreditNotes`, `closingBalance`, `lines[]` and an `aging` summary.

Statements are built **behind a cache that outlives the request**. A statement over a long period
can take longer than the caller's HTTP timeout, so the build is not abandoned when the client gives
up — it finishes, and the next identical request is served from it. The cache key is the account
set plus the two dates, so changing either builds a new one. A build that exceeds its own budget
answers `Statement.Timeout`; asking again is what picks up the finished result.

---

### 25. Notifications

**Base route:** `/api/Notification`  
**Auth:** Bearer + ApiAccess

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Notification` | Get notifications (paginated, filterable by type/read status) |
| GET | `/api/Notification/unread-count` | Get unread notification count |
| POST | `/api/Notification/mark-read` | Mark notifications as read |
| POST | `/api/Notification` | Create notification (Admin only) |
| DELETE | `/api/Notification/{id}` | Delete a notification |

**Notification Types:** `Info`, `Warning`, `Error`, `Success`, `Alert`  
**Notification Categories:** `LowStock`, `Payment`, `Invoice`, `System`

**Create Notification Request:**

```json
{
  "title": "Low Stock Alert",
  "message": "Widget A is below reorder level in WH01",
  "type": "Warning",
  "category": "LowStock",
  "entityType": "Product",
  "entityId": "PRD001",
  "actionUrl": "/products/PRD001",
  "targetUsername": null,
  "targetRole": "StockController"
}
```

**Mark Read Request:**

```json
{
  "notificationIds": [1, 2, 3]
}
```

Pass `null` for `notificationIds` to mark all as read.

---

### 26. Webhooks

**Base route:** `/api/Webhook`  
**Auth:** Bearer + Admin role

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Webhook` | List all webhooks |
| GET | `/api/Webhook/{id}` | Get webhook details |
| POST | `/api/Webhook` | Create webhook subscription |
| PUT | `/api/Webhook/{id}` | Update webhook |
| DELETE | `/api/Webhook/{id}` | Delete webhook |
| POST | `/api/Webhook/{id}/test` | Send test event to webhook |
| GET | `/api/Webhook/deliveries` | Delivery attempts (`webhookId`, `page` 1, `pageSize` 50) |
| GET | `/api/Webhook/event-types` | **Anonymous.** The event types available to subscribe to |

`GET /api/Webhook/event-types` is the one route here outside the Admin role — it is a static
vocabulary, and a subscriber needs it before it has anything to authenticate with.

There is no separate webhook permission to delegate. Managing a webhook decides where company data
is sent, so it stays with `system.admin`.

**Event types.** Every type below is accepted in a subscription, but not every type is published.
A subscription to one marked *Not published* is stored and looks healthy, and receives nothing —
check this table before relying on an event. `GET /api/Webhook/event-types` returns the same
information in each type's `description`.

| Event | Status | Published when |
|-------|--------|----------------|
| `invoice.created` | Live | An invoice is created in SAP by a known user: through the API, desktop sales consolidation or a stock reservation. An invoice no user can be attributed to raises nothing. |
| `invoice.cancelled` | Live | An invoice is cancelled and reversed by a credit note. |
| `stock.transfer` | Live | SAP accepts an inventory transfer created by this system, by any route — market breakages moving to the returns warehouse included. |
| `inventory.received` | Live | A goods receipt PO is created in SAP. Receiving against this system's own purchase orders does not raise it; those never reach SAP. |
| `inventory.adjusted` | Live | A stock write-off posts to SAP as a goods issue. |
| `sap.sync.success` | Live | A SAP-backed cache (warehouses, business partners, G/L accounts) refills. Fires on every refill — several times an hour under normal load. |
| `sap.sync.failed` | Live | A SAP-backed cache refill fails. |
| `sap.connection.lost` | Conditional | The SAP health check goes from reachable to unreachable. Only while `SystemHealthAlert:Enabled` is true. |
| `sap.connection.restored` | Conditional | The SAP health check is reachable again after a `lost`. Only while `SystemHealthAlert:Enabled` is true. |
| `payment.received` | Conditional | A payment gateway confirms a payment. Only while a gateway (PayNow, Innbucks, Ecocash) is enabled. |
| `payment.failed` | Conditional | A payment gateway reports a failed payment. Same condition. |
| `payment.refunded` | Conditional | A payment is refunded through a gateway. Same condition. |
| `invoice.paid` | Not published | — |
| `stock.low` | Not published | — |
| `stock.out` | Not published | — |
| `stock.replenished` | Not published | — |
| `customer.created` | Not published | — |
| `customer.updated` | Not published | — |

**Create Webhook Request:**

```json
{
  "name": "Invoice feed",
  "url": "https://hooks.example.com/invoices",
  "secret": "whsec_abc123",
  "events": ["invoice.created", "invoice.cancelled"],
  "retryCount": 3,
  "timeoutSeconds": 30,
  "customHeaders": {
    "X-Custom-Header": "value"
  }
}
```

**Delivery.** Each delivery is a `POST` of this body:

```json
{
  "id": "a1b2c3d4-e5f6-7890-abcd-ef1234567890",
  "event": "invoice.created",
  "timestamp": "2026-09-21T10:30:00Z",
  "data": { }
}
```

`data` carries the event's own fields. With these headers:

| Header | Value |
|--------|-------|
| `Content-Type` | `application/json` |
| `X-Webhook-Event` | The event type |
| `X-Webhook-Delivery-Id` | A new GUID for **each attempt** |
| `X-Webhook-Signature` | `sha256=<hex>`: HMAC-SHA256 of the raw body, keyed with the webhook's secret. Sent only when a secret is set. |

The signature is a header, not a body field. Verify it against the raw bytes received, before
parsing.

**Retries and duplicates.** A response outside 2xx, or no answer within `timeoutSeconds`, is retried
after 2, 4, 8… seconds, up to `retryCount` attempts in all. So a receiver can see the same event more
than once. Deduplicate on the body's `id`: it is fixed per event and repeated on every retry and to
every subscriber. `X-Webhook-Delivery-Id` changes per attempt and cannot be used for that.

Every attempt is logged, and `GET /api/Webhook/deliveries` returns the log with each attempt's
response code and error.

---

### 27. Backups

**Base route:** `/api/Backup`  
**Auth:** Bearer + backup permissions

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/Backup` | `backups.view` | List all backups (paginated) |
| GET | `/api/Backup/{id}` | `backups.view` | Get backup details |
| GET | `/api/Backup/stats` | `backups.view` | Backup statistics |
| GET | `/api/Backup/capabilities` | `backups.view` | What this deployment can actually do — which backup and restore paths are available |
| GET | `/api/Backup/{id}/download` | `backups.view` | Download the backup file |
| POST | `/api/Backup` | `backups.create` | Create new backup |
| POST | `/api/Backup/{id}/restore` | `backups.restore` | Restore from one |
| DELETE | `/api/Backup/{id}` | `backups.delete` | Delete one |
| POST | `/api/Backup/reset-database` | **Admin role** | Reset the database |

> `POST /api/Backup/reset-database` is destructive and gated on the Admin **role** rather than on a
> backup permission. Check `/api/Backup/capabilities` before assuming a restore path exists in the
> environment you are pointed at.

**Create Backup Request:**

```json
{
  "backupType": "Full",
  "description": "Pre-deployment backup",
  "uploadToCloud": false
}
```

**Backup Stats Response:**

```json
{
  "totalBackups": 45,
  "successfulBackups": 43,
  "failedBackups": 2,
  "totalSizeBytes": 1073741824,
  "totalSizeFormatted": "1.00 GB",
  "lastBackupAt": "2026-04-01T06:00:00Z",
  "nextScheduledBackup": "2026-04-02T06:00:00Z",
  "backupsLast24Hours": 2,
  "backupsLast7Days": 14
}
```

---

### 28. Rate Limit Management

**Base route:** `/api/RateLimit`  
**Auth:** Bearer + permissions as noted

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/RateLimit` | `users.edit` | List all rate limits (`page` 1, `pageSize` 20, `blockedOnly`) |
| GET | `/api/RateLimit/client/{clientId}` | `users.edit` | Get client's rate limit info |
| GET | `/api/RateLimit/current` | ApiAccess | Get current request's rate limit status |
| GET | `/api/RateLimit/check` | ApiAccess | Check if request would be allowed (non-incrementing) |
| POST | `/api/RateLimit/block/{clientId}` | `users.edit` | Block a client |
| POST | `/api/RateLimit/reset/{clientId}` | `users.edit` | Clear a client: counter, window and block |
| POST | `/api/RateLimit/unblock/{clientId}` | `users.edit` | The same action under its original name |
| GET | `/api/RateLimit/blocked` | `users.edit` | Every client currently blocked |
| GET | `/api/RateLimit/stats` | `users.edit` | Totals across all clients |
| GET | `/api/RateLimit/config` | `users.edit` | The limits in force |
| PUT | `/api/RateLimit/config` | `users.edit` | Change them, without a restart — see below |
| POST | `/api/RateLimit/cleanup` | `users.edit` | Clear expired counters |

Rate limit administration is gated on `users.edit`, not on a rate-limit permission of its own —
there isn't one.

##### `reset/{clientId}` clears everything, and `unblock/{clientId}` is the same action

`requestCount` zeroed, the window restarted, and `isBlocked` / `blockExpiresAt` cleared — the
client can call again immediately.

The two paths are **one action with two routes**, not two implementations, so they cannot answer
differently. They used to be separate and had drifted: `reset` zeroed the counter and left the
block in place, so **resetting a blocked client left it blocked** — the one state anybody reaches
for reset in. An operator clearing a client and watching it stay shut out cannot tell a broken
endpoint from a client that is still hammering the API.

`reset` is the name to use. `unblock` stays because it is a version `1.0` route with clients that
may still call it, and this API keeps those working.

`totalBlockedCount` survives. It is the client's history rather than its current state, and it is
what says a client needs a conversation rather than another reset.

`404` on a client id that has no rate limit row, which is the answer for a client that has never
been counted — it does not create one.

##### `config` changes the limiter that actually returns 429

`GET` returns the limits in force. `PUT` changes them: the values are stored in `SystemConfigs` and
picked up by the ASP.NET Core rate limiter — the one that rejects requests — **without a restart**.

This is what the limits map onto:

| Field | Effect |
|-------|--------|
| `maxRequests` | Requests per client per window before `429`, on the `fixed` and `api` policies |
| `windowSizeSeconds` | Length of that window |
| `isEnabled` | `false` stops partitioning unauthenticated callers **per IP** — see the warning below |
| `whitelistedIPs` | Addresses exempt from rate limiting entirely |
| `whitelistedApiKeys` | `X-API-Key` values exempt from rate limiting. Exempts from *throttling* only, and grants no access: a key still has to be a real one under `Security:ApiKeys` to authenticate |
| `blockDurationMinutes` | How long `/api/RateLimit` blocks a client for. Does **not** affect the ASP.NET Core limiter, which does not block |

The stricter limit protecting the `auth` endpoints, and the queue depth, are deliberately **not**
settable here — they are deployment settings, and a write that never mentioned them leaves them
alone rather than resetting them.

**`isEnabled: false` widens the limit, it does not remove it.** With IP partitioning off, every
unauthenticated caller shares a single `anonymous` bucket — one limit for the whole internet, which
the first bot exhausts for every real customer. It is a diagnostic setting, not an off switch.

**A change gives every client a fresh window.** The limiter builds a client's partition once and
caches it, so the settings are folded into the partition key: changed settings mean a new partition
built with the new limits. That is what makes a change reach a client already being throttled — the
one it is usually being made for — at the cost of resetting everyone's current window. Limits move
rarely; a change that silently failed to apply would be worse.

**Propagation is not instant.** Each instance re-reads at most every 10 seconds, so allow that long
for a change to take everywhere. The instance that served the `PUT` applies it immediately.

**Refusals.** `maxRequests` outside 1–1,000,000, `windowSizeSeconds` outside 1–86,400,
`blockDurationMinutes` outside 0–43,200, or a `whitelistedIPs` entry that is not an IP address, are
refused with `400 RateLimit.InvalidConfiguration` and nothing is written. The bounds are not taste:
a permit limit of `0` makes the limiter throw while building a partition — on the request path, for
every request — so saving one would take the API down and no restart would clear it.

With nothing ever set, the configured values apply: `RateLimit:PermitLimit`,
`RateLimit:WindowSeconds` (defaults 100 and 60) and `blockDurationMinutes` 15.

**Blocked clients** — `GET /api/RateLimit/blocked` returns `List<ApiRateLimitDto>`, the same shape
the list endpoint returns, filtered to those currently blocked.

**Stats:**

```json
{
  "totalClients": 412,
  "activeClients": 38,
  "blockedClients": 2,
  "totalRequestsToday": 91744,
  "totalBlocksToday": 6,
  "averageRequestsPerClient": 222.7
}
```

**Config:**

```json
{
  "maxRequests": 100,
  "windowSizeSeconds": 60,
  "blockDurationMinutes": 15,
  "isEnabled": true,
  "whitelistedIPs": [],
  "whitelistedApiKeys": []
}
```

**Rate Limit Status Response:**

```json
{
  "clientId": "user:admin",
  "requestsInWindow": 45,
  "maxRequests": 100,
  "windowSizeSeconds": 60,
  "windowResetAt": "2026-04-01T10:31:00Z",
  "isBlocked": false,
  "blockedUntil": null,
  "remainingRequests": 55
}
```

---

### 29. SAP Settings

**Base route:** `/api/sap-settings`  
**Auth:** Bearer + Admin role

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/sap-settings` | Get current SAP settings (password masked) |
| PUT | `/api/sap-settings` | Update SAP connection settings |
| POST | `/api/sap-settings/test-connection` | Test SAP connectivity |
| GET | `/api/sap-settings/connection` | Whether the API may send requests to SAP: `{ "enabled": true, "updatedAtUtc": null }` |
| PUT | `/api/sap-settings/connection` | Turn the SAP connection on or off: `{ "enabled": false }` |

**The SAP connection switch.** Off, every request to the Service Layer is refused before it is sent,
exactly as an open circuit breaker refuses it. Endpoints that post to SAP answer `503` (or queue the
document, where they already queue while the circuit is open), and the posting jobs skip their pass.
Queued invoices, transfers and payments post by themselves once it is back on. Stored in
`SystemConfigs` (`SAP.ConnectionEnabled`), so no restart is needed. The node that saves it applies it
at once, and every other node re-reads it within 15 seconds. `/health/dependencies` reports SAP as
`Degraded` while it is off. Unsaved, it is on. This is separate from the `SAP:Enabled` configuration
flag, which only decides whether some jobs are scheduled.

**Update SAP Settings Request:**

```json
{
  "serviceLayerUrl": "https://sap-server:50000/b1s/v1",
  "companyDB": "SBO_Production",
  "userName": "manager",
  "password": "new-password",
  "testConnection": true
}
```

**Connection Test Response:**

```json
{
  "success": true,
  "message": "Connected successfully",
  "responseTimeMs": 245,
  "testedAt": "2026-04-01T10:00:00Z"
}
```

---

### 29a. SAP User Accounts

**Base route:** `/api/sap-users`
**Auth:** Bearer + `sapusers.view` / `sapusers.unlock` / `sapusers.change_password` (Admin holds all three)

The user accounts inside SAP Business One — the logins for the SAP client itself. These are **not**
this application's accounts, which are under [User Management](#12-user-management); a person may
hold one, the other, both or neither. Creating and removing SAP users stays in the B1 client,
because it is a licensing decision.

Both writes require the Service Layer account this application signs in as to be a SAP superuser.
SAP refuses them otherwise, and its refusal is passed through as the `detail` of the problem
details rather than translated.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/sap-users` | The SAP user accounts, with the count of those locked out |
| POST | `/api/sap-users/{internalKey}/unlock` | Clear SAP's lock on one account |
| POST | `/api/sap-users/{internalKey}/password` | Set a new password on one account |

**Query parameters (GET):**

| Parameter | Type | Description |
|-----------|------|-------------|
| `search` | string | Matched against both `userCode` and `userName`; omit to read all |
| `lockedOnly` | bool | Only the accounts SAP is currently keeping out |

**List Response:**

```json
{
  "items": [
    {
      "internalKey": 12,
      "userCode": "kmoyo",
      "userName": "Kudzai Moyo",
      "email": "kudzai@example.com",
      "isLocked": true,
      "isSuperuser": false,
      "lastPasswordChangedBy": "manager",
      "lastLogoutDate": "2026-09-18T00:00:00Z"
    }
  ],
  "totalCount": 1,
  "lockedCount": 1,
  "truncated": false
}
```

`truncated` is true when SAP held more accounts than one read returns (200). The two counts then
describe the page in hand rather than the company, and the caller should narrow with `search`.

**Unlock:** no body. The account is read back from SAP after the write, so a 200 means the account
really is unlocked rather than that SAP accepted the PATCH. An account that was not locked is
refused with `409 SapUser.NotLocked` — whoever cannot sign in is failing on something else, and
answering "done" would send them round the same loop.

**Change Password Request:**

```json
{
  "newPassword": "Ch33se!2026"
}
```

The password is never logged, never audited and never echoed back; the response is the account, with
the `lastPasswordChangedBy` SAP now records against it. SAP's own password policy decides what it
will accept, and its reason ("Password must contain at least one digit") is what a refusal carries.

Both writes raise an audit row — `UnlockSapUser` / `ChangeSapUserPassword` against entity type
`SapUser` — naming the signed-in user, resolved from their account rather than from the request's
name claim.

---

### 30. Desktop Integration

**Base route:** `/api/DesktopIntegration`  
**Auth:** Bearer + ApiAccess  
**Audit:** every **write** is written to the audit log by `DesktopIntegrationAuditFilter`, outcome
included. Reads are not — a till polls stock and queue state for as long as it is switched on, and
those rows would bury the ones worth reading. The three reads that show a shop's takings,
`GET /sales`, `GET /sales/analysis` and `GET /end-of-day/report`, log for themselves in their handlers
instead.

This controller supports stock reservations and queue-based invoice posting for the desktop application.

The filter's row names the endpoint and how it answered. Six calls write a second, fuller row from
their handler, because their subject is in the request body and the endpoint alone cannot name it:
`POST /sales` (the sale, its customer, warehouse, money and receipt — and whether the answer was a
replay rather than a new sale), `POST /invoices` (the SAP document, or that the invoice was deferred
to the queue instead), `POST /invoices/queued`, `DELETE /queue/{ref}` and
`POST /queue/{ref}/retry` (the status the entry was cancelled or retried from, which the queue does
not keep), and `POST /end-of-day/consolidate` (how many sales became how many SAP invoices).
`POST /sales/{ref}/post` already logged its own.

`end-of-day/consolidate` is also run by `EndOfDayConsolidationJob`. That run is audited too, with no
username, because no user raised it.

#### Stock Reservations

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/DesktopIntegration/reservations` | Create stock reservation (holds inventory) |
| GET | `/api/DesktopIntegration/reservations` | List reservations (`sourceSystem`, `status`, `cardCode`, `externalReferenceId`, `activeOnly` default **true**, `page` 1, `pageSize` 20) |
| GET | `/api/DesktopIntegration/reservations/{reservationId}` | Get reservation details |
| GET | `/api/DesktopIntegration/reservations/by-reference/{externalReferenceId}` | Find a reservation by the caller's own reference |
| POST | `/api/DesktopIntegration/reservations/confirm` | Confirm and post to SAP |
| POST | `/api/DesktopIntegration/reservations/cancel` | Cancel reservation |
| POST | `/api/DesktopIntegration/reservations/renew` | Extend a reservation before it expires |

Confirm, cancel and renew are **POSTs that take the reservation id in the body**, not verbs on
`/reservations/{id}` — there is no `PUT` or `DELETE` anywhere on this controller's reservations.

**Create Reservation Request:**

```json
{
  "externalReferenceId": "DESKTOP-INV-001",
  "externalReference": "Desktop Invoice",
  "sourceSystem": "DesktopApp",
  "documentType": "Invoice",
  "cardCode": "C0001",
  "cardName": "ABC Trading",
  "currency": "USD",
  "reservationDurationMinutes": 60,
  "requiresFiscalization": true,
  "priority": 1,
  "notes": "",
  "lines": [
    {
      "lineNum": 0,
      "itemCode": "PRD001",
      "itemDescription": "Widget A",
      "quantity": 10,
      "uoMCode": "Each",
      "warehouseCode": "WH01",
      "unitPrice": 25.99,
      "taxCode": "X1",
      "autoAllocateBatches": true
    }
  ]
}
```

> **Note:** Reservations hold physical stock for the specified duration (default 60 minutes). Stock is released if the reservation is not confirmed before expiry.

#### Invoice Queue

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/DesktopIntegration/invoices` | Reserve and confirm in one call, on the request |
| POST | `/api/DesktopIntegration/invoices/queued` | Queue an invoice for async posting (answers `202`) |
| GET | `/api/DesktopIntegration/queue/{externalReference}` | Check queue status by the caller's own reference |
| GET | `/api/DesktopIntegration/queue/by-reservation/{reservationId}` | Check queue status by reservation |
| GET | `/api/DesktopIntegration/queue` | The queue (`sourceSystem`, `limit` 100) |
| GET | `/api/DesktopIntegration/queue/review` | Queue entries needing a human look (`limit` 50) |
| GET | `/api/DesktopIntegration/queue/stats` | Queue counts |
| POST | `/api/DesktopIntegration/queue/{externalReference}/retry` | Retry a failed queue entry |
| DELETE | `/api/DesktopIntegration/queue/{externalReference}` | Drop a queue entry |

Queue entries are addressed by the caller's own `externalReference` throughout — there is no
server-side queue id in any of these routes.

The queue routes sit under `/queue`, **not** under `/invoices/queue*` — the invoice routes create,
the queue routes track.

#### Batch Validation

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/DesktopIntegration/invoices/validate` | Validate an invoice and its batch allocations. `autoAllocateBatches` defaults to `true` and `allocationStrategy` to `FEFO` |
| POST | `/api/DesktopIntegration/stock/validate` | Validate stock availability for a set of lines |

#### Reading documents back

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/DesktopIntegration/invoices/{docEntry}` | One invoice |
| GET | `/api/DesktopIntegration/invoices/by-docnum/{docNum}` | One invoice by DocNum |
| GET | `/api/DesktopIntegration/invoices/customer/{cardCode}` | A customer's invoices (`fromDate`, `toDate`) |
| GET | `/api/DesktopIntegration/invoices/date-range` | Invoices between two dates (`fromDate`, `toDate`, both required) |
| GET | `/api/DesktopIntegration/invoices/paged` | Invoices, paginated (`page` 1, `pageSize` 20) |
| GET | `/api/DesktopIntegration/invoices/{docEntry}/pdf` | An invoice as a PDF (`fiscalQrCode`) |
| GET | `/api/DesktopIntegration/credit-notes/by-docnum/{docNum}` | One credit note by DocNum |
| POST | `/api/DesktopIntegration/sales-orders/convert-to-invoice` | Convert a sales order |
| POST | `/api/DesktopIntegration/fiscal-transactions` | Sync a fiscal transaction back to the local projection |

`invoices/{docEntry}` and `invoices/customer/{cardCode}`, the till's two reads, send a foreign-currency
invoice in its own currency and say so in **`amountsCurrency`** (`"ZiG"`): every amount on it — header, lines,
`creditedAmount` on both — is then in that currency. The field is absent when the amounts are SAP's local
figures, US dollars: on every dollar invoice, and on a ZiG one with any amount that could not be stated in
ZiG. A client that cannot convert must not show the amounts of an invoice whose `docCurrency` is not US
dollars without it. The other invoice reads never send it, and their amounts are dollars.

The PDF route takes the QR payload as a **query parameter** rather than composing it — the desktop
already holds the fiscalised receipt and passes what it was given.

#### Stock

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/DesktopIntegration/stock/{warehouseCode}` | A warehouse's stock (`itemCodes`, comma-separated) |
| GET | `/api/DesktopIntegration/stock/{warehouseCode}/{itemCode}` | One item's stock |
| GET | `/api/DesktopIntegration/stock/{warehouseCode}/{itemCode}/batches` | Its batches |
| GET | `/api/DesktopIntegration/stock/{warehouseCode}/local` | The local snapshot (`snapshotDate`) |
| GET | `/api/DesktopIntegration/stock/{warehouseCode}/transfer-adjustments` | Transfers the stock ledger applied, one row per line with the document and time applied (`fromDate`, `toDate`: snapshot days, at most 92) |
| GET | `/api/DesktopIntegration/stock/{warehouseCode}/credit-returns` | Units credit notes put back on the stock ledger, one row per item of each credit (`fromDate`, `toDate`: ledger days, at most 92). Each row carries `ledgerDay` (the day the figure rose — the day of the credit, not of the sale), `returnedAt` (UTC), `itemCode`, `itemDescription`, `quantity` (positive), `creditNoteNumber` (`CN1753`), and the sale it reverses: `saleNumber`, `saleReference`, `saleDate`; and the credit's `reason`. A fiscalise-only credit returns nothing and is not listed |
| GET | `/api/DesktopIntegration/stock/monitored-warehouses` | Which warehouses are snapshotted |
| PUT | `/api/DesktopIntegration/stock/monitored-warehouses` | Replace that list (Admin); body `{ "warehouses": [...] }`, never empty |
| POST | `/api/DesktopIntegration/stock/fetch-daily` | Take today's snapshot now |
| POST | `/api/DesktopIntegration/stock/{warehouseCode}/refresh` | Shops: move the ledger to SAP's figure now, less unposted till sales — for a GRPO the ledger never saw; writes no movement rows. Vans: have TransferEventListener check SAP now so transfers since the morning load reach the ledger (`viaTransferListener`, `transfersApplied`/`Today`/`Pending`). A failed or missing snapshot is fetched again; 409 while one is being fetched or for an unmonitored warehouse |

#### Transfers

The transfer surface mirrors the invoice one: post directly, or queue and track. Note the queue for
transfers is `transfer-queue`, separate from the invoice `queue`.

| Method | Endpoint | Roles | Description |
|--------|----------|-------|-------------|
| POST | `/api/DesktopIntegration/transfers` | Admin, ApiUser | Post a transfer on the request |
| POST | `/api/DesktopIntegration/transfers/queued` | Admin, ApiUser | Queue one |
| POST | `/api/DesktopIntegration/transfers/validate` | (class) | Validate before posting |
| GET | `/api/DesktopIntegration/transfers/{docEntry}` | (class) | One transfer |
| GET | `/api/DesktopIntegration/transfers/warehouse/{warehouseCode}` | (class) | A warehouse's transfers, the last 90 days unless `fromDate` / `toDate` say otherwise |
| GET | `/api/DesktopIntegration/transfers/warehouse/{warehouseCode}/paged` | (class) | The same, paginated |
| GET | `/api/DesktopIntegration/transfers/warehouse/{warehouseCode}/date-range` | (class) | Transfers between two dates where the warehouse is either end of the header or of any line |
| POST | `/api/DesktopIntegration/transfer-requests` | (class) | Raise a transfer request |
| GET | `/api/DesktopIntegration/transfer-requests/items` | (class) | Items a till may request (SAP sales items, `OITM.U_SalesItem = 'Yes'`) |
| GET | `/api/DesktopIntegration/transfer-requests/{docEntry}` | (class) | One request |
| GET | `/api/DesktopIntegration/transfer-requests/warehouse/{warehouseCode}` | (class) | A warehouse's requests: those raised in the last 90 days (or since `fromDate`), and every one still open |
| GET | `/api/DesktopIntegration/transfer-requests/paged` | (class) | Requests, paginated |
| POST | `/api/DesktopIntegration/transfer-requests/{docEntry}/convert` | Admin, StockController, WashBay, DepotController, ShopStock | Authorise and generate the transfer |
| POST | `/api/DesktopIntegration/transfer-requests/{docEntry}/close` | Admin, StockController, WashBay, DepotController, ShopStock | Close without converting |
| GET | `/api/DesktopIntegration/transfer-queue` | (class) | The transfer queue (`sourceSystem`, `limit` 100) |
| GET | `/api/DesktopIntegration/transfer-queue/review` | (class) | Entries needing a look (`limit` 50) |
| GET | `/api/DesktopIntegration/transfer-queue/stats` | (class) | Queue counts |
| GET | `/api/DesktopIntegration/transfer-queue/{externalReference}` | (class) | One entry |
| POST | `/api/DesktopIntegration/transfer-queue/{externalReference}/retry` | (class) | Retry it |
| DELETE | `/api/DesktopIntegration/transfer-queue/{externalReference}` | (class) | Drop it |
| POST | `/api/DesktopIntegration/webhook/transfer-event` | (class) | Take a transfer event from SAP |
| GET | `/api/DesktopIntegration/transfer-listener/status` | Admin | Whether transfers are reaching local stock: the listener's SAP poll, its delivery queue, and what this API's ledger applied today (`recentDocumentCount` 20). Answers 200 with `reachable: false` when it is down |
| POST | `/api/DesktopIntegration/transfer-listener/check-now` | Admin | Make the listener poll SAP and replay waiting lines now rather than wait for its cycle; reports lines delivered, queued and still waiting |

#### Desktop sales and end of day

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/DesktopIntegration/sales/{reference}/credit-notes` | Saved fiscal credit notes for this sale, scoped to the caller's warehouse |
| GET | `/api/DesktopIntegration/sales/{reference}/credit-notes/prepare` | Read the original platform receipt and remaining creditable quantities; no SAP document required |
| POST | `/api/DesktopIntegration/sales/{reference}/credit-notes` | Persist and fiscalise a credit on the fiscalisation platform using a permanent request key, reason and selected line quantities |
| POST | `/api/DesktopIntegration/sales/{reference}/credit-notes/{id}/continue` | Continue a saved credit only if submission has not started |
| POST | `/api/DesktopIntegration/sales/{reference}/credit-notes/{id}/reconcile` | Read back the saved credit's fiscal status without resubmitting |
| POST | `/api/DesktopIntegration/sales/{reference}/credit-notes/requests` | A shop till asks the office for a credit (TillOperator, Cashier). Same body and checks as `POST .../credit-notes` plus an optional `note`; the lines are held but nothing is filed. Answers the saved credit with `status: "PendingApproval"`. Replaying the same `requestKey` and body answers the saved request and never issues it |
| POST | `/api/DesktopIntegration/credit-notes/{id}/approve` | Approve a till's request and issue it at once, as `continue` would (Admin). Body `{ "note": "..." }`, optional. A request somebody already decided is 409 |
| POST | `/api/DesktopIntegration/credit-notes/{id}/decline` | Decline a till's request (Admin). Body `{ "note": "..." }`, required, at most 500 characters. Frees the held lines and sends `DesktopCreditDeclined` to the sale's warehouse group |
| GET | `/api/DesktopIntegration/cash-up` | TillOperator, Cashier, CartVendor. The till's own cash-up sheet for `?date=` (yyyy-MM-dd, default today in CAT). See [Till cash-ups](#till-cash-ups) |
| PUT | `/api/DesktopIntegration/cash-up` | TillOperator, Cashier, CartVendor. The till keys its own count. See [Till cash-ups](#till-cash-ups) |
| GET | `/api/DesktopIntegration/credit-notes` | Every credit against a shop or vending sale, filtered by date, warehouse, source, fiscal and SAP status, with SAP-status counts and per-currency totals; scoped to the caller's warehouse. Credits against van sales are left out unless `sourceSystem` names a van source, which reads both van sources as one; they are listed at `GET /api/van-sales/credit-notes` |
| POST | `/api/DesktopIntegration/credit-notes/{id}/retry-sap` | Send a refused SAP credit memo again now and reset its attempt count (Admin, Manager). By id, so it serves a van sale's credit too |
| POST | `/api/DesktopIntegration/credit-notes/{id}/mark-raised` | Record the memo a person raised by hand for a `ManualInSap` credit. Body `{ "sapDocNum": 91001 }`. SAP is checked first: the memo must exist, not be cancelled, be for the sale's customer, and not belong to another credit. The credit becomes `Posted`, and the ledger stops holding its returned units (Admin, Manager) |
| POST | `/api/DesktopIntegration/sales` | Record a desktop sale. Optional `postingDate` (`yyyy-MM-dd`): the day the sale's SAP invoice is posted under — its posting (DocDate), due (DocDueDate) and document (TaxDate) date. Blank or today posts on the day of sale; a later day is refused; an earlier day is refused unless an admin has switched custom posting dates on for the business partner the account sells as (`sales/posting-date-policy`). The fiscal receipt and `docDate` keep the day of sale. **Split payments** (shop till only, while `DesktopSales:SplitPaymentsEnabled` is on — see `sales/payment-options`): `paymentMethod: "Split"`, `paymentReference: null`, and `payments`: 2–20 of `{ "paymentMethod": "Cash", "paymentReference": null, "amount": 20.00, "tendered": 25.00 }` — `amount` net of change and more than zero; `paymentMethod` Cash, Swipe, Ecocash or Innbucks; `paymentReference` required for Ecocash and Innbucks; `tendered` optional, at least `amount`, and above it for Cash only. `amountPaid` must equal the sum of each payment's `tendered`, or its `amount` where none was tendered. The amounts must come within 0.05 of the server's total; the Cash payment (else the largest) takes up the difference. Refusals are 400 ValidationProblemDetails: the request rules keyed by property (`Request.Payments`, `Request.Payments[1].PaymentReference`, …); `DesktopSales.SplitPaymentsDisabled` while the switch is off; `DesktopSales.PaymentsDoNotAddUp` past the tolerance, before any stock is taken. `payments` is left out of the idempotency hash when absent, so an older sale's retry still replays |
| GET | `/api/DesktopIntegration/sales/posting-date-policy` | Any signed-in account. Whether the caller's own till may choose a sale's SAP posting date (`allowCustomPostingDate`: the switch is on and covers the business partner the account sells as), the platform's business day (`todayCat`), who last changed it and when, and the setting as saved: the switch (`enabled`) and the business partners it covers (`businessPartnerCodes`, empty for every partner). Off until an admin saves it |
| PUT | `/api/DesktopIntegration/sales/posting-date-policy` | Admin. Switch custom posting dates for till sales on or off (`allowCustomPostingDate`), and choose whose tills it covers (`businessPartnerCodes`: up to 200 SAP card codes, empty for every partner). Either may be omitted to keep it as saved; at least one is required. Open tills are pushed `PostingDatePolicyChanged` with their own answer. Audited |
| GET | `/api/DesktopIntegration/sales/payment-options` | Admin, ApiUser, TillOperator, CartVendor, Cashier, ADR, Sales — the roles that may post a sale. How a till may take payment: `{ "splitPayments": false, "maxPayments": 20, "tenders": ["Cash", "Swipe", "Ecocash", "Innbucks"] }`. `splitPayments` is `DesktopSales:SplitPaymentsEnabled`; while it is false a sale sent with `payments` is refused, so a till should not offer the choice |
| GET | `/api/DesktopIntegration/sales` | The sales (`warehouseCode`, `cardCode`, `consolidationStatus`, `fromDate`, `toDate`, `page` 1, `pageSize` 50, `sourceSystem` — one source; without it or `sourceSystems` the list is the shop till and vending sales and leaves out both van sources, `KefalosVanSales` and `KefalosVanSalesOnline`, which are listed at `GET /api/van-sales/invoices` and still returned here when named; `search` — till reference, fiscal receipt number, customer code or name, or route customer code or name containing the text, ignoring case, or the sale number or SAP document number; a bare number is tried as both, and the prefixed form `INV10427` matches only the sale number; `sort` — `newest` (default), `oldest`, `total-desc`, `total-asc` or `customer`; `minTotal`/`maxTotal`, inclusive; `paymentDifference` — `any` (default), `exact`, `under` or `over`, comparing what was tendered with what was rung up; and the repeatable `warehouses`, `consolidationStatuses`, `fiscalizationStatuses`, `paymentMethods`, `sourceSystems` and `currencies`, which are the many-value forms of the filters above and are combined with them; `currencies` reads `ZWG` and `ZiG`, in any case, as one currency. `includeFacets=true` adds `facets` — for each of those six groups, every value and how many sales would match if it alone were selected, counted with that group's own selection lifted and every other filter still applied, with a blank column reported as `(blank)`, which the matching filter accepts, and ZiG under `ZIG` however the till spelt it — and `unfilteredCount`, what the period holds before any of them; both are absent (zero and null) otherwise. A shop-scoped caller naming any warehouse but their own is refused rather than narrowed, whichever form they use). Each row carries `saleNumber`, the short number the till prints on the customer receipt and the one a person names the sale by; `createdBy` (the account id the till captured it under) and `createdByName`, that account's holder, null when the id names no account; and `routeCustomerId`, `routeCustomerCode` and `routeCustomerName`, the van shop or vending vendor who bought, as the sale recorded them, null on a sale to an SAP business partner; and `postingDate`, the day the sale's SAP invoice was posted under when the till chose one other than `docDate` (see `sales/posting-date-policy`), null otherwise; and what has been credited back: `creditedAmount` (tax-inclusive like `totalAmount`, 0 when nothing has) and `creditNoteNumbers` on the row, and on each line `creditedQuantity` and `creditedAmount` (tax-inclusive, unlike a till sale's `lineTotal`), 0 on a line nothing was credited against. A till credit counts once ZIMRA has accepted it; a SAP memo counts against a sale that posted as its own invoice, and a cancelled memo does not. A client nets a sale as `totalAmount - creditedAmount`. Every row carries `payments`: a split sale's (`paymentMethod` `Split`) each `{ paymentMethod, paymentReference, amount, tendered }`, `amount` net of change; any other sale one payment of its tender and reference for `totalAmount`, `tendered` null. `paymentMethods` matches a split sale when any of its payments was in a tender named, and the payment-method facets count a split sale under each of its tenders, never under `Split` |
| GET | `/api/DesktopIntegration/sales/analysis` | Admin, Manager, Cashier, ApiUser. A period's takings, one section per currency, broken down by payment method (Cash, Swipe and Ecocash always listed; legacy spellings folded; `Not recorded` for none), day, hour in CAT, shop (`byWarehouse`, keyed by warehouse; a vending depot's warehouse — the one a vending cashier on that partner draws from — is labelled by its business partner's name and carries that partner as `businessPartnerCode`, null on any other row), business partner (`byBusinessPartner`, keyed by CardCode and labelled by the name the partner's sales carried, or the code where none did), source, operator and the best-selling items — `topItems`, the 25 best sellers of each line of business one after another, each row naming its `business` (`shops`, `vending` or `vans`) and sharing only against that business's lines, so an item two of them sell is two rows and no list ranks them together; `itemsByBusiness` gives each business's item count, quantity and line value — with each currency's sales count and takings over the same number of days just before (`previousFromDate`/`previousToDate`) under the same filters (`fromDate`, `toDate` — business dates, inclusive, default today, at most 366 days; `warehouseCode`, scoped exactly like the list; `sourceSystem` — one source; without it the shop tills and vending are read and both van sources, `KefalosVanSales` and `KefalosVanSalesOnline`, are left out, since van takings are analysed at `GET /api/van-sales/sales-analysis`; `paymentMethod` — one tender by its reporting name, `Not recorded` for none; `cardCode` — one business partner, narrowing within the caller's scope and echoed as `cardCode`). What was credited back is stated beside what was sold and never taken out of it: `creditsCounted` is true; each currency, tender, day, hour and breakdown row carries `creditedAmount` (VAT included, like `totalAmount`) and `netOfCredits`; the currency also `creditedSalesCount`, `fullyCreditedSalesCount` and `creditedQuantity`; each best seller `creditedQuantity`, `creditedNetAmount` (before VAT, like `netAmount`), `quantityAfterCredits` and `netAmountAfterCredits`. A credit counts against the day of the sale it reverses, once a till credit is fiscalised or a SAP memo is not cancelled. `includeMargin=true` adds gross profit — SAP's booked `GrssProfit` on the sales' own invoices, the management report's margin — to each best seller and each `itemsByBusiness` entry as `grossProfit` (negative is a loss), `costedNetAmount` (the value before VAT it was measured on, below `netAmount` while some of the item's sales are unposted) and `marginPercent`, with `margin` (`available`, `detail`) on the result; read from this API's copy of SAP's invoice cost (`SaleInvoiceCosts`, copied after hours by the `sale-invoice-cost-sync` job (every 15 minutes, 20:00–05:45 CAT), so a sale's margin appears from the evening it posted), never from SAP during the request; all null when not asked for, or for an item none of whose sales has reached SAP or been copied yet. `api/van-sales/sales-analysis` answers the same shape with `creditsCounted` false and every credited figure 0, unread. A split sale's money is read from its payments: under each tender its amount and a share of the VAT, so `byPaymentMethod` sums to the total; it counts once in `salesCount` and every other breakdown, and once under each of its tenders in `byPaymentMethod`, so those counts can add up to more than the sales. Its credit is shared across its tenders in proportion to what each paid. Filtered to one tender (`paymentMethod`), a split sale is in when any payment was, with only that tender's money — except in the item lists, which count its lines whole. The month-on-month, management report, review and WhatsApp report count split sales the same way |
| GET | `/api/DesktopIntegration/sales/month-on-month` | Admin, Manager, Cashier. Two calendar months of shop and vending sales side by side for the month-on-month report (`previousMonth`, `currentMonth` — yyyy-MM, or any day of the month; two different months, neither in the future). Counters only, as on `sales/analysis`, and scoped the same way. `places`: each shop and vending point that sold in either month, with `business` (`shops` or `vending`), `shopName` from the Shops table — for a vending point, its depot's business partner name (KEFBYC → "Cortina Bulawayo Vending") — `firstSaleDate` (the first day it ever sold on a till, so a month before it shows as partial) and `previousTradingDays`/`currentTradingDays`. `tenders`: per month, place, currency and normalised tender — `sales`, `gross` and `vat` (VAT included, sale totals), with `creditedSales`/`creditedAmount` beside them. `items`: per month, place, currency and upper-cased item code — `quantity` and `netValue` (before VAT, line totals) with credits already taken off, and `creditedQuantity`/`creditedNetValue` stating what was. Amounts are in the currency sold; each row's `perUsd` is SAP's rate on the days of its sales as units to 1 USD, so a month whose rate changed has a row per rate (null for USD, and for days with no rate). `rates`: that rate for each day with sales in another currency (`currency`, `day`, `perUsd`). Product groups and SAP item groups are applied by the caller |
| GET | `/api/DesktopIntegration/sales/management-report` | Admin, Manager, Cashier. The management sales report: the period against the same number of days just before it (`previousFromDate`/`previousToDate`), one section per currency, by day, channel, business partner (`byPartner`, keyed by CardCode — one warehouse can serve several partners), shop or depot (`byDepot`, keyed by warehouse; a shop labelled by its name, a vending depot by its business partner's name with `hint` "COR008 · KEFBYC", any other warehouse by its code with the partners it sold under as `hint`), cost centre, operator, payment method and vendor, with vendors who stopped buying, every item (average price, quantity and price change, units per sale, discount), SAP item groups, and item × partner and item × warehouse matrices — all four per line of business: each row carries `business` (`shops` or `vending`) and its share, change and margin are measured inside it, so an item both sell is two rows; `partners`, every business partner that sold under the caller's scope in either period (the filter's list, unaffected by the channel and partner filters); posting and fiscalisation health across the period; and gross margin from SAP's booked gross profit on the sales' own invoices (`margin.available` false when SAP could not be read). Same parameters and scope as `sales/analysis`, van sales left out in the same way, at most 186 days. What was credited back this period stands beside every sold figure, as on `sales/analysis`: `creditedAmount`/`netOfCredits` on the summary, each day and each breakdown row, and `creditedQuantity`/`creditedNetAmount`/`quantityAfterCredits`/`netAmountAfterCredits` on each item, item group and matrix cell. Rankings, shares, changes and margin stay on what was sold; the previous period carries no credits |
| GET | `/api/DesktopIntegration/sales/management-report/item` | Admin, Manager, Cashier. One item from the management report taken apart by business partner, shop or depot, vendor, channel, operator and day, with price, discount and SAP margin measured on that item's lines only (`itemCode` required; `fromDate`, `toDate`, `warehouseCode`, `sourceSystem`, `cardCode` as for the report; `business` — `shops` or `vending`, the `business` on the report's item row — confines it to that line of business). The summary, each day and each row carry the item's `creditedQuantity`, `creditedNetAmount`, `quantityAfterCredits` and `netAmountAfterCredits`, the same figures as its row on the report |
| GET | `/api/DesktopIntegration/sales/review` | Admin, Manager, Cashier. The business review: `sales/analysis` and `sales/management-report` for the same period read together, one section per line of business — shops, then vending; van sales are not reviewed — and within it one per currency, with each shop's hours, days, per-trading-day takings, first sale and short tender, the 25 best sellers with cumulative share and ABC class, items priced differently between shops of the same channel, trade-size counter sales, and `findings` — written from those figures and ordered `action`, `review`, `note`. `fromDate`, `toDate`, `warehouseCode` as for the management report, at most 186 days. Credits as on the two reports: the headline carries `creditedAmount`, `netOfCredits`, `creditedSalesCount` and `fullyCreditedSalesCount`, each shop `creditedAmount`/`netOfCredits`, each best seller the item credit figures, and each large sale `creditedAmount`, `creditNoteNumbers`, `netOfCredits` and `isFullyCredited`; each currency section `byPartner`, the management report's partner rows for that line of business; a `credits` finding (a `review` from 5% of takings) says how much was credited and what the sales stand at |
| GET | `/api/DesktopIntegration/sales/review/pdf` | Admin, Manager, Cashier. The same review as an A4 PDF (same parameters), with what was credited back and the net beside the takings |
| GET | `/api/DesktopIntegration/sales/review/schedule` | Admin. When the review is emailed (weekly, Mondays 07:00 CAT; monthly, the 1st 07:00), to whom, which admin it is read as, and the last period each was sent for |
| PUT | `/api/DesktopIntegration/sales/review/schedule` | Admin. Save the schedule (`weeklyEnabled`, `monthlyEnabled`, `recipients`); the saving admin becomes the account the scheduled review is read as. Takes effect on the next 07:00 run |
| POST | `/api/DesktopIntegration/sales/review/email` | Admin, Manager. Email the review now under the sender's scope: `cadence` `weekly` or `monthly` for the last complete period, or `custom` with `fromDate`/`toDate`; `recipients`, or the schedule's list when empty. One message per recipient, PDF attached |
| POST | `/api/DesktopIntegration/sales/{externalReference}/post` | Post one held sale to SAP now: a till or offline van sale as an invoice of its own, or an online van sale's receipt row — signed, refused by SAP — through its reservation, with fiscalisation off. `outcome` is `Posted` or `AlreadyInSap`; a refusal is a problem naming the sale and what is wrong with it |
| POST | `/api/DesktopIntegration/sales/{externalReference}/fiscalise` | Retry a failed sale's fiscalisation now (asks the device for an existing receipt first) |
| POST | `/api/DesktopIntegration/sales/post-batch` | Post a named set of held sales, one invoice each (`externalReferenceIds`, at most 50) |
| POST | `/api/DesktopIntegration/end-of-day/consolidate` | Consolidate the day's sales |
| GET | `/api/DesktopIntegration/end-of-day/report` | The day's report (`reportDate`): the shop till, vending and legacy desktop sales of that day. Van sales are left out, offline and online alike, and a day on which only vans sold answers 404. `totalSalesAmount` stays what was rung up; `totalCreditedAmount`, `totalNetOfCredits`, `creditedSalesCount` and `fullyCreditedSalesCount` say what was credited back on the day's sales (VAT included, counted on the day of the sale whenever the credit was raised), each business partner carries `creditedAmount`/`netOfCredits` and each sale `creditedAmount`/`creditNoteNumbers` |
| POST | `/api/DesktopIntegration/end-of-day/email-report` | Email it (`reportDate`) |
| GET | `/api/DesktopIntegration/vendors` | The vendors this account may invoice, for a cart-vendor till |

`POST .../sales` deduplicates on `externalReferenceId`, and **the status line says which answer you
got**: `201 Created` for a sale this request made, `200 OK` for one that already existed under that
reference. Resending an unconfirmed sale under the same reference is the supported way to retry, and
is what stops one basket becoming two invoices — but the reference is spent once a sale exists under
it. Sending a *different* basket under a reference that already has a sale is refused with
`409 Idempotency.RequestMismatch` rather than answered with the earlier sale.

Both were 201 until 10 September 2026, and the mismatch was only refused inside the idempotency
window, so a reference reused the next day was answered with the previous day's invoice under a 201
that a client could not tell from a creation. Sales created before that date carry no request
fingerprint and are still replayed without the comparison; the server logs when it does so.

**Posting is not consolidating.** Consolidating is the end-of-day run that folds a day's
legacy-desktop sales into one invoice per customer. The two posting routes send till, vending and van
sales to SAP as one A/R invoice each — the same thing the background pass does every minute, asked
for now. They exist because the pass gives up after a few attempts, and a sale it has parked is
invisible to every later pass; a person pressing Post has usually just fixed whatever SAP was
refusing, so the attempt cap is deliberately not applied. Nothing else is relaxed.

Both are **safe to send twice**. Each sale is claimed in `IDesktopSalePostGuard` — a durable,
cross-instance claim keyed on the sale's own external reference — before anything reaches SAP, so a
repeat is answered with the invoice the first attempt created rather than raising a second, and a
person pressing Post while the background pass is mid-post is refused rather than allowed to run
alongside it. That matters more here than the wording suggests: the customer already holds a ZIMRA
receipt, so a duplicate SAP invoice can only be undone by a manual credit note.

The batch answers **200 with a row per sale**, not a single status: each sale becomes its own SAP
document, there is nothing to roll back, and an all-or-nothing status could only misdescribe what
happened. Each row carries an `outcome` of `Posted`, `AlreadyInSap`, `InProgress` (another post holds
the claim), `Failed` (SAP refused it) or `NotPostable`, with `sapDocEntry`/`sapDocNum` where one
exists. A batch that outlives the caller's timeout keeps posting; re-sending it is the intended
remedy. An account that may not post the sales at all is refused the whole request rather than
reported row by row, because that is a statement about the caller and would be true of every row.

Which sales may be posted is decided by `DesktopSalePostEligibility`, and the sales list reports it
per row as `postRefusal` (null when the sale may be posted) so a client offers a button exactly where
the command would accept one. Both routes are additionally scoped to the caller's own shop, so a
shop-scoped account cannot post another shop's takings.

**A sale can be held rather than refused.** When a post leaves for SAP and no clear answer comes
back — a timeout, a dropped connection — SAP may hold the invoice without showing it yet, so the
sale is not sent again for `DesktopSalePosting:UnresolvedPostGraceMinutes` (van sales:
`VanSalesPosting:UnresolvedPostGraceMinutes`, both default 15). The sales list reports that as
`postHeldUntilUtc`: when the sale may be sent again, or null when it is not held. `lastPostingError`
keeps what the post actually failed with through the hold. A post requested inside the window is
answered `Failed` with a message naming the time the hold ends, and nothing is sent. The scheduled
pass leaves a held sale out of its batch until the hold ends, so SAP is asked about it once per hold
rather than once a minute; a person's request asks SAP straight away. A failure
before the invoice leaves — the SAP login, the invoice series lookup, an open circuit — holds
nothing, and the sale is retried on the next pass. The same holds for the desktop credit memo and
the daily incoming payment: a failed login before either is sent leaves no post marker, so the
payment is not held as unresolved and is retried on the next run.

**A credit is two documents, and ZIMRA comes first.** `POST .../credit-notes` files the fiscal credit
against the original platform receipt and answers as soon as that is settled; the SAP credit memo
follows on its own. That ordering is the opposite of every other document in this API, and it is
inherited from the sale: a till sale is fiscalised the moment it is rung up and posts to SAP hours
later, so between those two moments the receipt in the customer's hand is the only document that
certainly exists — and that is exactly the window in which somebody walks back in with the goods.

Each saved credit therefore reports both halves, and neither is inferred from the other. `status` is
the fiscal one — `Prepared`, `Submitting`, `Fiscalised`, `Rejected` or `ReconciliationRequired`, and
for a till's request `PendingApproval` until the office decides, then `Declined` or the issued credit's
status.
`sapStatus` is the back-office one:

| `sapStatus` | Meaning |
|--------------|---------|
| `Deferred` | The sale has not posted yet. The memo is raised automatically the moment it does. |
| `Posted` | SAP holds the credit memo; `sapDocNum` names it. |
| `Failed` | SAP refused it, or could not be asked. Retried by the sweep; `sapError` says why. A post that went out without a clear answer is not sent again until `DesktopSalePosting:UnresolvedPostGraceMinutes` (default 15) has passed, unless SAP shows the memo first. |
| `NotRequired` | The sale was excluded from posting, so SAP is owed nothing. |
| `ManualInSap` | The sale reached SAP inside a consolidated invoice, or its credited lines cannot be tied to the invoice's own lines. A person raises it, then records it with `mark-raised`. Until then the returned units stay on the stock ledger. |
| `FiscalOnly` | Created with `postToSap: false` against a sale already in SAP. ZIMRA holds the credit; no memo is ever raised and no units go back on the stock ledger. For fiscal corrections, such as a sale filed with ZIMRA twice. |

The request's `postToSap` is optional. `false` on a sale that has not posted still owes SAP the memo
(`Deferred`). `false` on a sale that has posted is `FiscalOnly`, and requires `saleInSap: true` — what
the form showed — so a form read before the sale posted is refused rather than taken to mean "SAP never
hears of this". `true` on a sale that has not posted is refused.

**A receipt is never credited past its total, counting credits filed elsewhere.** `prepare` answers
`remainingAmount` — the receipt total less credits saved here and less `source.externalCreditedAmount`,
the credit receipts found on the device under the customer's SAP credit memo numbers that reference
this receipt (listed in `source.externalCredits`). Creating a credit worth more is refused. For a sale
in SAP, a SAP read or device lookup that cannot answer refuses both calls rather than reporting no
credits; a sale with no SAP invoice is not checked.

**A shop till asks; the office decides.** A TillOperator, or a Cashier bound to a shop, cannot raise a
credit. It posts the same form to `.../credit-notes/requests`, and the credit is saved as
`PendingApproval`: its lines are held against the receipt exactly as a `Prepared` credit's are, but it
is not filed, not counted as credited anywhere, and `continue` and `reconcile` leave it alone. An
administrator approves it — it becomes `Prepared` and is issued in the same call — or declines it with a
reason: `Declined` holds nothing, like `Rejected`, and the till hears of it through `DesktopCreditDeclined`
on its warehouse group. The answer carries `requestedByName`, `decidedByName`, `decidedAtUtc`,
`decisionNote` and the credited `lines` (`lineNo`, `name`, `quantity`, `amount`). See
`docs/desktop-credit-notes.md`.

**Nothing is raised in SAP against a credit that is not `Fiscalised`.** A credit the device refused,
or one whose outcome nobody has established, never becomes a SAP document — which is why
`ReconciliationRequired` is worth resolving rather than leaving.

The memo is always based on the invoice (`BaseType`/`BaseEntry`/`BaseLine`), never standalone, so SAP
takes the batches from the document being credited; a batch-managed line with no batch selection is
refused and the whole document with it. It carries the credit's own `DCN-` number in `NumAtCard`,
which is what makes a retry find the memo a lost reply left behind rather than raise a second.
The credited units are returned to the shared stock ledger as soon as ZIMRA accepts the credit —
hours before SAP may see it — because those units never left the ledger through SAP in the first
place.

The vendor route takes **no business partner and accepts none**. It reads the code off the
signed-in account through `SellingAccountResolver` — the same value `POST .../sales` resolves
`vendorCode` against — so the list an operator picks from and the set the server will accept are one
filter over one value, and a till cannot reach another shop's vendors because it never names one.
Use `/api/route-customers` for the administrative view, which filters on a code the caller supplies
— and, because a vendor is not a route customer, needs `scope=vending` to list them at all.

#### Prices

A second price surface for the desktop, separate from [Prices](#9-prices).

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/DesktopIntegration/prices/pricelists` | The price lists (`forceRefresh`) |
| GET | `/api/DesktopIntegration/prices/pricelists/{priceListNum}` | One list (`forceRefresh`) |
| GET | `/api/DesktopIntegration/prices/pricelists/{priceListNum}/items/{itemCode}` | One item's price on one list |
| GET | `/api/DesktopIntegration/prices/business-partner/{cardCode}` | A customer's prices |
| POST | `/api/DesktopIntegration/prices/sync` | Sync prices (not special prices) |
| POST | `/api/DesktopIntegration/prices/special-prices/sync` | Sync the special prices |
| POST | `/api/DesktopIntegration/prices/pricelists/sync` | Sync the lists |
| POST | `/api/DesktopIntegration/prices/pricelists/{priceListNum}/sync` | Sync one list |

Note the spelling: this controller uses `prices/business-partner/{cardCode}` with a hyphen, where
[Prices](#9-prices) uses `businesspartner/{cardCode}` without one.

#### Tax

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/DesktopIntegration/tax/item-rates` | Every item's SAP VAT group and the rate charged for it, plus the rate an item this does not name falls to |

The till prices its own basket — it adds VAT on screen and prints VAT on a receipt before a sale has
been posted, and it does that offline — so it needs the answer `CreateDesktopSaleHandler` will reach.
This serves it from `SapItemTaxGroups`, the same table that stamps a sale line's tax code, mapped
through `Tax:RatesByTaxCode`: one source, so the basket and the invoice cannot disagree about an item.

The whole catalogue, not one warehouse's — the item master is not warehouse-scoped, and a receipt
reprinted for an item the shop no longer carries still has to state the VAT charged that day. An
empty `items` list means the Item Tax Groups sync (Web → Settings → Data Sync) has never completed; it is answered rather than
refused, and a client should keep whatever rates it already holds rather than fall back to the
standard rate for everything.

#### Stock write-offs (wastage reported at the till)

**Roles:** `TillOperator`, `Cashier` · **Permission:** `stock.writeoffs.request` · **Scope:** the
caller's shop warehouse (`User.ShopId` → `Shop.WarehouseCode`)

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/DesktopIntegration/write-offs/reasons` | The reasons a write-off may carry — the same answer as `GET /api/stock-write-offs/reasons` |
| POST | `/api/DesktopIntegration/write-offs` | Report wasted or damaged stock for the office to post or reject. `201` recorded, `200` with `alreadyRequested: true` on a resend |
| GET | `/api/DesktopIntegration/write-offs` | This shop's till reports of the last `days` days (1–90, default 30), newest first, with lines and the office's decision |

Nothing here reaches SAP. A report is saved as `Requested` and waits for somebody holding
`stock.writeoffs.post` to post it (`POST /api/stock-write-offs/{id}/post`) or reject it
(`POST /api/stock-write-offs/{id}/reject`). The request, the response and every error are described
under [Stock Write-offs → Reported at the till](#53-stock-write-offs).

To pick a batch, a till reads `GET /api/DesktopIntegration/stock/{warehouseCode}/{itemCode}/batches`
(above, under **Stock**), which any `ApiAccess` role may call for any warehouse.

---

### 30a. Trading Cut-off

**Base route:** `/api/trading-cutoff`
**Auth:** Bearer, Admin

The time of day from which a channel stops taking new transactions, until midnight CAT; the next day
opens on its own. Set per channel — `shops` (till sales), `vending` (cart vendor invoices) and `vans`
(van sales, van sales orders and order conversions) — with exceptions per sign-in account. Off for every
channel until an admin saves it. Changed from Web → Settings → Trading Cut-off.

Enforced where each transaction is taken, not here: `POST /api/DesktopIntegration/sales`,
`POST /api/vansales/order`, `POST /api/vansales/order/with-batches`, `POST /api/vansales/sales-order` and
`POST /api/vansales/order/convert-to-invoice`. A refused transaction is a `400` with the code
`TradingCutoff.Closed` and a message naming the time, and nothing is reserved, signed or posted. Three
things are never refused: a resend of a transaction already held (the same reference, or a conversion
already queued), a van sale that already carries a handset-signed receipt, and the offline van upload
(`POST /api/vansales/sales`), whose receipts already exist.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/trading-cutoff` | Each channel's `enabled`, `cutoffTime` (`HH:mm`, CAT) and `isClosedNow`; every account that sells in a channel (by role: TillOperator → shops, CartVendor → vending, Sales/ADR → vans) and any other account with an exception, with its `mode` (`FollowChannel`, `Exempt` or `CutOff`), own `cutoffTime` and `isClosedNow`; the server's `nowCat`; and who last saved it and when |
| PUT | `/api/trading-cutoff` | Save `channels` (`channel`, `enabled`, `cutoffTime` `HH:mm` after 00:00) and the complete list of account exceptions in `accounts` (`userId`, `mode`, optional `cutoffTime`; a `CutOff` with no time uses its channel's). An account left out follows its channel again. Audited. Answers as the GET does |

---

### 31. Customer Portal

**Base route:** `/api/CustomerPortal`  
**Auth:** Bearer + Admin role

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/CustomerPortal/generate-hash` | Generate a BCrypt password hash (development only) |

**Portal accounts are not created through this API.** `register` and `bulk-register` were removed: they
hashed a password, discarded it, created nothing and returned success anyway. Portal accounts live in
the Web app's database, which this API cannot reach, so an account written here is one the portal's own
login would never find.

Creating, suspending and resetting portal accounts — individually or in bulk — is done on the Web app's
**Customer Portal Management** page, which owns that table. `generate-hash` remains because it is useful
precisely for the reason the others could not work: it returns a hash to place in that other database
by hand.

---

### 32. Fiscalisation

**There is no fiscal proxy in this API.** Nothing under `/api/revmax/*` is exposed — those routes were
removed on 2026-08-10, and the temporary `GetInvoice`/`TransactMExt` routes added on 2026-10-31 went on
2026-12-08 with the rest of REVMax's code. Device status, licences, Z-reports, fiscal-day open/close and
the receipt archive are functions of the platform's own console, not of this API.

**The in-house platform is the only fiscal device.** It is the ZIMRA FDMS platform at
<https://fiscal.kefaloscheese.com/>, and everything new is filed there. REVMax (device 22862, a vendor
device on the LAN) filed everything before the switch on 2026-09-30. Its code was removed on 2026-12-08
and this API never calls it.

A document dated on or before `Revmax:LastFilingDate` (2026-09-30) is **not** filed on the platform:
REVMax may already hold it, the platform has never seen REVMax's receipts, and filing it would sign a
second receipt that cannot be withdrawn. The filing fails with `REVMAX_HISTORY_UNAVAILABLE` on every pass
(`RevmaxCutoverFiscalizationService`); check REVMax's records for such a document before fiscalising it
any other way. Credit notes against invoices REVMax filed are raised in SAP, where the console's legacy
originals register finds the original.

What follows describes the **platform**: how this API calls it, its `X-API-Key` and the settings
endpoints that manage it. The fiscal fields on an invoice and the fiscalise endpoint at the end are
provider-agnostic and are marked where they differ.

**How this API uses the platform**

| Purpose | Platform endpoint |
|---------|-------------------|
| Fiscalise an invoice or credit note already in SAP | `POST /api/sap/receipts/fiscalise` — takes only the SAP `DocEntry`; the platform reads the document from SAP itself |
| Fiscalise a desktop/POS invoice before it reaches SAP | `POST /api/receipts/submit` — full receipt payload |
| Read fiscal status back | `GET /api/receipts/check?deviceId=0&invoiceNo=…&receiptType=…` |
| Device configuration (QR base URL, serial, active taxes) | `GET /api/fiscal-config` — no `deviceId` unless one is pinned |
| Which devices the console has, for the Settings key test | `GET /api/devices/known` — needs a key with no device allowlist |
| What is already credited against an invoice, before a credit note approval adds a draft | `GET /api/receipts/credit-standing?invoiceNo=…&currency=…&total=…` — the preflight's RCPT035 figure, REVMax's own credits included for an invoice REVMax filed, and what ZIMRA's page shows credited beyond them (`unlistedCredit`, which is weighed against SAP's credit memos as the larger of the two, never added). `currency` and `total` are the SAP invoice's own; with them the platform also reads from ZIMRA a REVMax invoice nobody registered. The read can take up to 20 s. Asked under the SAP DocNum, then, unless the platform filed that itself, under the invoice's `U_Van_saleorder`, which is what a till, van or vending sale is filed under, without `currency` and `total`; needs a key with no device allowlist. If it does not answer, the approval weighs on SAP's credit memos alone and the drawer says so |

Authentication is an `X-API-Key` header. The key is configured as `Fiscalisation__ApiKey` and needs the
`receipt.submit`, `sap.fiscalise`, `device.read` and `activity.read` scopes, and no device allowlist — a
device-scoped key forces an explicit device id on every call, which breaks failover. `activity.read` feeds only
the Live transactions page. The platform cannot add a scope to a key it has issued: a key missing one is
replaced (issue a new key, install it under Settings → Fiscalisation, revoke the old one).

**Which device fiscalises**

`Fiscalisation__DefaultDeviceId` is unset by default and should stay that way: a submission that names no
device makes the platform try every device it has, in order, until one takes the receipt, and it only
moves on where it knows FDMS recorded nothing. The device that actually took it comes back on the
response, so the QR payload and the serial on the document follow the failover.

Zero means different things on the two kinds of call, which is why this API never sends it literally.
On a submission it means "any device". On a read it is a validation error — `GET /api/fiscal-config` and
`GET /api/fiscal-status` fall back to the console's own device only when `deviceId` is *absent*, and
answer `400 ValidationFailed` ("DeviceId is required and must be greater than 0") to an explicit
`deviceId=0`. `GET /api/receipts/check` is the exception that does take `deviceId=0`, meaning "search
every device".

"The console's own device" is the platform's `Fdms:DeviceId`, and a console that fiscalises across
several devices — production's does — leaves it unset, so leaving `deviceId` off is refused with the
same 400. The key test below therefore does not rely on it: with no device pinned it reads
`GET /api/devices/known` and then `GET /api/fiscal-config?deviceId=…` for the first of those devices
that answers (at most three), and only falls back to the unpinned read when the platform lists nothing.
`/api/devices/known` is served only to a key with no device allowlist, so a 403 there fails the test,
which is correct: a device-scoped key breaks failover.

**Managing that key**

**Base route:** `/api/fiscalisation-settings`
**Auth:** Bearer + Admin role

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/fiscalisation-settings` | Current fiscalisation settings; the API key comes back masked |
| PUT | `/api/fiscalisation-settings` | Store a new API key |
| POST | `/api/fiscalisation-settings/test-connection` | Check a key against the platform |
| GET | `/api/fiscalisation-settings/print-forms` | The business partners with a fiscal document type set |
| PUT | `/api/fiscalisation-settings/print-forms/{cardCode}` | Set a partner's document type: `Receipt48` or `InvoiceA4` |
| DELETE | `/api/fiscalisation-settings/print-forms/{cardCode}` | Return a partner to the A4 invoice default (204; 404 if none was set) |

**Document type by business partner.** A partner's till, vending and van sales (`KefalosShopTill`,
`KefalosVending`, `KefalosVanSales`, `KefalosVanSalesOnline`), and the till credit notes raised against
them, are fiscalised as the form set here. Every other document, and every partner with no row, is an
`InvoiceA4`. A van sale's partner is the van's own, not the shop's. `PUT` takes
`{ "cardName": "…", "printForm": "Receipt48" }` and answers the saved row:
`{ "cardCode", "cardName", "printForm", "updatedAtUtc", "updatedBy" }`. Only the two names are accepted.

The key is written into `web.config`'s `environmentVariables`, the same way SAP connection settings are,
so it survives a deployment without being committed. It is live once the app pool recycles, which
rewriting `web.config` triggers on its own. `GET` always reports the key the process is *running* with,
which is what makes a pending change visible.

**Settings Response:**

```json
{
  "enabled": true,
  "baseUrl": "https://fiscal.kefaloscheese.com/",
  "apiKeyMasked": "••••••••4e6f",
  "isConfigured": true,
  "defaultDeviceId": 0
}
```

**Update Request:**

```json
{
  "apiKey": "fsk_live_…",
  "testConnection": true
}
```

With `testConnection`, the key is read against `GET /api/fiscal-config` before being stored. A key the
platform *refuses* (401/403) is not stored and comes back as a validation error; a platform that cannot
be reached leaves the key stored with `connectionTestPassed: null`, because an outage says nothing about
the key. `POST /test-connection` with a blank or absent `apiKey` tests the key already in force.

**VAT Rate:** 15.5%, configured at `Tax:VatRate`.

**Fiscal fields on an invoice** — `isFiscalized`, `fiscalizationStatus`, `fiscalQrCode`,
`fiscalReceiptGlobalNo`, `fiscalVerificationCode`, `fiscalDeviceId`, `fiscalDay`, `fiscalizedAtUtc`.
These come from the local projection in `DesktopFiscalTransactions`, not from a live call. The invoice
PDF prints the verification code, fiscal day and device id beside the QR; when the projection has no QR,
the PDF download asks the fiscal device and fills all of them from its answer.

**This API composes the QR code.** The platform
returns neither the payload nor the verification code: the verification segment is the first 16 hex
characters of `MD5(deviceSignatureValue)`, appended to the device's `qrUrl` along with the device id,
receipt date and receipt global number. See `FiscalReceiptQrComposer`. (REVMax's device composed both itself for the receipts it filed before
the switch.)

**Triggering fiscalisation**

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/Invoice/{docEntry}/fiscalize` | Fiscalise a posted invoice |

Fiscal status is also reconciled in the background by `InvoiceFiscalStatusBackfillService`; there is
no longer an on-demand backfill endpoint.

---

### 33. Health

**Base route:** `/api/Health`

#### GET `/api/Health`

Health check endpoint. No authentication required.

**Response (200):**

```json
{
  "status": "Healthy",
  "timestamp": "2026-04-01T10:00:00Z"
}
```

#### Probes

These are **not** controller routes — they are `MapHealthChecks` registrations in `Program.cs`, all
anonymous, each selecting its checks by tag. A route sweep of the controllers will not find them.

| Endpoint | Tag | What it answers |
|----------|-----|-----------------|
| `GET /health/live` | `live` | The process is up |
| `GET /health/deploy-ready` | `deploy-ready` | Safe to cut traffic over to this deployment |
| `GET /health/ready` | `ready` | Ready to serve |
| `GET /health/dependencies` | `dependencies` | The downstreams, **SAP included** |

`/health/dependencies` is the only probe whose checks reach SAP, and it runs on the background
queue: it is meant for monitoring to poll, not for a person or a load balancer to block on. Point
liveness and readiness at the first three.

#### Realtime

| Endpoint | Description |
|----------|-------------|
| `/hubs/notifications` | The SignalR hub, on this service's own address — for callers inside the network |
| `/api/hubs/notifications` | The same hub, for callers arriving through the reverse proxy |

Both paths serve the one hub, and which to use is settled by where the caller sits rather than by
what it wants. The proxy routes only `/api` and `/swagger` here, so anything outside the network —
a till, for one — must use the `/api` path; the web app connects container-to-container and uses
the short one.

A hub is not a REST endpoint — connect with a SignalR client, not with `GET`. See
[Notifications](#25-notifications) for the REST side of the same feature.

A client joins `warehouse:{CODE}` for each `warehouse` claim on its token, so a till joins its
shop's or vending account's warehouse. Every two minutes the `transfer-arrival-alert` job reads the
SAP stock transfers created yesterday and today into those warehouses. For each transfer that moves
at least one item in, it sends `ReceiveNotification` (a `NotificationDto`, category
`InventoryTransfer`, `entityId` the transfer's DocEntry) to that warehouse's group, once per
transfer and warehouse (`TransferArrivalNotices`). This covers transfers raised anywhere, including
straight in SAP. These alerts are not stored as notifications, so a till that is closed when one is
sent misses it; the transfer still appears in its transfer list.

---

### 34. Van Sales

Van sales has **two API surfaces, and the difference between them is the hyphen**:

| Surface | Base route | Speaks | Callers |
|---------|-----------|--------|---------|
| Portal | `/api/van-sales` | This API's ordinary dialect — camelCase, plain bodies, RFC 7807 problems | The web app's `/van-sales/*` pages |
| Handset | `/api/vansales` | The legacy dialect — snake_case fields, a `{ success, error }` envelope, HTTP 200 on failure | The van sales handset (a separate repo) |

They are separate controllers on purpose. The handset dialect is fixed by builds already in the
field and is not free to change; the portal surface is a plain API and should stay one. Nothing
should be added to `/api/vansales` that a new caller would want.

#### Portal surface

**Base route:** `/api/van-sales`  
**Auth:** Bearer + `ApiAccess` policy, plus the per-endpoint permission below  
**Audit:** every **read** — the six reports, `routes`, `route-stops` and both `visits` endpoints — is
written to the audit log by `VanSalesPortalReadAuditFilter`, **query string included**, so the row says
whose figures were pulled, on which route, for which period. The writes already log from their
handlers and are not recorded twice.

| Method | Endpoint | Permission | Description |
|--------|----------|------------|-------------|
| GET | `/api/van-sales/compliance-report` | `vansales.attendance.view` | Departure compliance: a row per rep per trading day |
| GET | `/api/van-sales/performance-report` | `vansales.attendance.view` | What sold, by territory and route, by rep, by item, over time |
| GET | `/api/van-sales/adr-performance-report` | `vansales.attendance.view` | What each ADR ordered, followed to the van sales it became, and the ADRs' share of every van's |
| GET | `/api/van-sales/order-conversion-report` | `vansales.attendance.view` | How much of what the sales reps and ADRs ordered became actual van sales, by value and product, with a projection and areas to look at |
| GET | `/api/van-sales/sales-analysis` | `vansales.attendance.view` | The sales breakdown for the vans: takings by tender, day, hour, van, customer, channel, rep and item |
| GET | `/api/van-sales/coverage-report` | `vansales.attendance.view` | Who the vans are reaching and who they are losing |
| GET | `/api/van-sales/replenishment-report` | `vansales.attendance.view` | How well the depots are keeping the vans stocked |
| GET | `/api/van-sales/stock-report` | `vansales.attendance.view` | What each van carried, sold, and is still riding around with |
| GET | `/api/van-sales/routes` | any of `vansales.attendance.view`, `users.view`, `users.create_merchandiser_accounts` | The selling routes |
| POST | `/api/van-sales/routes` | `users.edit` or `vansales.routes.manage` | Create a route |
| PUT | `/api/van-sales/routes/{id}` | `users.edit` or `vansales.routes.manage` | Update a route |
| DELETE | `/api/van-sales/routes/{id}` | `users.edit` or `vansales.routes.manage` | Delete a route |
| GET | `/api/van-sales/route-stops` | any of `vansales.attendance.view`, `users.view`, `users.create_merchandiser_accounts` | The areas each route works, and when |
| POST | `/api/van-sales/route-stops` | `users.edit` or `vansales.routes.manage` | Add an area to a route's plan |
| PUT | `/api/van-sales/route-stops/{id}` | `users.edit` or `vansales.routes.manage` | Edit an area on a route's plan |
| DELETE | `/api/van-sales/route-stops/{id}` | `users.edit` or `vansales.routes.manage` | Drop an area from a route's plan |
| POST | `/api/van-sales/route-stops/reorder` | `users.edit` or `vansales.routes.manage` | Put one weekday's or cycle week's stops in order |
| GET | `/api/van-sales/telematics/vehicles` | `users.edit` or `vansales.routes.manage` | The fleet telematics vehicles, for assigning one to a route |
| GET | `/api/van-sales/fleet-audit` | `vansales.attendance.view` | The fleet over a period: a row per vehicle, each carrying its own days |
| PUT | `/api/van-sales/fleet/{registration}/business-partner` | `users.edit` or `vansales.routes.manage` | Link a vehicle to the van sales account whose takings it carries |
| GET | `/api/van-sales/truck-report` | `vansales.attendance.view` | The daily truck report: a row per route per day, and each route's period against its target |
| GET | `/api/van-sales/management-extras` | `vansales.attendance.view` | For the management report: a chosen set of products sold per truck per day, and the market breakages each truck brought back |
| PUT | `/api/van-sales/truck-days/{routeId}/{tradingDate}` | `users.edit` or `vansales.routes.manage` | The office's figures for a truck's day: fuel issued, account sales and the area worked |
| GET | `/api/van-sales/targets` | `vansales.attendance.view` | Every truck's sales target for one month: its own, or its daily target's month |
| PUT | `/api/van-sales/targets/{month}` | `users.edit` or `vansales.routes.manage` | Sets the trucks' sales targets for one month, VAT included |
| PUT | `/api/van-sales/route-days/{id}/mileage` | role `Admin` | Correct the odometer readings a rep typed on one trading day, keeping what they typed |
| GET | `/api/van-sales/visits` | `vansales.attendance.view` | A page of van sales calls, newest first |
| GET | `/api/van-sales/visits/report` | `vansales.attendance.view` | Time on the round, summarised per rep |
| GET | `/api/van-sales/invoices` | `invoices.view` | Invoices the van sales app created, with their ZIMRA and SAP state, newest first |
| GET | `/api/van-sales/invoices/{reference}` | `invoices.view` | One of those invoices by van order: its lines, receipt and posting history, and `postRefusal` / `fiscaliseRefusal` — why `POST /api/DesktopIntegration/sales/{reference}/post` and `.../fiscalise` would refuse it, null where they would not; the same rules Desktop Sales offers its buttons on; and `closeRefusal` / `signRefusal`, why `POST .../close` / `POST .../sign-and-post` would refuse it, null where they would not |
| POST | `/api/van-sales/invoices/{reference}/close` | role `Admin` (the account's own) | Close an online van sale that never signed as not a sale (body `{ "reason" }`, 5–500 characters), for a basket sold again under another van order or one that never left the van. Refused (409) once it has a receipt, is in SAP or its queue, may have been signed (unresolved), or is still holding stock while Pending. Releases a stock hold still standing; from then on a resend of its van order is refused before the device is asked, and the van invoice list and fiscalisation console no longer show it. The detail's `closeRefusal` says why it would be refused, null where it would not |
| POST | `/api/van-sales/invoices/{reference}/sign-and-post` | role `Admin` (the account's own) | Sign an online van sale the handset left unsigned, and post its invoice to SAP, from the office — for a sale whose request failed before it was signed or queued. A lapsed stock hold is checked against the van and taken back first (409 if the van no longer holds the goods; nothing is signed). Then, as a handset resend does, the device is asked for an existing receipt before it signs, and the invoice posts from the reservation dated the day of the sale. 200 with `outcome` `Posted` (receipt and SAP invoice) or `Signed` (SAP did not take it yet; the invoice queue posts it). 400 when the device refused, could not be reached (stock released, nothing signed) or could not say whether it signed (queued for review). Refused (409) once it has a receipt, is in SAP, has any invoice queue entry, was closed as not a sale, may have been signed (unresolved), has no reservation or a cancelled one, or is still holding stock while Pending. The detail's `signRefusal` says why it would be refused, null where it would not |
| GET | `/api/van-sales/credit-notes` | `invoices.view` | Credit notes raised against van sales invoices, with the invoice each reverses. A row raised at the till carries `creditId` and, once ZIMRA has accepted it, `creditSapStatus` — what `POST /api/DesktopIntegration/credit-notes/{id}/retry-sap` and `POST /api/DesktopIntegration/credit-notes/{id}/mark-raised` act on. Credits against online van sales are listed as well as offline ones |

`/api/van-sales/routes` takes **any one** of its three permissions, not all three. It has two
unrelated callers — the compliance report's filter and the user editor, where assigning a rep to a
route is part of editing the user — and gating it on van attendance alone empties the editor's route
picker for anyone who administers users without overseeing vans. Silently, because the portal
service swallows the failure and returns an empty list.

**Dates.** Every report here takes **CAT trading days**, not instants: a van's day belongs to the
van, not to the server's zone, and the reports have to count days the same way or a supervisor
reading two of them side by side sees different figures. `visits` is the exception — it filters on
the check-in instant and normalises what it is given to UTC.

The five reports read the same fact stream, so they agree by construction on a period's takings and
its productive calls. Each defaults its own window, and they are not the same: 30 days back for
performance and replenishment, 90 for coverage, 14 for stock.

##### GET `/api/van-sales/compliance-report`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | today − 30 days | Inclusive CAT trading day |
| `toDate` | today | Inclusive CAT trading day |
| `userId` | — | One rep by id; every rep when omitted |
| `routeCode` | — | One route. Days with **no departure record are excluded** when this is set, because nothing on a loose visit says which route it belonged to |

**Response:** `DepartureComplianceReportResult`. Rates are fractions (0.97), not percentages, and are
**null rather than zero** where the day has no denominator — a CCR of 0% and "we cannot say" are
different findings. Summary rates are recomputed from the period's totals, not averaged across days.

Each day also carries `telematics` — what the vehicle did, beside what the rep recorded. It is
**null if and only if fleet telematics is switched off for the whole report**; when the feature is
on, every day carries one, including days whose truck could not be looked up. That makes "the
feature is off" and "this van has no data" structurally different rather than a convention:

| `match` | Meaning |
|---|---|
| `NoRegistration` | Neither the day nor the rep's route names a truck |
| `NotInFleet` | A truck is named but the provider does not hold it — a typo, or a vehicle sold |
| `Matched` | Looked up. Whether it reported is `hasRollup`, and whether the read succeeded is `movementRead` |

`firstIgnitionOn` and `firstDeparture` are **different questions** and both are given.
`verifiedDeparture` is the second falling back to the first, and `effectiveDeparture` is that
falling back to the rep's own `timeOut` — which is the time a late departure is judged against.
The gap between ignition and departure is real: measured across five days on one truck it ran from
eighteen minutes to five and a half hours, because a driver warming a diesel or pulling a fridge
down to temperature turns the key long before the van goes anywhere.

`distanceKm` is the provider's own figure, never the difference of the two odometer readings —
a vehicle can report a distance of zero with an end reading below its start. Treat it as
meaningless when `odometerReset` or `terminalChanged` is true.

The result carries a `telematics` status of its own — `enabled`, `configured`, `ready`,
`lastSyncedAt`, `coveredFrom`, `coveredThrough` and `reason`. **`reason` is a sentence to print
verbatim** and is null when everything is in order: an absent vehicle column has four different
causes and each needs a different thing done about it, so the caller is told which rather than
left to compose an explanation. When `ready` is false the per-day `telematics` records are still
present but carry no figures, because a projection that has only backfilled to September must not
answer for July — rendering July as "the van never moved" reads as a finding.

```json
{
  "fromDate": "2026-07-18T00:00:00",
  "toDate": "2026-08-17T00:00:00",
  "days": [
    {
      "vanRouteDayId": 812,
      "userId": "8f14e45f-ceea-467a-9575-1f2b3c4d5e6f",
      "username": "tmoyo",
      "fullName": "T Moyo",
      "tradingDate": "2026-08-15T00:00:00",
      "territory": "Harare North",
      "routeCode": "HN02",
      "routeName": "Harare North 2",
      "truckRegNo": "AEK 4471",
      "timeOut": "2026-08-15T06:40:00",
      "timeIn": "2026-08-15T17:12:00",
      "plannedCustomerCount": 32,
      "customersVisited": 29,
      "productiveCalls": 24,
      "truckKey": "VAN010",
      "truckPlannedCustomerCount": 32,
      "truckCustomersVisited": 29,
      "truckProductiveCalls": 24,
      "pcrCalls": 29,
      "rtiOut": 40,
      "rtiReturned": 38,
      "systemCash": 1840.00,
      "systemEcocash": 320.00,
      "systemInnbucks": 0,
      "systemOther": 150.00,
      "systemUntendered": 60.00,
      "systemTotalSales": 2370.00,
      "declaredCash": 1845.00,
      "declaredEcocash": 320.00,
      "declaredInnbucks": null,
      "currency": "USD",
      "newCustomers": 1,
      "startingMileage": 84210,
      "closingMileage": 84357,
      "areaName": "Guruve, Mvurwi",
      "hasDayRecord": true,
      "isClosed": true,
      "notes": null,
      "callComplianceRate": 0.90625,
      "productiveCallRate": 0.8275862068965517,
      "averageOrderValue": 98.75,
      "kilometresTravelled": 147,
      "declaredTotal": 2165.00,
      "systemDeclarableTakings": 2160.00,
      "declaredVariance": 5.00,
      "declaredShortfall": null,
      "declaredOverage": null,
      "rtiOutstanding": 2,
      "telematics": {
        "registration": "AEK4471",
        "match": "Matched",
        "hasRollup": true,
        "movementRead": true,
        "odometerRead": true,
        "firstIgnitionOn": "2026-08-15T06:12:00",
        "firstDeparture": "2026-08-15T07:05:00",
        "lastIgnitionOff": "2026-08-15T17:08:00",
        "departureLatitude": -17.79,
        "departureLongitude": 31.03,
        "ignitionCycleCount": 11,
        "drivingMinutes": 264,
        "idleMinutes": 91,
        "distanceKm": 151,
        "odometerReset": false,
        "terminalChanged": false,
        "vehicleStateLabel": null,
        "verifiedDeparture": "2026-08-15T07:05:00",
        "isVerified": true,
        "didNotMove": false
      },
      "effectiveDeparture": "2026-08-15T07:05:00",
      "departureIsVerified": true,
      "departureDiscrepancyMinutes": 25,
      "odometerDivergenceKm": 4
    }
  ],
  "summary": {
    "dayCount": 22,
    "plannedCustomerCount": 704,
    "customersVisited": 631,
    "productiveCalls": 512,
    "pcrProductiveCalls": 512,
    "pcrCalls": 631,
    "totalSales": 47320.00,
    "newCustomers": 14,
    "kilometresTravelled": 3180,
    "callComplianceRate": 0.8963068181818182,
    "productiveCallRate": 0.8114104595879556,
    "averageOrderValue": 92.42
  }
}
```

**The CCR and PCR are the truck's, not the rep's.** Each truck carries two reps under one van
account (`AssignedBusinessPartnerCode`), and they take turns through the day: one may check in and
the other write the invoice. So the rates come from the `truck…` fields, pooled across both reps on
that truck-day, with each shop counted once and the truck's plan read once. Both reps' rows show the
same rates. `plannedCustomerCount`, `customersVisited` and `productiveCalls` stay the rep's own.
`truckKey` is an opaque key that groups the rows of one truck. A rep with no van account is a truck
of one.

**The PCR divides by `pcrCalls`.** `pcrCalls` is the shops either rep checked into, plus the shops
that bought without a check-in, because a sale proves the call was made. So `productiveCallRate`
cannot pass 1.0, and a missing check-in still counts against the truck in the CCR. A truck-day with
no check-ins has `pcrCalls` 0 and no PCR. The summary counts each truck-day once. Its
`plannedCustomerCount` and `customersVisited` are the trucks' totals, and its `pcrProductiveCalls`
and `pcrCalls` cover only truck-days with check-ins.

The van sales performance and coverage reports measure their call rates the same way. Every row
that shows a strike rate carries the `pcrProductiveCalls` / `pcrCalls` pair. Their `plannedCalls`,
route-level `calls` and `kilometresTravelled` are counted once per truck-day. `plannedCalls` is the
days' rounds, as above. The performance report's routes carry `callsAgainstPlan` beside it, the
check-ins that count towards those rounds, and their CCR is `callsAgainstPlan` over `plannedCalls`;
the coverage report's pair is `plannedCalls` and `callsAgainstPlan` already. The performance
report's routes table puts a rep who sold without tapping Start Day on the route their truck-mate
opened. Only truck-days that nobody on the truck opened fall under "No departure record".

**Every system total includes VAT.** An online van sale is stored before tax, as SAP is given it,
and an offline one as the customer paid it. Both are reported as paid: an online sale takes its
signed receipt's total, or failing that is grossed up from its lines at each line's VAT rate. Until
2026-10-13 the online half was reported as stored, so a van that sold only online read 13.4% under
the cash its rep declared.

`startingMileage` and `closingMileage` are odometer readings in kilometres, as the rep typed them or
as an Admin corrected them, and `kilometresTravelled` is the difference. Every reading is
kilometres; nothing converts. `mileageCorrection` is null on a day no Admin has corrected; where it
is set it holds `startingCorrected`, `recordedStartingMileage`, `closingCorrected`,
`recordedClosingMileage` (what the rep typed), and the latest correction's `correctedAt` (CAT),
`correctedBy` and `reason`, with the number of `corrections`. `areaName` is the area the day was
opened for: what the handset named, or the route's stops for the weekday.

**The CCR is measured against the day's round, not the truck's whole customer list.** A truck's
list is every shop it trades with across the week; West 1 held 286 and calls on about sixty a day, a
different sixty each weekday, so against the list a perfect Thursday scored 21%. The round for a
truck-day is the shops that are scheduled for that weekday (`RouteCustomerVisitDays`) or that the
truck checked into or sold to on an earlier day in the same area, over the previous 13 weeks, less
any shop since deactivated. A town truck's area is its stops for the weekday; an upcountry trip's
is whatever the rep or the office named. Where the stops send a truck to one area on several weekdays
(the CBD truck is in "CBD town" from Wednesday to Friday), each weekday is a round of its own: an
earlier Thursday does not add its shops to Wednesday's round.

An upcountry truck's shops can be scheduled for a weekday of one of its trips. Nothing records which trip a
week is, so it is the one that holds more of the shops the truck called on from that Monday up to the day than
any other trip does. The round is then that trip's shops for the weekday and no others; a shop the trip has on
two days is due on the second only if it was not called on already. While no trip is ahead, the day is
measured as if there were none.

- `planBasis` is `Round` when the row was measured that way. `truckPlannedCustomerCount` is then
  the size of the round and `truckCustomersVisited` the check-ins at shops on it, so the rate
  cannot pass 100%. A shop outside the round that was checked into is still a call and is still in
  the PCR.
- `planBasis` is `List` when no round can be named: the first day ever in an area, or an upcountry
  day nobody has named. The figures are then the whole list at Start Day and every check-in, as
  before. That rate reads low and is not a call completion rate; the portal shows it muted and does
  not mark it under target.
- A period's CCR, here and on the performance, coverage and truck reports, is over the truck-days
  with a round where any has one, and only otherwise over the days on the list. The two are never
  added together: one day on a list of three hundred would outweigh four rounds of sixty.

`plannedCustomerCount` and `customersVisited` are the rep's own and are unchanged: the list as
counted at Start Day, and every shop that rep checked into.

**The cash variance is measured against `systemDeclarableTakings`, not `systemTotalSales`.** The
declaration has three boxes — cash, ecocash, innbucks — and the handset offers no fourth, so two
kinds of takings can never appear in `declaredTotal` however honest the rep is:

| Field | What it is | Effect on the variance |
|-------|-----------|------------------------|
| `systemOther` | A named tender with no column — a card swipe, chiefly | None. It settles at the terminal, so the rep never carried it and cannot declare it |
| `systemUntendered` | A sale that named no tender at all, from a handset built before the payment picker | Sets the tolerance. It may well have been cash the rep counted, so it can excuse an over-declaration up to its own value |

`declaredVariance` is `declaredTotal - systemDeclarableTakings`. Read the two findings rather than
the raw variance, because each already allows for the above and both are null when there is nothing
to report:

- `declaredShortfall` — declarable money the rep did not count back. The figure to chase. An
  untendered sale never excuses one: unrecorded money only ever added to what was in their hand.
- `declaredOverage` — money counted back that the day cannot account for even after allowing every
  untendered sale to have been cash they collected. Usually a sale that was made and never recorded.

Until 2026-08-18 the variance subtracted `systemTotalSales`, so any rep whose day included a swipe
or an untendered sale was reported short by exactly the money they had no way to declare.

##### GET `/api/van-sales/performance-report`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | today − 30 days | Inclusive CAT trading day |
| `toDate` | today | Inclusive CAT trading day |
| `userId` | — | One rep by id; every rep when omitted |
| `routeCode` | — | One route. Sales whose rep opened no departure record are excluded when set, for the reason the compliance report gives |
| `topItems` | `50` | How many items to rank. **Zero or less returns all of them**, not none |

**Response:** `VanSalesPerformanceReportResult` — the period cut by territory and route, by rep, by
item and over time, with the price actually achieved per item and the shape of the drops.

##### GET `/api/van-sales/adr-performance-report`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | today − 30 days | Inclusive CAT trading day |
| `toDate` | today | Inclusive CAT trading day |
| `userId` | — | One ADR by id. Narrows the rows and adds `detail`; every share is still measured against every van |
| `topItems` | `25` | How many of the one ADR's ordered items `detail` ranks. **Zero or less returns all of them** |
| `compare` | `true` | Also measure the period before for `conversion.previous`: the same days of the month before when the period starts on the 1st, otherwise the same number of days just before it |

**Response:** `AdrPerformanceReportResult` — `overall` (ADR accounts, how many were active, the ADRs'
order counts, and per currency the ADRs' order and sales value against every van rep's) and `adrs`, one
row per ADR: days active, order counts (`inSap`, `fulfilled`, `pending` = not yet in SAP, `cancelled`),
shops ordered for and sold to, order and sales totals per currency, and per-currency shares. An ADR is a
user with role `ADR`; "every van" is every `ADR` and `Sales` account. A van sales order is a `Mobile`
order raised by one of them, dated by the CAT day of `OrderDate`; cancelled and rejected orders are
counted but carry no value. Sales read through `VanSalesFactReader`, so they match the performance
report. Orders and sales are never added together — a converted order's invoice is a sale. Inactive
ADRs are listed only when the period holds something of theirs. Page: `/van-sales/reports/adr-performance`.

`calls` / `productiveCalls` (on `overall` and each row) give the strike rate: calls are the shops an ADR
checked in at on the van app (`TimesheetChannel.VanSales`), one per shop per day, and are null when
nothing was visited; a productive call is a shop that ordered or bought that day. `ordersByChannel`
widens the whole beyond the vans: every sales order raised in the period from any source, split by the
raiser's role today (`ADRs`, `Van sales reps`, `Merchandisers`, `Sales reps`, `Office and other staff`,
`Customer ordering app`, `Not attributed`), with each group's value and share per currency; cancelled and
rejected orders are out of both. `detail`, with `userId` only, holds that ADR's `shops` (orders and van
sales per shop, side by side), `items` (ordered, ranked on lines then shops) and `orders` (the newest 500;
`ordersNotListed` counts the rest). `caveats` says what the figures cannot see — orders in SAP but not
marked fulfilled (an order invoiced straight in SAP B1 never updates the local row), unpriced orders, and
ADRs with no visits, orders with no linked invoice, orders from the last two days still waiting for one —
and is empty when there is nothing to say.

`conversion` follows every ADR order to the van sale it became. The link is the invoice queue entry a van
conversion writes (`InvoiceQueue.SalesOrderId`, with the sale's reference); the sale is read through
`VanSalesFactReader` by that reference, so an order invoiced after the period still counts. Each order ends
in one outcome — `Invoiced in full`, `Short-supplied` (fewer units invoiced than ordered, compared by item
code and valued at the order's own prices), `Repriced`, `No linked invoice` (in SAP or marked fulfilled
with no van invoice traced — an order invoiced directly in SAP B1 lands here), `Not yet in SAP` or
`Cancelled`. Per currency, `ordered − invoiced` equals `shortSupplied + repriced + noLinkedInvoice +
notYetInSap + cancelled`. Both sides include VAT. `overall` covers every ADR; `adrs` (with route),
`days`, `shops` (including shops visited and never ordered for), `items` (ordered against supplied) and
`orders` (the ledger, every order) follow `userId`. `vanSales` / `adrLedVanSales` are the serving vans'
takings in the period and the part from ADR orders, for the share. `previous` holds the comparison
period's `overall` and `adrs`, without gross profit.

##### GET `/api/van-sales/order-conversion-report`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | today − 30 days | Inclusive CAT trading day the order was captured on |
| `toDate` | today | Inclusive CAT trading day |
| `role` | — | `Sales` or `ADR` narrows the orders followed to that raiser; anything else is a 400 |
| `userId` | — | Narrows the orders followed to one rep or ADR |
| `compare` | `true` | Also measure the period before for `previous`, chosen as the ADR report chooses it |

**Response:** `OrderConversionReportResult` — every van sales order (a `Mobile` order raised by a `Sales`
or `ADR` account, role compared trimmed and case-blind) followed to the van sale it became, exactly as the
ADR report's `conversion` follows ADR orders (same outcomes, same VAT-inclusive money, same invoice-queue
link), so an ADR's figures agree on both. `overall` is the orders in scope; `raisers` splits every van order
into `Sales` and `ADR`, whatever `role`/`userId` say; `reps` is one row per rep with orders, with role and
assigned route. `salesMix` is every van sale in the period (sale-dated) split into the part a converted
order became — `fromSalesRepOrders`, `fromAdrOrders`, `fromOtherOrders` (customer app, office) — and
`direct`, sold with no order. `products` sets units ordered on live orders against units delivered on
invoiced ones (capped at what each order asked for), short, and still on orders with no invoice, per item
with the split by raiser and the converted value at the order's prices. `days`, `shops` and `orders` (the
newest 1,000; `ordersNotListed` counts the rest) carry the raiser too. `projections`, one per currency:
the settled conversion (orders two or more days old), what open orders should still bring, and the rest of
the month (the next month instead when under a week of this one is left, with `projectedMonth*` still
closing the current month) at the period's pace over the weekdays the reps order on, with the upside at 90% conversion and the weekly trend in points a week.
`attention` lists what a manager should look at, `high`/`medium`/`low`, with the value at stake in the
lead currency and a `focus` naming the part of the page that shows it. Page:
`/van-sales/reports/order-conversion`.

##### GET `/api/van-sales/sales-analysis`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | today − 29 days | Inclusive CAT trading day |
| `toDate` | today | Inclusive CAT trading day |
| `warehouseCode` | — | One van's warehouse; every van when omitted |
| `paymentMethod` | — | One tender by its reporting name; `Not recorded` for sales that named none |
| `includeMargin` | `false` | Adds SAP's booked gross profit to each item and to `itemsByBusiness`, matched on the invoice each sale was posted as (the reservation's `SAPDocEntry` online, the desktop sale's offline); read from this API's copy of SAP's invoice cost, copied after hours (20:00–05:45 CAT) so a sale's margin appears from the evening it posted, never from SAP during the request |

**Response:** `DesktopSalesAnalysisResult`, the desktop analysis's shape, so `/van-sales/reports/sales-breakdown` is the desktop breakdown page. The breakdowns mean the van's own thing: `byWarehouse` is the van, `byBusinessPartner` the route customer (never the document card, which is the van's own account), `bySource` `online`/`offline`, and `byOperator` the rep. Reads both tables through `VanSalesFactReader`, so online sales are counted — the desktop analysis cannot see them. VAT is known on offline receipts only; an online sale's is on its SAP invoice.

##### GET `/api/van-sales/coverage-report`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | today − **90** days | Inclusive CAT trading day |
| `toDate` | today | Inclusive CAT trading day |
| `userId` | — | One rep by id |
| `routeCode` | — | One route. Sales with no departure record are excluded when set |
| `lapseDays` | `90` | How long a shop may go without buying before it counts as lapsed |
| `granularity` | `Month` | `Week` or `Month` — how the churn and rate series are bucketed |

**Response:** `VanSalesCoverageReportResult` — rate trends, the shops on the books that were not
reached, outlet churn, the win-back register, route concentration, and how the location record is
holding up.

`lapseDays` is deliberately **not** the route-customer pages' dormancy threshold; that one answers a
narrower question about a single shop. The report also reads further back than the period it covers:
the opening state needs a full lapse window behind it, and telling a genuinely new outlet from a
returning one needs an unbounded look at when each shop first bought.

##### GET `/api/van-sales/replenishment-report`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | today − 30 days | Inclusive CAT trading day |
| `toDate` | today | Inclusive CAT trading day |
| `vanWarehouseCode` | — | One van's warehouse; every van when omitted |
| `depotWarehouseCode` | — | Requests drawing on one depot, and the idle vans it supplies; every depot when omitted |

**Response:** `VanReplenishmentReportResult` — whether each van got what it asked for, how long it
waited, and what it is still going without.

- The figures describe requests **raised** in the period. `unfilled` is every request still open
  **today**, whatever the period, each with a `cause`: `AwaitingDecision`, `Posting`,
  `ApprovedNeverPosted`, `DepotShort`, `StockUnread`, `OutcomeUnknown` or `PostRefused`.
- `summary.filledWithinDayRate` is the service level: posted within 24 hours of asking, over every
  request except those turned down and those taken back by the requester before a decision. A
  withdrawal after a failed post counts against it.
- `waits` bands every request raised, the unfilled ones included, so the median cannot hide them.
- `depotShortages` adds up what each depot is short of across the requests it cannot fill, read from
  the shortage recorded at the last post attempt.
- `vans[].lastPostedAt` is over all time; `lastPostedBeforePeriod` marks a van served before the
  period rather than never. A van appears when an active rep is assigned to it or it asked for
  something in the period.
- `availableVans` and `availableDepots` are the filter's choices, taken before any filter applies.

Built on the pending-transfer table rather than the daily stock snapshot: snapshots are a desktop-app
feature that no van sales path writes to, and the job that fills them is off by default, so a report
built on them would have reported nothing at all rather than failing visibly.

##### GET `/api/van-sales/stock-report`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | today − **14** days | Inclusive CAT trading day |
| `toDate` | today | Inclusive CAT trading day |
| `vanWarehouseCode` | — | One van's warehouse; every van when omitted |
| `deadStockDays` | `14` | Days carried without a sale before a line counts as dead |

**Response:** `VanStockReportResult` — what each van was loaded with, what sold off it, what the next
morning found, which lines are riding the round without selling, and what is about to expire.

The load comes from the morning snapshot and what sold comes from the sales themselves, because no
van sales path maintains the snapshot's running quantity. Reconciliation is morning to morning and is
only computed across **consecutive** snapshots — a missing day is reported as a break rather than
bridged, so a gap reads as a gap instead of as a large one-day variance.

Judge a morning by its **item counts**, not its quantity totals. `openingQuantity`, `closingQuantity`
and the other quantity sums on a variance add cases, kilograms and singles together and are in no
unit. Each variance carries `itemCount` (items on the van either morning) beside `itemsShort` and
`itemsOver`, and each of its `topVariances` (the ten largest) carries `opening`, `sold` and
`adjustment` so its `expected` can be shown as arithmetic in that item's own unit. `vans` has one row
per van — including a van with no snapshot in the period — with `daysCounted`, `daysWithSales`,
`itemDays`, `soldItemDays` and `deadItemCount`, all counts.

##### GET `/api/van-sales/routes`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `includeInactive` | `false` | Bring back retired routes too; they still head historical days |

**Response:** `List<RouteDto>` — `id`, `code`, `name`, `territory`, `truckRegNo`,
`temperatureMinC`, `temperatureMaxC`, `temperatureProbeChannel`, `isActive`, `assignedUserCount`,
`dailySalesTarget`.

`dailySalesTarget` is what the truck is expected to sell on a working day, VAT included, or null on
a route held to no target. A month's target is that figure times its Monday-to-Friday days. Every
odometer reading is kilometres, so a route carries no unit.

The three temperature fields are the round's cold chain. Both limits null — the ordinary case —
means the route carries nothing chilled and is never judged on temperature.
`temperatureProbeChannel` says which of the tracker's four probes reads the load box, or null for
the lowest-numbered probe that reports; the fleet API publishes no capability flag for
temperature, so it can only be told, never discovered.

##### POST `/api/van-sales/routes` · PUT `/api/van-sales/routes/{id}`

**Body:** `SaveRouteRequest`. There is no delete — a route names historical days.

```json
{
  "code": "HN02",
  "name": "Harare North 2",
  "territory": "Harare North",
  "truckRegNo": "AEK 4471",
  "isActive": true,
  "temperatureMinC": -18.0,
  "temperatureMaxC": -12.0,
  "temperatureProbeChannel": 1,
  "dailySalesTarget": 2500
}
```

`dailySalesTarget` is taken as given, so leaving it out clears the target, and a target of zero is
stored as none.

**Response:** `RouteDto`. `409 Conflict` on a duplicate code; `PUT` also answers `404` for an
unknown id. `400` when one temperature limit is set without the other, when the lower limit is
above the upper, when the probe channel is outside 1-4, or when `dailySalesTarget` is negative.

##### GET `/api/van-sales/truck-report`

The daily truck report. It replaces the workbook the office typed by hand: one row per truck per
day, and a period summary against target.

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | first of this month | Inclusive CAT trading day |
| `toDate` | last of this month | Inclusive CAT trading day. The period may be at most 93 days |
| `beforeVat` | `false` | `true` puts every amount before VAT, as the management report counts (see below) |

**Response:** `VanDailyTruckReportResult` — `fromDate`, `toDate`, `generatedAtUtc`, `workingDays`,
`workingDaysElapsed`, `trucks`, `days`, `total`, `exceptions`, `salesOutsideRoutes`,
`amountsBeforeVat`, `targetVatRate` and `newCustomers`. Each truck carries
`businessPartnerCode`: the van account most of the route's active reps are assigned to (null when none
is), so a client can name the truck by its SAP business partner, and `customerCount`: every active
route customer on that van account as it stands when the report is read, whatever the period (null
with no van account). On `total`, `customerCount` is the live trucks' added up.

`newCustomers` names the customers each day's `newCustomers` count counts, on the same truck and day:
`routeId`, `routeCode`, `routeName`, `tradingDate`, `code`, `name` (a person's surname after it),
`addedBy` (the rep's full name, else their login; null when the login is gone) and `addedAt` (CAT),
ordered by day, truck and time. An older API leaves it out, which reads as none.

The grain is the truck, which is the route. Two reps share a truck, so calls and takings are
pooled across them. Money is US dollars and **includes VAT**: an online van sale is stored before
tax and is grossed up as it is read, from its signed receipt where it has one and from its lines
at each line's VAT rate where it has not. Takings in another currency are in
`otherCurrencySales` and in none of the dollar figures.

With `beforeVat=true` every amount is before VAT and `amountsBeforeVat` is `true`. Each sale is
taken back by its own VAT (the receipt's, or its lines' at each line's rate), so a zero-rated line
keeps its whole value; the tenders, `otherCurrencySales` and `salesOutsideRoutes` follow the sales.
The targets and `accountSales` are typed with VAT as single figures, so they are taken back at the
standard rate, which `targetVatRate` states (`Tax:VatRate`), to the cent. `declaredTotal` is null:
it is money counted, with its VAT in it. Gross profit is before VAT either way.

`days` holds a row for every Monday-to-Friday day so far for every live route, traded or not, and
for any other day a truck traded on. A truck that reported nothing therefore shows as a run of
rows with `hasActivity` false, not as a gap. Each row carries:

- `routeId`, `routeCode`, `routeName`, `territory`, `tradingDate`, `isWorkingDay`, `isComplete`
  (the day is over; today is not judged), `hasDayRecord`, `hasActivity`.
- `areaName` and `areaSource`. The source is `Office` (entered on the truck-days endpoint), `Day`
  (stamped at Start Day, from the handset's `area_name` or the route's stops for the weekday) or
  `Plan` (no Start Day; the route's stops for the weekday). An upcountry trip keeps no weekday, so
  it has an area only when the rep or the office names one.
- `timeOut`, `timeIn` in CAT and `returnedLate`, which is true when the day was closed on a later
  date than it was traded. `timeIn` is then when End Day was tapped, not when the truck got back.
- `plannedCustomers`, `plannedCallsMade` and `planBasis`: what the day's calls are measured
  against. `Round` is the day's round and the check-ins at shops on it; `List` is the whole
  customer list at Start Day and every check-in, used only when no round can be named. See the
  compliance report above for how a round is put together.
- `customersVisited` (every shop checked into, on the round or not), `productiveCalls`,
  `callsMade`, `newCustomers`, and `newCustomersVisited`: those of the day's new customers the truck
  also checked into that day, so also in `customersVisited`. `customersVisited` less
  `newCustomersVisited` is the existing customers visited, which the daily report email shows beside
  the new ones so no customer is in both.
- `salesCount`, `sales`, `cash`, `ecocash`, `innbucks`, `otherTender`, `untendered`,
  `otherCurrencySales`, `declaredTotal`.
- `accountSales`, `fuelLitres`, `notes`: the office's entry. `accountSales` is not part of `sales`.
- `startingMileage`, `closingMileage` in kilometres, and `kilometres`.
- `dailySalesTarget`: the route's target, null off a working day and on a route with none.

`trucks` is one line per route and `total` the fleet: `dailySalesTarget`, `periodTarget` (daily
target times `workingDays`), `targetToDate`, `sales`, `ecocash`, `accountSales`, `salesCount`,
`daysReported`, `workingDaysElapsed`, `customersVisited`, `productiveCalls`, `newCustomers`,
`plannedCustomers` with `ccrCustomersVisited`, `planBasis`, `daysOnWholeList`,
`pcrProductiveCalls` with `pcrCallsMade`, `kilometres` and `fuelLitres`, and the figures worked
from them: `balanceToTarget`,
`targetAchieved`, `callComplianceRate`, `productiveCallRate`, `averageOrderValue`,
`salesPerKilometre` and `kilometresPerLitre`. CCR is `ccrCustomersVisited` over
`plannedCustomers`, PCR is `pcrProductiveCalls` over `pcrCallsMade`, and each pair is summed over
the same days so neither rate can pass 100%. The CCR is over the days that had a round;
`daysOnWholeList` is how many days had only the list and were left out, and `planBasis` is `List`
only when no day in the period had a round at all. A day row carries its own `callComplianceRate`,
`productiveCallRate` and `averageOrderValue`, and the four checks as booleans: `belowTarget`,
`notReported`, `mileageNeedsReview` and `distanceWithoutSales`. A day that is not over
(`isComplete` false) is not picked out for its target, for not reporting, or for an odometer it
has opened and not yet closed.

`exceptions` counts the truck-days each check picked out: `belowTarget`, `notReported`,
`mileageNeedsReview`, `distanceWithoutSales` and `returnedLate`. `salesOutsideRoutes` is van
takings by a login assigned to no route. It is in no row, and is stated so the rows are not read
as the whole.

`400` when the period ends before it starts or is longer than 93 days.

##### GET `/api/van-sales/management-extras`

What the van sales management report needs beyond the truck report, on the same truck-day grain:
how many of a chosen set of products each truck sold each day, and the market breakages reported.

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | first of this month | Inclusive CAT trading day |
| `toDate` | last of this month | Inclusive CAT trading day. The period may be at most 93 days |
| `items` | none | Comma-separated item codes to count. None counts nothing and still returns the breakages |

**Response:** `VanManagementExtrasResult` — `fromDate`, `toDate`, `products` (one row per
`routeId`, `tradingDate` and `itemCode`, with `units` in the unit sold and `valueBeforeVat` in US
dollars before VAT, the same money as the truck report's `sales` with `beforeVat=true`), `breakages` (one row per breakage line: `routeId`, `tradingDate`, `reportedBy`,
`customerName`, `itemCode`, `reason`, `units`, `isConfirmed`, `status`, `valueBeforeVat`) and
`productUnitsOutsideRoutes`.

A sale or a breakage belongs to the route the rep's truck was opened on that day, else the route
the truck's reps are assigned to, the same rule as the truck report. Breakage units are the office's
confirmed count where there is one, else the rep's. Rejected reports are left out. `valueBeforeVat`
is the units at the average price before VAT the vans sold the item for in the period, and null
where they sold none of it.

##### PUT `/api/van-sales/truck-days/{routeId}/{tradingDate}`

What the office knows about a truck's day and nothing else records. `tradingDate` is
`yyyy-MM-dd`.

**Body:** `SaveVanTruckDayEntryRequest`.

```json
{
  "areaName": "Glenorah",
  "fuelLitres": 30,
  "accountSales": 388.00,
  "notes": null
}
```

One entry per route per day, written over in place. Every field is taken as given, so a null
clears it, and saving all four null removes the entry. `fuelLitres` is litres issued to the truck
that day. `accountSales` is sales to account customers on the round, VAT included: those invoices
are keyed into SAP and never pass through the van app, so nothing here can work them out.
`areaName` overrides what the day was opened with.

**Response:** `VanTruckDayEntryDto` — `routeId`, `tradingDate`, `hasEntry`, `areaName`,
`fuelLitres`, `accountSales`, `notes`, `updatedByName`, `updatedAtUtc`. `hasEntry` is false when
the save left nothing behind.

##### GET `/api/van-sales/targets`

Every truck's sales target for one month, VAT included. The truck report (and so the management
report) holds a truck to its month's own target where one is set, spread evenly over the month's
Monday-to-Friday days, and to its route's `dailySalesTarget` on each working day where not.

| Parameter | Default | Notes |
|-----------|---------|-------|
| `month` | this month | Any day of the month, `yyyy-MM-dd`; the first is used |

**Response:** `VanMonthTargetsResult` — `month`, `workingDays`, `total` (what the live trucks owe
between them) and `routes`, a row per live truck and per retired one with a target that month:
`routeId`, `code`, `name`, `territory`, `isLive`, `monthTarget` (null when none is set),
`dailySalesTarget`, `fromDailyTarget` (the daily target times `workingDays`), `effectiveTarget`
(`monthTarget`, else `fromDailyTarget`), `updatedByName`, `updatedAtUtc`.

`400` for a month before 2020 or after 2100.

##### PUT `/api/van-sales/targets/{month}`

Sets the trucks' targets for one month. `month` is any day of it, `yyyy-MM-dd`.

**Body:** `SaveVanMonthTargetsRequest`.

```json
{
  "targets": [
    { "routeId": 3, "salesTarget": 63250.00 },
    { "routeId": 7, "salesTarget": null }
  ]
}
```

Each listed truck's figure is taken as given: a figure sets the month's target, and null or `0`
clears it, so the month falls back to the daily target. Trucks not listed are left alone. Each
month is kept on its own, so setting December never changes November. Changes are written to the
audit log.

**Response:** `VanMonthTargetsResult`, the month as it now stands. `400` for a negative target,
one above 10,000,000, or a truck listed twice; `404` for a route that no longer exists.

`400` for a day that has not happened yet, fuel outside 0 to 2,000 litres, or negative account
sales. `404` for a route that does not exist.

##### PUT `/api/van-sales/route-days/{id}/mileage`

Corrects the odometer readings a rep typed on one trading day. **Admin only**, judged by the signed-in
user's role, not by the API key sent beside it. `id` is `vanRouteDayId` on the compliance report's
rows. Readings are kilometres.

**Body:** `CorrectRouteDayMileageRequest`.

```json
{
  "startingMileage": 123400,
  "closingMileage": 123510,
  "expectedStartingMileage": 123400,
  "expectedClosingMileage": 1235100,
  "reason": "Extra digit on the closing reading"
}
```

Both readings are sent as they should stand, so a null clears one. The two `expected` readings are
what the page showed; if the day no longer holds them (most often because the rep has since ended
the day) the save is refused with `409 Conflict` rather than written over the rep's reading. The
day is corrected in place, so every report and the handset read the new figures, and each
correction is kept with the readings it replaced, who made it and why.

**Response:** `VanRouteDayMileageDto` — `vanRouteDayId`, `startingMileage`, `closingMileage`,
`kilometresTravelled`, and `correction` (the summary the compliance report carries as
`mileageCorrection`).

`400` without a reason, for a reading outside 0 to 9,999,999, a reading in below the reading out, a
reading in on a day that is still open (End Day writes it), or readings the day already holds.
`403` for anyone but an Admin. `404` for a day that does not exist. `409` for a stale page.

##### GET `/api/van-sales/telematics/vehicles`

The vehicles the fleet telematics provider knows about, for choosing one on the route editor
rather than typing a registration. It carries no positions and no movements — only which
vehicles exist and what each tracker can measure — which is why it is gated like the route
writes rather than like the reports.

| Parameter | Default | Notes |
|-----------|---------|-------|
| `includeRetired` | `false` | Bring back vehicles that have left the fleet. A route still naming one needs this, or the picker cannot show what it is set to |

**Response:** `TelematicsVehiclesResult` — `enabled`, `configured`, `lastSyncedAt`, `reason`,
`vehicles`. Each vehicle carries `registration`, `registrationNormalized`, `clientVehicleName`,
`description`, `hasAnyFuelSensor`, `hasTemperatureProbe`, `isActiveInFleet` and `stateLabel`.

`reason` is a sentence to print verbatim, and is null when there is nothing to explain. An empty
`vehicles` list has four different causes — telematics switched off, no credentials, the sync has
not run yet, or an account that genuinely holds no vehicles — and each needs something different
done about it, so the caller is told which rather than left to guess.

`registrationNormalized` is the plate reduced to letters and digits, upper case: it is what the
compliance report joins on, because the same truck is spelled several ways across this system and
the provider's console. `clientVehicleName` is the fleet's own name for the vehicle and is **not**
a registration — this account names one "306_AFQ9644" — so it must never be matched as one.

`hasTemperatureProbe` is null until a sync has looked, and is inferred from readings actually
arriving rather than declared: the provider publishes capability flags for fuel and electric and
nothing at all for the four temperature channels.

##### GET `/api/van-sales/fleet-audit`

The same period the compliance report covers, read from the other side: what did each **truck**
do. A fleet manager is looking for the vehicle that is barely moving or barely reporting, and a
rep-day grid buries both.

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | today − 30 days | Inclusive CAT trading day |
| `toDate` | today | Inclusive CAT trading day |
| `registration` | — | One vehicle, in any spelling; the whole fleet when omitted |

**Response:** `FleetAuditResult` — `fromDate`, `toDate`, `vehicles`, and the same `telematics`
status block the compliance report carries, whose `reason` is printed verbatim.

Each vehicle gives what it is (`registration`, `vehicleName`, `description`, `stateLabel`), what
it can measure (`hasAnyFuelSensor`, `hasTemperatureProbe`), the account it carries
(`businessPartnerCode`, `businessPartnerName`), period totals, and a `days` array holding **every
trading day in the period** — not only the days it reported.

That last point is the shape worth knowing. A truck that said nothing for a fortnight returns a
fortnight of days with `hasRollup: false`, because an empty array reads as a short period rather
than as a dead tracker. `daysWithData` and `daysSilent` are the pair to read together, and
`neverReported` is true when a vehicle reported on no day at all — a tracker to look at rather
than a van to ask about.

Each day carries `movementRead` and `odometerRead` separately from the figures, because a null
distance on a day nobody could read is a different finding from a null distance on a day the van
sat still. `didNotMove` distinguishes the second.

**Fuel and cold chain.** Each day carries a `fuel` and a `temperature` object, either of which is
null when that read has not succeeded. A null `fuel` on a vehicle whose `hasAnyFuelSensor` is false
means no sensor is fitted; on one where it is true it means the fuel read failed. Those are
different findings, and the page says which.

`fuel` gives the tank level at each end of the day, `usedLitres` (the provider's estimate, which
accounts for fills — the difference of the two levels does not), `consumedLitres` (engine-reported,
CAN vehicles only), `isCalibrated`, `readingsSettled`, `fillCount` and `filledLitres`. `trustworthy`
is true only when the sender is calibrated **and** both levels and every fill are settled; recent
readings never are, so today's figure is provisional by construction. Fills the provider lists
twice are counted once.

`temperature` gives the judged probe `channel`, `sampleCount`, `minC`/`maxC`/`avgC`, the first and
last reading, and the `limitMinC`/`limitMaxC` the day was judged against. Those limits are copied
from the route when the day is first judged and **never loosened afterwards**, so widening a
route's range cannot erase an earlier breach. `minutesAboveMax`/`minutesBelowMin` are null on a
round with no limits and zero on one that stayed in range; `breached` is true when limits were set
and the probe spent time outside them. A reading is taken to hold until the next one, capped at
`Cartrack:TemperatureSampleGapCapMinutes` (default 30), so a reporting gap is never counted as time
spent warm. `sampleCount: 0` on a judged round is the cold-chain blind spot — nobody can say the
load stayed cold — and is not collapsed into null.

The vehicle totals add `daysWithFuel`, `fuelUsedLitres` (null when no day gave a figure),
`fuelAllTrustworthy`, `fuelFillCount`, `fuelFilledLitres`, `daysWithTemperature` (days asked),
`daysWithReadings` (days the probe answered), `daysBreached`, `minutesOutsideLimits` (null when no
day was judged) and the period's `temperatureMinC`/`temperatureMaxC`.

Every reading is also kept in `VehicleTemperatureSamples` as cold-chain evidence, because the
provider retains temperature for about two months. A weekly job removes readings older than
`Cartrack:TemperatureSampleRetentionDays` (default 730, never less than 365).

**Money is only present where it can be attributed.** `sales`, `saleCount`, `totalSales`,
`salesPerKm` and `kmPerSale` are null on a vehicle with no `businessPartnerCode` — a van nobody
has linked has not sold nothing, it has simply not been mapped. Takings come through the shared
van sales fact reader, so an online sale that posted straight to SAP and left only a confirmed
stock reservation is counted alongside the offline ones.

##### PUT `/api/van-sales/fleet/{registration}/business-partner`

Links a vehicle to the van sales account whose takings and stock it carries. This is what lets a
truck's kilometres be read beside the money its van moved.

**Body:** `LinkVehicleBusinessPartnerRequest`. An empty or omitted code unlinks.

```json
{
  "businessPartnerCode": "VAN010",
  "businessPartnerName": "Van Sales CBD"
}
```

The name is a label carried so the fleet list reads without a second lookup; everything joins on
the code.

**Response:** `TelematicsVehicleDto`. `404` when the registration is not in the telematics fleet.
`400` when the code is not one of the van sales accounts — linking a truck to an ordinary
customer would report that customer's entire trade as this van's takings, which is a wrong figure
that looks entirely plausible. `409` when another vehicle already holds that account, because two
trucks sharing one would each report its full takings and the same money would be counted twice.

##### DELETE `/api/van-sales/routes/{id}`

Takes a route off the page for good — unlike retiring it (`isActive: false` on the `PUT`), which
keeps it listed with `includeInactive`. The row is kept and stamped `DeletedAt`: trading days that
already happened stay linked to it, and the seeder, which matches on the route's seed key, does not
put a seeded route back on the next start. A deleted route is left out of `GET routes` and
`GET route-stops` even with `includeInactive`, its stops are dropped with it, every later write to it
answers `404`, and its code is free for a new route. `409` while vans are still assigned to it.
Answers `204`, and `204` again on a repeat.

##### GET `/api/van-sales/route-stops`

The published schedule: which areas a route works, and when.

| Parameter | Default | Notes |
|-----------|---------|-------|
| `routeId` | — | One route; every route when omitted |
| `includeInactive` | `false` | Bring back stops dropped from the plan too |

**Response:** `List<RouteStopDto>` — `id`, `routeId`, `routeCode`, `routeName`, `name`, `dayOfWeek`,
`weekNumber`, `alternateSet`, `sequence`, `isActive`.

`dayOfWeek` and `weekNumber` are **both nullable, and null means something different in each**. A
town truck works a weekday every week, so it has a `dayOfWeek` and no `weekNumber`; an upcountry
route runs a repeating cycle and is away for days at a time, so it has a `weekNumber` and no
`dayOfWeek` — the schedule commits to the week, not to which morning the van reaches a given town.
Null in `weekNumber` is therefore not week 1, and a client that defaults it to 1 makes every weekly
round look like the first week of a fortnightly one. `dayOfWeek` uses .NET's own numbering,
**Sunday = 0**.

`alternateSet` is 0 for the standard plan and 1 or above for a published alternative to it — West 2's
Wednesday is Dzivarasekwa and Whitehouse *or* Hatcliff and Mungate. Both sets are the plan, and a
client that merges them doubles the day's planned coverage.

##### POST `/api/van-sales/route-stops` · PUT `/api/van-sales/route-stops/{id}`

**Body:** `SaveRouteStopRequest`.

```json
{
  "routeId": 4,
  "name": "Dzivarasekwa",
  "dayOfWeek": 3,
  "weekNumber": null,
  "alternateSet": 0,
  "sequence": null,
  "isActive": true
}
```

`sequence` null appends to the stop's own day or set rather than putting it first. `409 Conflict` for
the same area twice in one route, day, week and set — the refusal names the stop as the schedule
spells it. Posting the name of a stop that has been **dropped** revives that row instead of refusing
or creating a second one. `PUT` answers `404` for an unknown id, and either verb answers `404` when
no such route exists.

##### DELETE `/api/van-sales/route-stops/{id}`

Drops an area from the plan. A deactivation, not a delete: the row is kept so that "no longer called
on" and "never called on" stay different histories. Answers `204`, and `204` again on a repeat — the
caller asked for a state, not a transition.

**Every edit here outlives a deploy.** The published schedule is loaded at start-up from
`VanSalesRouteSeedData`, and each seeded row records what the seeder *placed* on it rather than what
it currently says, so a stop that has been renamed, moved to another day or dropped — and a route
whose code has been corrected — is still recognised as already-seeded and is left alone. Only a stop
added to the seed list later, which nothing yet carries, arrives on the next start.

##### POST `/api/van-sales/route-stops/reorder`

Puts one heading's stops into the order the van works them, and renumbers `sequence` from 1.

**Body:** `ReorderRouteStopsRequest`. The heading is named the way a stop names it — `dayOfWeek`,
`weekNumber` and `alternateSet`, with the same meanings for null.

```json
{
  "routeId": 4,
  "dayOfWeek": 1,
  "weekNumber": null,
  "alternateSet": 0,
  "stopIds": [17, 15, 16]
}
```

`stopIds` must be **exactly** the active stops that heading holds. An order that omits one, or that
names a stop from elsewhere, is `409 Conflict` rather than partially applied: both come from a page
that has gone stale, and applying half of one leaves the omitted stop holding an old number in the
middle of the new sequence — an order nobody chose. Dropped stops are not part of the heading and are
not named. `404` for an unknown route, or a heading with no stops left.

**Response:** `List<RouteStopDto>` in the new order.

##### GET `/api/van-sales/visits`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `page` | `1` | 1-based |
| `pageSize` | `20` | Not clamped server-side — ask for what you will render |
| `userId` | — | One rep by id |
| `username` | — | One rep by username |
| `customerCode` | — | One shop |
| `fromDate` | — | Inclusive lower bound on check-in time; taken as UTC |
| `toDate` | — | Inclusive upper bound on check-in time; taken as UTC |

**Response:** `VanVisitListResult` — `entries`, `totalCount`, `page`, `pageSize`.

Every row is a van sales call and nothing else: the query is pinned to the van channel rather than
filtered by one, so no caller can widen it to merchandiser rows. `TimesheetController` answers for
merchandisers and is pinned the same way in the other direction; there is no query string that
crosses between them.

```json
{
  "entries": [
    {
      "id": 40122,
      "userId": "8f14e45f-ceea-467a-9575-1f2b3c4d5e6f",
      "username": "tmoyo",
      "fullName": "T Moyo",
      "customerCode": "SHP0431",
      "customerName": "Chitungwiza Tuckshop",
      "checkInTime": "2026-08-15T07:12:00Z",
      "checkOutTime": "2026-08-15T07:34:00Z",
      "checkInLatitude": -17.8252,
      "checkInLongitude": 31.0335,
      "checkOutLatitude": -17.8252,
      "checkOutLongitude": 31.0335,
      "checkInNotes": null,
      "checkOutNotes": null,
      "durationMinutes": 22.0,
      "checkInLocationSource": "Gps",
      "checkOutLocationSource": "Gps",
      "checkInLocationAccuracyMetres": 8.0,
      "checkOutLocationAccuracyMetres": 11.0,
      "locationUnavailableReason": null,
      "checkInRecordedAt": "2026-08-15T07:12:04Z",
      "checkOutRecordedAt": "2026-08-15T09:58:41Z",
      "routeCode": "HN02",
      "routeName": "Harare North 2",
      "truckRegNo": "AEK 4471",
      "wasCapturedOffline": true,
      "syncDelay": "02:24:41"
    }
  ],
  "totalCount": 1184,
  "page": 1,
  "pageSize": 20
}
```

`wasCapturedOffline` and `syncDelay` are computed from the two timestamp pairs, not stored: a call
that reached the server more than two minutes after it happened was queued on the handset.
`routeCode`, `routeName` and `truckRegNo` come from the round's snapshot, so a rep moved to another
route this morning does not rewrite the route on every call they made last month; they are null when
the rep checked into customers without starting a day on the handset.

##### GET `/api/van-sales/visits/report`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `fromDate` | today − 30 days | Inclusive CAT trading day |
| `toDate` | today | Inclusive CAT trading day |
| `userId` | — | One rep by id |
| `username` | — | One rep by username |

**Response:** `VanVisitReportResult` — the period's totals plus a `repSummaries` array, each rep
carrying `days` (with the day's individual `calls`, so the page can draw the round as a strip) and
`customers`.

```json
{
  "fromDate": "2026-07-18T00:00:00",
  "toDate": "2026-08-17T00:00:00",
  "repSummaries": [
    {
      "userId": "8f14e45f-ceea-467a-9575-1f2b3c4d5e6f",
      "username": "tmoyo",
      "fullName": "T Moyo",
      "totalCalls": 631,
      "completedCalls": 604,
      "openCalls": 27,
      "offlineCalls": 88,
      "distinctCustomers": 212,
      "tradingDays": 22,
      "totalMinutes": 13288.0,
      "averageMinutesPerCall": 22.0,
      "days": [
        {
          "date": "2026-08-15T00:00:00",
          "callCount": 29,
          "distinctCustomers": 29,
          "openCalls": 1,
          "totalMinutes": 616.0,
          "firstCheckIn": "2026-08-15T07:12:00Z",
          "lastCheckOut": "2026-08-15T15:04:00Z",
          "calls": [
            {
              "customerCode": "SHP0431",
              "customerName": "Chitungwiza Tuckshop",
              "checkInTime": "2026-08-15T07:12:00Z",
              "checkOutTime": "2026-08-15T07:34:00Z"
            }
          ],
          "routeCode": "HN02",
          "routeName": "Harare North 2"
        }
      ],
      "customers": [
        {
          "customerCode": "SHP0431",
          "customerName": "Chitungwiza Tuckshop",
          "callCount": 4,
          "totalMinutes": 81.0
        }
      ],
      "routeCode": "HN02",
      "routeName": "Harare North 2"
    }
  ],
  "totalCalls": 1184,
  "completedCalls": 1131,
  "openCalls": 53,
  "offlineCalls": 174,
  "totalHours": 428.6,
  "averageCallMinutes": 22.7,
  "tradingDays": 22
}
```

Open calls (never checked out) and offline calls (uploaded late) are counted alongside the rest
rather than instead of them — both are routine on a van and both are worth seeing. Averages divide
by `completedCalls`, not `totalCalls`: a call that never closed has no duration to contribute and
dividing by it would drag the average down with time nobody spent.

#### Handset surface (legacy dialect)

**Base route:** `/api/vansales`  
**Auth:** Bearer + `ApiAccess` policy on every route except the two `auth` ones, plus the
per-endpoint permission below  
**Audit:** every call is written to the audit log by `VanSalesAuditFilter`, outcome included

Read this table for the route, the verb and the permission. **Do not treat it as the payload
contract** — the request and response bodies are the handset's dialect, fixed by builds in the
field, and the controller and its `VanSalesLegacy*` DTOs are the only authority on them. Two habits
of that dialect matter before you call anything here:

- Most successes come back wrapped: `{ "success": <payload>, "error": null }`.
- The attendance and trading-day routes answer **HTTP 200 with an error string in the envelope**
  where the rest of this API would answer 4xx. A status code is not enough to tell whether one of
  those calls worked.

| Method | Endpoint | Permission | Notes |
|--------|----------|------------|-------|
| POST | `/api/vansales/auth/login` | anonymous | Rate-limited under the `auth` policy. Carries the password standing as `password_change_required`, `password_change_reason`, `password_expires_at`, `password_expires_in_days` and `password_expiring_soon` — the same five as `POST /api/Auth/login`, in snake_case |
| POST | `/api/vansales/auth/refresh` | anonymous | Rate-limited under the `auth` policy. Same reply, password standing included |
| POST | `/api/vansales/auth/password` | — (authenticated) | Change own password |
| GET | `/api/vansales/attendance` | `timesheets.view` | The caller's own calls |
| GET | `/api/vansales/attendance/date` | `timesheets.view` | Query parameter is `value` |
| GET | `/api/vansales/attendance/status` | `timesheets.manage` | Whether the caller is checked in |
| POST | `/api/vansales/attendance` | `timesheets.manage` | Check in or out |
| GET | `/api/vansales/day/current` | `timesheets.manage` | The open trading day |
| POST | `/api/vansales/day/start` | `timesheets.manage` | Out of the depot: truck, route, opening odometer |
| POST | `/api/vansales/day/end` | `timesheets.manage` | Back in: closing odometer and the takings counted |
| GET | `/api/vansales/customer` | `customers.view` | The shops on the caller's route |
| POST | `/api/vansales/customer` | `customers.create` | Create a route customer |
| PUT | `/api/vansales/customer/{code}` | `customers.edit` | Correct a shop the caller already services. Keyed by code, because a handset is never given the route customer id. Narrower than the administrator's update: the route, the code and the active flag are read off the row, not taken from the body |
| DELETE | `/api/vansales/customer/{code}` | `customers.delete` | Take a shop off the caller's route. Deactivates rather than removes, so the route keeps its trading history, and resolves the row whether or not it is still active — a removal replayed off the offline queue is ordinary, not an error |
| GET | `/api/vansales/customer/{code}/history` | `customers.view` | What that one shop has bought and still has on order (`from`, `to`). The same detail the office's route customer report reads |
| GET | `/api/vansales/customer/general-trade` | `customers.view` | Every customer the office has classified as General Trade (`OCRD.U_Channel`), company-wide. The only customer read here that is not scoped to the caller's route, so the handler admits `Admin` and `StockController` only. Carries `customers.view` rather than `invoices.view` because a stock controller holds the first and not the second |
| GET | `/api/vansales/customer/{code}/invoices` | `customers.view` | Every invoice SAP holds against one customer, whoever raised it (`from`, `to`, `page`, `pageSize`). Distinct from `{code}/history` above, which answers for a shop on the caller's own route out of this platform's tables; this reads SAP and is not route-scoped. Same two roles |
| POST | `/api/vansales/sales-order` | `salesorders.create` | Create a sales order. Answered as soon as the order is stored: nothing is read from SAP first, so a line that sends no `uom_code` is stored without a unit and the post-save queue fills it in, with the account's name, a few seconds later. Posted to SAP by the post-save queue once priced, without waiting for approval on the web and without the credit-limit gate — it posts against the van's own account, and SAP still blocks an invoice for an account over its limit. One that SAP refuses five times stays Pending and reaches the Exception Center |
| POST | `/api/vansales/sales-order/history` | `salesorders.view` | Search — a POST because the filter is a body |
| GET | `/api/vansales/sales-order/{vanOrder}` | `salesorders.view` | Whether the sales order sent under that `van_order` landed, for a handset whose `POST sales-order` lost its reply: `order_id`, `order_number`, `status`, `sap_doc_num` once posted, `card_code`, `card_name`, `total`, `currency`, `created_at_utc`. Matched on the order's `ClientRequestId`, which the post sets to the trimmed `van_order`. **Always `200`**: not found, and another van's order, are both `found: false` with every other field null. The account that made the order, or any account whose customer scope holds its card. Returned **bare**, not enveloped |
| POST | `/api/vansales/order/history` | `invoices.view` | Invoice history; also a POST. `price`, `gross`, `credited` and the lines' amounts are always US dollars on an invoice and `currency` is `USD`, on a ZiG invoice too, because handsets up to 2.1.6 show, add up and print every amount as dollars. A credit SAP does not hold yet is converted at the invoice's own rate; one that cannot be is listed in `credit_notes` with nothing added to `credited`, and logged. A ZiG invoice also carries its ZiG amounts: `doc_currency` (`"ZiG"`), `doc_price`, `doc_gross` and `doc_credited`, and on each line `doc_price`, `doc_price_total`, `doc_credited_quantity` and `doc_credited_amount`. `doc_currency` promises all of them; without it, as on every dollar invoice and on a ZiG one with any amount that could not be stated in ZiG, none is sent. Never add amounts in two currencies together |
| GET | `/api/vansales/sale/{vanOrder}` | `invoices.view` | Whether the sale posted under that `van_order` landed, for a handset whose `POST order` lost its reply: sale number, receipt, and SAP numbers once the queue has posted it. Read off the sale row, so a sale signed and not yet in SAP is answered — invoice history, which reads SAP, has nothing. **Always `200`**: not found, and another van's sale, are both `found: false`, because the handset reads a `404` as a server without this route. Returned **bare**, not enveloped |
| POST | `/api/vansales/sale/{vanOrder}/whatsapp` | `invoices.create` | Send that sale's invoice to the shop's WhatsApp. With an empty body (`{}`) it goes to the number saved on the shop (the route customer) that is marked for automatic invoices; `200` with `needs_number: true` and nothing queued when it has none. With `{"phone": "0771234567", "consent": true}` it goes to the number the customer gave, which is then **saved on the shop** and marked for automatic invoices, the rep recorded as having taken the consent, so the next sale needs no question (`saved: true`; a number the office set to only-when-asked is left as set, and a shop already holding `MaxContactsPerOwner` numbers is sent to without saving). Queued, not sent: it goes once the office has posted the sale to SAP and its fiscal receipt is confirmed, with the shop named as the buyer instead of the van. `202` when queued; `200` with `already_requested: true` when this invoice was already sent to that number by any route (a handset, the office, or the scan), so a retry is safe. `recipients` lists every number, masked. The rep's own sales, or sales on a card in their scope; any other is a `404`, the same as no sale. Numbers a rep types are capped per CAT day (`CustomerDocuments:MaxVanSaleSendsPerUserPerDay`, 80); sends to a saved number are not counted. A typed number that is the one invoices are sent from is a `400` `CustomerDocuments.SendingNumberGiven`, with nothing queued or saved |
| GET | `/api/vansales/fiscal` | `invoices.view` | Fiscal device details for the handset |
| GET | `/api/vansales/fiscal/lease` | `invoices.create` | Optional `pendingSales`. Returned **bare**, not enveloped |
| POST | `/api/vansales/fiscal/day-close` | `invoices.create` | The close a handset signed for its own fiscal day. Held rather than forwarded — the day is packaged once its receipts have landed |
| POST | `/api/vansales/pod` | `invoices.view` | Upload proof of delivery |
| POST | `/api/vansales/pod/{order}/file` | `invoices.view` | One page of a delivery note, as `multipart/form-data` (`file`, `description`, `externalReference`, `isAdditionalPage`). The van sales mirror of `POST /api/invoice/{docEntry}/pod`, which is gated on a role list carrying `SalesRep` — a different role from the van's `Sales`. Preferred over `POST /api/vansales/pod` above, which carries whole photographs as base64 in a JSON body and sends a note's pages in one request, where the double-submit window reads all but the first as duplicates |
| POST | `/api/vansales/pod/invoice/{docEntry}/file` | `invoices.view` | The same page upload as `pod/{order}/file`, filed against a SAP invoice by its document entry. What the delivery list below hands out. `pod/{order}/file` tries its number as a platform order or invoice id first, so a document entry that happened to equal one would be filed against a different document |
| GET | `/api/vansales/pod/deliveries` | `invoices.view` | `fromDate`, `toDate` (`yyyy-MM-dd`, both inclusive, at most 31 days apart). Every invoice for the shops on the drivers' shop list — the one allowlist the portal's Driver Shop Access page writes onto every `Driver` and `PodOperator` account — with `hasPod`, `podCount`, who filed and whether it was credited in full. The same report as `GET /api/Invoice/pod-upload-status`, scoped to that list explicitly because a van rep is `Sales` or `ADR`, not `Driver`. `shopCount` 0 means no shops are on the list, which is not the same answer as no invoices |
| POST | `/api/vansales/order` | `invoices.create` | Direct invoice. `202` when queued rather than posted |
| POST | `/api/vansales/order/with-batches` | `invoices.create` | The same action as `/order` — one more route on it, not a second endpoint |
| POST | `/api/vansales/sales` | `invoices.create` | Take custody of offline, already-ZIMRA-stamped sales |
| POST | `/api/vansales/order/convert-to-invoice` | `invoices.create` | Always `202`. The end-of-day consolidated invoice is based on the order in SAP (`BaseType` 17) up to each line's open quantity; the rest, or an order SAP will not invoice against, goes on ordinary lines. **One conversion per order:** a second reference (or another user) converting the same order is a `409` — `DesktopIntegration.SalesOrderConversionInProgressElsewhere` ("already in progress") while the first runs, `DesktopIntegration.SalesOrderAlreadyConverted` ("already been converted", naming the reference) once it has queued. **In the order's currency or not at all:** a `currency` the order is not in (blank reads as USD) is a `400` `DesktopIntegration.ConversionCurrencyMismatch`, with nothing reserved, signed or queued; `ZIG`, `ZiG` and `ZWG` are one currency |
| POST | `/api/vansales/stock/position` | `inventory.transfer` | What the van is carrying, as its own handset counts it. Becomes that van's stock snapshot for the trading day — the first count of a day is the one kept |
| GET | `/api/vansales/stock/position` | `inventory.transfer` | What the van is carrying now: the morning count, plus loads transferred in since, less every sale received today. For a handset that has lost its own ledger. `counted: false` means the position is unknown, not that the van is empty |
| POST | `/api/vansales/inventory/request` | `inventory.transfer` | Ask the depot for stock. `201` |
| GET | `/api/vansales/inventory/request` | `inventory.transfer` | The caller's transfer requests |
| POST | `/api/vansales/inventory/confirm` | `inventory.transfer` | Confirm a transfer into the van |
| POST | `/api/vansales/breakages` | `vansales.breakages.report` | Report broken stock collected from a shop. `201`. Moves nothing in SAP — see [Market Breakages](#52-market-breakages) |
| GET | `/api/vansales/breakages` | `vansales.breakages.report` | The caller's own breakage reports from the last `days` days (default 30, at most 90), with status and the office's count |

`POST /api/vansales/sales` is not `POST /api/vansales/order` with a flag. Nothing on it reaches SAP
during the request — the batch is held for the end-of-day posting run — and nothing on it is
fiscalised, because the customer is already holding the printed receipt. Per-sale outcomes come back
individually so one bad row cannot strand a van's whole backlog on the handset.

A load that lands on the van *after* its morning position is not a route at all: the transfer
listener's webhook raises `StockTransferReceivedEvent`, and the van sales feature answers it with a
silent push to the reps assigned to that warehouse, on which the handset re-reads its warehouse
catalogue and reconciles its ledger. See [Push Notifications](#42-push-notifications).

**Related routes on other controllers**

| Method | Endpoint | Permission | Description |
|--------|----------|------------|-------------|
| GET | `/api/Product/van-sale-catalogue` | Bearer + `ApiAccess` | What a van *may be sent* — every van-sale item, not warehouse-scoped and not priced |

That catalogue is deliberately not the same list as
`/api/Product/warehouse/{code}/paged?vanSaleOnly=true`, which answers what a van *can sell* now. A
transfer request needs the first: the items worth asking the depot for are precisely the ones the
van has none of, and those are absent from the warehouse page by design.

---

### 35. Timesheets

**Base route:** `/api/Timesheet`  
**Auth:** Bearer + `ApiAccess`, plus the permission below

Merchandiser attendance. The van counterpart is [Van Sales](#34-van-sales), and the two are
**pinned, not filtered**: this controller answers only for merchandisers, that one only for vans,
neither takes a channel from the caller, and there is no query string that crosses between them.

| Method | Endpoint | Permission | Description |
|--------|----------|------------|-------------|
| POST | `/api/Timesheet/check-in` | `timesheets.manage` | Check into a customer. Answers `201` |
| POST | `/api/Timesheet/check-out` | `timesheets.manage` | Check out of the open call |
| GET | `/api/Timesheet/active` | `timesheets.manage` | The caller's open call, if any |
| GET | `/api/Timesheet/assigned-customers` | `timesheets.manage` | The customers the caller may check into |
| GET | `/api/Timesheet` | `timesheets.view` | A page of calls |
| GET | `/api/Timesheet/report` | `timesheets.view` | Time on the round, summarised per user |

**`GET /api/Timesheet`:** `page` (1), `pageSize` (20), `userId`, `username`, `customerCode`,
`fromDate`, `toDate`. Answers with `entries` (that page's visits), `page` and `pageSize`, and with four
figures over every visit that matched, the same on every page: `totalCount`, `completedCount`,
`activeCount` and `totalMinutes`. A visit with no duration adds nothing to `totalMinutes`.
**`GET /api/Timesheet/report`:** `userId`, `username`, `fromDate`, `toDate`

The report groups on the **raw UTC date**, unlike the van report, which counts CAT trading days —
an 18:30 CAT call is filed under the following day here. The two reports are not interchangeable.

---

### 36. Route Customers

**Base route:** `/api/route-customers`  
**Auth:** Bearer + `ApiAccess`, plus the permission below

The shops on a selling route: the customers a van or merchandiser calls on, as distinct from the SAP
business partner they invoice against. A route customer carries `assignedBusinessPartnerCode`, which
is the link between the two.

**Vending vendors share this table and are not route customers.** A van route is a round the van
drives and its route customers are the shops on it; a vending vendor sells from a cart out of a depot
and is on no round at all — it has a depot, not a route. Nothing on a row says which it is: a vendor
is a row under a business partner a `CartVendor` account sells on, the same reading the vending
overview makes. The three read endpoints therefore take `scope`:

| `scope` | Answers with |
|---------|--------------|
| `route` (**default**) | The vans' shops alone |
| `vending` | The depots' vendors alone |
| `all` | Both |

The default is `route` because that is what the endpoint and every page on it say, so a caller that
names no scope is asking about the vans. `scope` narrows and never widens: naming a depot in
`assignedBusinessPartnerCode` under `scope=route` answers with nothing. The single-customer reads —
`/{id}/sales`, `PUT`, `DELETE` — take no scope: they name one row, whichever population it is in,
which is how vending writes its vendors through this base route.

| Method | Endpoint | Permission | Description |
|--------|----------|------------|-------------|
| GET | `/api/route-customers` | `customers.view` | The route customers (`scope`, see below) |
| GET | `/api/route-customers/sales-summary` | `customers.view` | Sales per route customer, dormancy included; `monthsOfHistory` (0–12) adds sales per calendar month |
| GET | `/api/route-customers/product-mix` | `customers.view` | What they buy |
| GET | `/api/route-customers/product-sales` | `customers.view` | What each customer buys, per item and currency |
| GET | `/api/route-customers/{id}/sales` | `customers.view` | One shop's sales (`from`, `to`) |
| POST | `/api/route-customers` | `customers.create` | Create one |
| PUT | `/api/route-customers/{id}` | `customers.edit` | Update one |
| DELETE | `/api/route-customers/{id}` | `customers.delete` | Delete one |
| GET | `/api/route-customers/visit-days` | `customers.view` | Which weekdays the van calls (`routeCustomerId`, `assignedBusinessPartnerCode`). `visitDays` is the days called on every week; `tripDays` is an upcountry truck's, each a `weekNumber` (the trip, from 1) and a `dayOfWeek` |
| PUT | `/api/route-customers/{id}/visit-days` | `customers.edit` | Replace the days one shop is called on every week; its `tripDays` are left as they are |
| POST | `/api/route-customers/schedule-import` | `customers.edit` | Check (`validateOnly`) or save the office's route workbook as every truck's calling days; matches outlet names to shops, replaces each matched truck's schedule. A sheet's `weekNumber` is its trip (`0` every week, null to work it out from the towns in its name) |

| Endpoint | Parameters |
|----------|------------|
| `/api/route-customers` | `assignedBusinessPartnerCode`, `activeOnly` (default **true**), `scope` (default **route**) |
| `/sales-summary` | `assignedBusinessPartnerCode`, `from`, `to`, `dormantDays`, `includeInactive` (default **true**), `scope` (default **route**) |
| `/product-mix` | `assignedBusinessPartnerCode`, `routeCustomerId`, `from`, `to`, `top` (default `0`, meaning no cap), `scope` (default **route**) |
| `/product-sales` | `assignedBusinessPartnerCode`, `from`, `to`, `scope` (default **route**) |

`product-sales` is the product mix keyed one level finer — one row per customer, item and currency —
so the Depots & vendors workbook can rank vendors and items from a single read. `lineTotal` is the
lines' own totals: a vending till prices lines before VAT, so for vending it adds up to sales less VAT.

The two list defaults disagree on purpose: the plain list hides inactive shops, the sales summary
counts them, because a shop that went quiet is the thing a dormancy report exists to show.

`sales-summary` separates a **lapsed** shop from one that has **never bought**, and the two counts
are disjoint. Both are read from the all-time `lastSaleAt` rather than from the window's sale count —
a shop with no sales inside the window has not necessarily never bought, and answering it from the
window files every lapsed shop under never-converted. `dormantDays` sets the threshold between them.

The calling days are the **plan** - which weekdays a van is due at a shop - and are what the
ordering app reads to tell a customer their next delivery date and their cut-off. They are not
`VanRouteDayEntity`, which records what a rep actually did on a given day; a van that skips a shop
must not retroactively edit the schedule it is measured against. An empty list is a legitimate state
meaning "not yet known", and a shop in that state can still order: it goes on the next available run.

The handset has its own set, keyed by the customer code rather than by the `{id}` it is never
told: `POST /api/vansales/customer` creates one, `PUT /api/vansales/customer/{code}` corrects
one, `DELETE /api/vansales/customer/{code}` removes one, and
`GET /api/vansales/customer/{code}/history` answers the same question as `{id}/sales` above.
Each resolves which shop on the caller's own route that code names and then hands off to the
handler above, so a van and the office never have two different ways to change or read a route
customer — see [Van Sales](#34-van-sales).

#### Vending

**Base route:** `/api/vending`  
**Auth:** Bearer + `ApiAccess`, roles Admin, Manager, Cashier

The vending depots are route customers seen from the other side: a depot is the business partner a
`CartVendor` account sells on, and its vendors are the route customers under that partner. One vendor
at a time is still written through `/api/route-customers` above; this is the read that puts depots,
their cashier accounts and their vendors on one page, and the bulk upload that spans depots.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/vending/overview` | `depots` (per business partner: `warehouseCodes`, `costCentreCodes`, cashier and vendor counts, `setupProblem` when active cashiers disagree on warehouse or cost centre, `vendorCodePrefix`, `nextVendorCode` and `vendorCodeProblem`), `accounts` (every CartVendor account with its business partner, cost centre, single warehouse, active vendor count, `lastLoginAt` and `setupProblem` from the same resolver a sale runs) and `vendors` (every vendor under those partners, removed ones included) |
| POST | `/api/vending/vendors/import` | Checks (`validateOnly: true`, the default) or adds a sheet of vendors. Also needs `customers.create`. Body `{ validateOnly, rows: [{ rowNumber, depot, code, name, surname, phone, email, address, vatNumber }] }`, at most 1000 rows. Answers 200 with `imported`, `createCount`, `restoreCount`, `errorCount` and a result per row (`code`, `codeIssued`, `depot`, `action` = `Create` / `Restore` / `Error`, `vendorId`, `errors`). Any row with a problem saves nothing |

Role-gated rather than on `customers.view`: the overview names every vending account and the warehouse
it draws from, and a cart vendor holds that permission to read its own vendor list, not every depot's staff.

**Vendor codes.** A vendor at a vending depot is coded with its depot's warehouse prefix and three
digits: `VMB` for KEFBYC, `VMP` for KEFGRC, `VMM` for CORMACH — `VMB001`, `VMP014`. A code is unique
across every depot. `POST /api/route-customers` and the upload both hold vendors to it: a blank code
takes the prefix's next number (after the highest ever issued, removed vendors included), and any other
code is refused with `Vending.VendorCodeDoesNotFitDepot`. A depot whose warehouse has no prefix, or
whose cashiers draw on warehouses with different ones, cannot add vendors
(`Vending.DepotCannotNumberVendors`). `PUT /api/route-customers/{id}` applies the rule only when the
code or the depot changes, so a vendor under an older code can still be edited where it is; a move to a
depot on another warehouse is refused. Van routes' shops are not affected.

In an upload, `depot` is the business partner code or the warehouse, and may be blank when `code` is
given, because the prefix names the depot. Blank codes are numbered after every code the file names.
A code matching a removed vendor at the same depot restores that vendor; one matching a live vendor is
a row error, not an update.

#### Vending cash-ups

**Base route:** `/api/vending/cash-ups`  
**Auth:** Bearer + `ApiAccess`, roles Admin, Manager, Cashier to read; Admin, Cashier to count; Admin to approve or query

One count per till cashier, per warehouse, per day. A vending count (`source` `Vending`, a `CartVendor`
account at its depot warehouse) is held against that cashier's `KefalosVending` sales; a shop till's
(`source` `Shop`, a `TillOperator` or a `Cashier` pointed at a shop, at the shop's warehouse) against its
`KefalosShopTill` sales; both by `DocDate`, warehouse and `CreatedBy`. A count keeps the kind it was
first saved as. Money is per currency (`USD`,
`ZIG`; a till's `ZWG` is read as `ZIG`) and never added across currencies. Cash variance is
`countedCash - (openingFloat + cash sales)`; a non-cash tender's is `declared - expected`. A sale with no
tender recorded is cash. Credit notes are not taken off: they are raised in the portal, not paid out of
the drawer. Who counted and who approves is read from the signed-in user's account, never the API key.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/vending/cash-ups` | `?from=&to=&warehouseCode=&source=` (at most 92 days, both inclusive). `source` is `vending` (the default: the vending depots, as before), `shop` (the shop tills; `depotName` is the shop's name) or `all`; anything else is 400. Every cashier-day with sales or a count of those kinds, each row with its `source` (`Vending`, `Shop`): per currency `invoiced`, `expectedCash`, `openingFloat`, `countedCash`, `accounted` (counted less float plus non-cash slips), `banked`, `variance`; `status` (`NotCashedUp`, `Submitted`, `Queried`, `Approved`), `needsReason`, `salesChangedSinceCount`. A day with no count has null counted figures and no variance. Also per-currency `totals` (counted figures over counted days only, `openShortfall` on unapproved counts) and `counts` |
| GET | `/api/vending/cash-ups/sheet` | `?cashierUserId=&warehouseCode=&date=`. One cashier's day (vending or shop till; 404 `VendingCashUp.CashierNotFound` for any other account with no count on file) for the capture form, counted or not, with its `source`: expected cash and tenders now, the figures the count was made against, denominations, reason, note, query, `savedByCaller` and who captured, edited and approved it |
| PUT | `/api/vending/cash-ups` | Admin, Cashier. Keys or re-keys a count, vending or shop till: `{ cashierUserId, warehouseCode, businessDate, expectedRevision, currencies: [{ currency, openingFloat, countedCash, banked, depositReference, denominations: [{ value, quantity }] }], tenders: [{ currency, tender, declared }], varianceReason, note }`. Denominations, when given, are the count (`countedCash` must then agree). Tenders are Swipe, Ecocash, Innbucks. 409 `VendingCashUp.Stale` when `expectedRevision` is not the row's (0 for a new day), `VendingCashUp.AlreadyApproved` once approved. A queried count goes back to `Submitted` |
| POST | `/api/vending/cash-ups/{id}/approve` | Admin. `{ expectedRevision }`. 403 `VendingCashUp.CannotApproveOwnCount` for anyone who ever saved the count; 409 `VendingCashUp.SalesChangedSinceCount` when the sales moved since it was saved; 400 `VendingCashUp.ReasonRequired` when any currency or tender is off with no `varianceReason` |
| POST | `/api/vending/cash-ups/{id}/query` | Admin. `{ expectedRevision, note }` (note required). Sends a submitted count back as `Queried` |

A shop till's count is approved and queried here exactly as a vending one. A till account (anything
pointed at a shop, or a cart vendor without the Cashier role) keys only its own drawer at its own
warehouse, whichever endpoint it calls: anything else is 403 `VendingCashUp.NotYourDrawer`. An older
shop till signed in as `Cashier` can therefore no longer key another till's count on `PUT
/api/vending/cash-ups`.

##### Till cash-ups

**Base route:** `/api/DesktopIntegration/cash-up`  
**Auth:** Bearer + `ApiAccess`, roles TillOperator, Cashier, CartVendor. The cashier is always the
signed-in account and the warehouse always the one it sells from (its shop's; a cart vendor's single
assigned warehouse). An account with neither, or not a till, is 403 `VendingCashUp.NoTillWarehouse`.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/DesktopIntegration/cash-up` | `?date=` (yyyy-MM-dd; omitted is today in CAT; a future day is 400 `VendingCashUp.DateInFuture`). The till's own sheet, the same shape as `GET /api/vending/cash-ups/sheet`, with `revision` 0 and `status` `NotCashedUp` until it is counted |
| PUT | `/api/DesktopIntegration/cash-up` | `{ businessDate, expectedRevision, currencies: [{ currency, openingFloat, countedCash, banked, depositReference, denominations: [{ value, quantity }] }], tenders: [{ currency, tender, declared }], varianceReason, note }`, optionally `cashierUserId` and `warehouseCode`, which must then be the till's own (403 `VendingCashUp.NotYourDrawer`). `businessDate` is required. Saved as `PUT /api/vending/cash-ups` saves, with the same validation, 409 `VendingCashUp.Stale` and `VendingCashUp.AlreadyApproved`. Answers the sheet as saved, `savedByCaller` true; the till cannot approve its own count |

---

### 37. Crates

**Base route:** `/api/crates`  
**Auth:** Bearer + the `ApiAccessWithOperator` policy, plus the roles below

Returnable crates: what went out with a delivery, what came back, and the proof for each.

| Method | Endpoint | Roles | Description |
|--------|----------|-------|-------------|
| GET | `/api/crates/transactions` | Admin, Manager, Merchandiser, PodOperator, Operator, Driver, SalesRep | Crate movements (`search`, `status`, `transactionType`) |
| POST | `/api/crates/transactions/ensure-invoice` | Admin, Manager, Merchandiser, Driver | Open the crate transaction for an invoice if it has none |
| GET | `/api/crates/pods` | Admin, Manager, Merchandiser, PodOperator, Operator, Driver, SalesRep | Crate PODs (`search`, `submissionRole`) |
| POST | `/api/crates/transactions/{id}/pods` | Admin, Manager, Merchandiser, PodOperator, Operator, Driver | Upload a crate POD (multipart) |
| POST | `/api/crates/pods/validate-bulk` | Admin, Manager, Merchandiser, PodOperator, Operator, Driver | Check a batch for PODs already held |
| DELETE | `/api/crates/pods/{id}` | Admin, Manager, Merchandiser, Operator, Driver | Remove a POD |
| GET | `/api/crates/grvs` | Admin, Manager, Merchandiser, Driver, SalesRep | Goods-returned notes (`search`, `status`) |
| POST | `/api/crates/transactions/{id}/grvs` | Admin, Manager, Merchandiser | Raise a GRV against a transaction (multipart) |
| POST | `/api/crates/opening-balances` | Admin | Seed a shop's crate balance (multipart) |
| PUT | `/api/crates/opening-balances/{id}` | Admin | Correct one |
| DELETE | `/api/crates/opening-balances/{id}` | Admin | Remove one |

The multipart routes carry `[MaxRequestBodySize]` of 20 MB — see
[Request size limits](#security-headers--middleware). Both POD and GRV uploads take a
`clientRequestId` form field; see [Idempotency](#idempotency), which they need more than most,
because the handset retries an upload from four different triggers over one queue.

---

### 38. Merchandiser

**Base route:** `/api/Merchandiser`  
**Auth:** Bearer + `ApiAccess`; the exceptions are noted per row

Which products a merchandiser may sell, and the orders they capture on the handset.

**Product assignment.** Every assignment route comes in a pair — one global, one for a named
merchandiser — and the only difference is the `{userId}` segment:

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Merchandiser` | The merchandisers |
| GET | `/api/Merchandiser/products` | The globally assigned products |
| GET | `/api/Merchandiser/{userId}/products` | One merchandiser's products |
| POST | `/api/Merchandiser/products` | Assign products globally |
| POST | `/api/Merchandiser/{userId}/products` | Assign products to one merchandiser |
| DELETE | `/api/Merchandiser/products` | Unassign globally |
| DELETE | `/api/Merchandiser/{userId}/products` | Unassign from one merchandiser |
| PUT | `/api/Merchandiser/products/status` | Activate or retire globally |
| PUT | `/api/Merchandiser/{userId}/products/status` | Activate or retire for one merchandiser |
| GET | `/api/Merchandiser/sap-sales-items` | SAP items eligible to be assigned |

Both `DELETE` routes take a **body** (`AssignMerchandiserProductsRequest`), not a query string.

**Handset routes.** These are what the merchandiser app calls:

| Method | Endpoint | Auth | Description |
|--------|----------|------|-------------|
| GET | `/api/Merchandiser/mobile/categories` | `ApiAccess` | Product categories |
| GET | `/api/Merchandiser/mobile/active-products` | `ApiAccess` | The catalogue (`search`, `category`, `page`, `pageSize`) |
| GET | `/api/Merchandiser/{userId}/active-products` | `ApiAccess` | One merchandiser's catalogue (`search`, `category`) |
| GET | `/api/Merchandiser/mobile/customer/{cardCode}/products` | `ApiAccess` | What may be sold to one customer (`search`, `category`) |
| POST | `/api/Merchandiser/mobile/order` | `salesorders.create` | Capture an order |
| GET | `/api/Merchandiser/mobile/orders` | `ApiAccess` | Captured orders |
| GET | `/api/Merchandiser/mobile/orders/{id}` | `ApiAccess` | One order |
| GET | `/api/Merchandiser/mobile/orders/by-client-request/{clientRequestId}` | `ApiAccess` | Recover an order by its idempotency key — see [Idempotency](#idempotency) |

`pageSize` on `mobile/active-products` defaults to **0**, which means no paging rather than an empty
page. `GET /api/Merchandiser/mobile/orders` takes `page` (1), `pageSize` (20), `status`, `fromDate`,
`toDate`, `search`, `cardCode`.

**Capture does not refuse an order on credit.** A mobile order arrives unpriced, and an unpriced
order can only be measured against the customer's standing balance, so the order is captured, held
on the web, and refused at the point of posting instead. `POST /mobile/order` carries a 5 MB
`[MaxRequestBodySize]`.

| Method | Endpoint | Roles | Description |
|--------|----------|-------|-------------|
| POST | `/api/Merchandiser/backfill-product-details` | Admin | One-off repair of stored product details |
| POST | `/api/Merchandiser/backfill-mobile-order-tax` | Admin | One-off repair of stored order tax |

---

### 39. Sync & SAP Connection

**Base route:** `/api/Sync`  
**Auth:** Bearer + `ApiAccess`; `queue/process`, `item-tax-groups`, `item-uoms` and `transfer-request-items/clear` are Admin

The health of this API's link to SAP, and the offline queue that holds documents while it is down.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Sync/status` | The sync dashboard |
| GET | `/api/Sync/sap-connection` | Whether SAP is reachable now |
| GET | `/api/Sync/sap-availability` | Whether a SAP outage is declared, and the sales recorded since that SAP does not have yet (the staff banner). With SL Health configured: `explanation` (why, in words for staff), and `isSlow` / `slowSinceUtc` when SAP answers a ping but SL Health finds its logins or queries failing |
| GET | `/api/Sync/health` | Health summary |
| GET | `/api/Sync/queue` | Offline queue status |
| GET | `/api/Sync/queue/status` | The same action on a second route |
| GET | `/api/Sync/queue/items` | The queued transactions |
| GET | `/api/Sync/cache-status` | Per-cache sync state |
| GET | `/api/Sync/logs` | Connection log (`count`, default 50) |
| POST | `/api/Sync/test-connection` | Probe SAP now |
| POST | `/api/Sync/queue/{id}/retry` | Retry one queued transaction |
| POST | `/api/Sync/queue/{id}/cancel` | Cancel one |
| POST | `/api/Sync/queue/process` | **Admin.** Drain the queue now |
| POST | `/api/Sync/item-tax-groups` | **Admin.** Copy item VAT groups from SAP now |
| POST | `/api/Sync/item-uoms` | **Admin.** Resolve the SAP UoM for the item/UoM pairs orders use |
| POST | `/api/Sync/transfer-request-items/clear` | **Admin.** Make tills re-read their transfer-request item list from SAP. `204` |

`/queue` and `/queue/status` are two routes on one action, not two endpoints — they answer
identically, and neither is deprecated.

`item-tax-groups` is the only thing that fills this table — nothing runs it on a schedule; Web →
Settings → Data Sync calls it. It reads every sellable item's VAT group from the SAP item master, bypassing the six-hour cache, into
`SapItemTaxGroups`, the table till sales are taxed from and `DesktopIntegration/tax/item-rates`
serves. It answers with the counts, each item whose group changed (`itemCode`, `was`, `now`), and
any group in use with no configured rate or tax id. A failed or empty SAP read changes nothing and
answers an error; a sync already running answers 409. Tills re-read within four hours, or on Refresh.

`item-uoms` stores the canonical SAP unit of measure for every item/UoM pair on the last 120 days of
orders and the active catalogue, so an order approval finds it instead of resolving it while a rep
waits. Pairs already stored cost nothing. Nothing runs it on a schedule; Web → Settings → Data Sync
calls it. It runs at background SAP priority, answers `pairs`, `warmed`, `failedBatches` and
`completedAtUtc`, answers an error only when no batch could be resolved, and 409 while one is running.

`transfer-request-items/clear` drops the hour-long hold on `DesktopIntegration/transfer-requests/items`,
so an item just flagged `U_SalesItem` and `U_VanSale` in SAP appears the next time a till opens its
request screen. The last list read is kept for a SAP outage. The Products sync in Settings sends it.

---

### 39a. Call Timings

**Base route:** `/api/call-timings`  
**Auth:** `AdminOnly`

How long this API's own requests and its SAP Service Layer calls have been taking, from the API's
memory. Nothing behind it asks SAP or the database, so it answers while SAP is the thing that is stuck.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/call-timings` | `window` = `15m`, `1h` or `today` (default; since midnight CAT). Answers the SAP calls in flight with their age and stage, p50/p95 of time at SAP per read family, the 25 slowest SAP calls with their outcome and the route that sent them, slot waits, the busiest inbound routes and the callers. 400 for any other window |

Every SAP call through either SAP client is timed by `SAPCallTimingHandler`, outermost in the
pipeline, so a read the stuck-read hold, the family cap or the circuit breaker refused counts as
`not-sent`. Outcomes are `ok`, `error`, `timeout` (the client's timeout, a breaker deadline, or a 504),
`gave-up` (the caller or its own budget stopped waiting) and `not-sent`; `presumedStuck` uses the
stuck-read hold's rule. A read is grouped under its `SAP:ReadFamilies` family, else by its query code
less the 12-character SQL hash; any other call by method and entity (`POST Invoices`). Keys in
parentheses and query strings are never kept.

Inbound requests are timed by `InboundCallTimingMiddleware` and kept by route template, never by path.
The caller is read off the request: `Handset · <app>` (the phone headers); from the Web
(`X-Client-App: web-portal`): `Web` (a member of staff's token), `Customer portal` (`X-Web-Surface:
customer-portal`, sent for a `/customer-portal` page and for the partner lookup behind a portal
sign-in), `Web · background` (no `X-Web-Surface`: the Web's
cache sweeps and jobs) and `Web · no user` (a staff page with nobody signed in). `X-Web-Surface` is a
label for counting, never a credential. The rest: `Key · <name>` (an API key alone), `Till /
bearer only` (a user token with no key and no client header, which is how the KefShop till calls)
and `Anonymous`. SignalR hub connections are not timed.

Both are fixed-size rings in memory (`CallTimings:SapCallCapacity` 100 000, `InboundCallCapacity`
150 000, roughly 5 MB and 7 MB). A full ring drops its oldest call, and `sapCoverageStartUtc` /
`inboundCoverageStartUtc` say from when the figures run; a recycle starts both empty.
`CallTimings:Enabled` false stops recording and the endpoint answers `enabled: false`.

---

### 40. WhatsApp

**Base route:** `/api/whatsapp`  
**Auth:** Bearer + the `AdminOnly` policy — **except the webhook**, which is anonymous

Outbound and inbound WhatsApp through an OpenWA bridge. A session is one connected handset number;
it is started, scanned from a QR code, and then sends.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/whatsapp/health` | Bridge health |
| GET | `/api/whatsapp/messages` | Inbox (`page` 1, `pageSize` 50, `search`). Rows carry no raw payload |
| GET | `/api/whatsapp/messages/{id}/raw` | One row's webhook body as received, attachment included. `404` for an unknown id |
| GET | `/api/whatsapp/sessions` | The sessions |
| POST | `/api/whatsapp/sessions` | Create one. Answers `201`, and registers the inbound webhook |
| POST | `/api/whatsapp/sessions/{sessionId}/start` | Start it |
| POST | `/api/whatsapp/sessions/{sessionId}/stop` | Stop it |
| GET | `/api/whatsapp/sessions/{sessionId}/qr` | The QR code to scan |
| GET | `/api/whatsapp/sessions/{sessionId}/webhook` | Whether OpenWA delivers this session's messages here |
| POST | `/api/whatsapp/sessions/{sessionId}/webhook` | Register or repair that delivery |
| POST | `/api/whatsapp/sessions/{sessionId}/messages/send-text` | Send a message |
| POST | `/api/whatsapp/sessions/{sessionId}/messages/reply` | Reply to one |
| POST | `/api/whatsapp/webhook/openwa` | **Anonymous.** Inbound from the bridge. `application/json` only, answers `202` |

The webhook is the one route on this controller outside `AdminOnly`, because the bridge is not a
user. Everything else refuses anyone who is not an admin.

The webhook takes a body of up to **20 MB** (`[MaxRequestBodySize]`, the server cap), where other
JSON routes take 1 MB. OpenWA posts a received attachment inside the body, base64 in
`data.media.data`, so the body is about 4/3 of the file: an image of up to 5 MB fits, and audio, video
or a document up to about 15 MB. A larger body is answered `413`, and OpenWA drops it after three
retries. The attachment is kept in the row's `RawPayload`.

That is why the inbox list leaves `RawPayload` out: with attachments kept whole, a page of 50 could
carry tens of MB of base64. `GET .../messages/{id}/raw` answers one row's body, verbatim and as
`application/json`. The operator console reads it when a message's *Raw payload* is opened, and shows
it with every string value over 2,048 characters replaced by a note of its length.

A paired session delivers nothing on its own: OpenWA posts events only to webhooks registered
against that session. Creating or starting a session registers one aimed at `OpenWA:WebhookPublicUrl`
and signed with `OpenWA:WebhookSecret`, and `GET .../webhook` reports whether OpenWA is actually
holding it. When it is not, the inbox stays empty and nothing anywhere reports an error — which is
what the `Delivery` row on the operator console and `scripts/Test-WhatsAppDeliveryPath.ps1` exist to
catch.

---

### 40a. Customer Documents on WhatsApp

**Base routes:** `/api/customer-whatsapp-contacts`, `/api/customer-document-deliveries`  
**Auth:** Bearer + `ApiAccess`, then the permission in each row  
**Audit:** saving, opting out and removing a number, and requesting, resending and withdrawing a send,
each write a row; so does a change to the settings.

Customers' WhatsApp numbers, kept with the consent they were given under, and the invoices sent to
them. Every send is a row in `CustomerDocumentDeliveries` that one clustered Quartz job,
`customer-document-delivery`, sends through OpenWA. A request never calls WhatsApp itself: it queues
the row, starts the job, and answers `202`.

**Numbers**

| Method | Endpoint | Permission | Description |
|--------|----------|------------|-------------|
| GET | `/api/customer-whatsapp-contacts` | `customers.whatsapp.manage` or `invoices.send_whatsapp` | A customer's numbers (`cardCode` or `routeCustomerId`) |
| GET | `/api/customer-whatsapp-contacts/register` | `customers.whatsapp.manage` | Every saved number, newest consent first, with who recorded it, sends made and counts by state. `search` (name, card or route code, recorder, or any run of the number's digits), `state` (`auto`, `request`, `optedout`, `notonwhatsapp`, `removed`), `source` (`Web`, `VanHandset`, `Till`), `contactId`, `page`, `pageSize` |
| GET | `/api/customer-whatsapp-contacts/{id}` | `customers.whatsapp.manage` | One saved number in full: who first added it (`addedBy`, kept even after a later save overwrites `consentRecordedBy`), its last five sends with sent and waiting counts, and its history newest first, from the audit trail plus the row itself (`who` is null where nothing recorded it). `404` `CustomerDocuments.ContactNotFound` |
| GET | `/api/customer-whatsapp-contacts/phone-check` | `customers.whatsapp.manage` or `invoices.send_whatsapp` | Normalise a typed number (`phone`) and say whether it is opted out or already saved. Asks nothing of WhatsApp |
| POST | `/api/customer-whatsapp-contacts` | `customers.whatsapp.manage` | Save a number. Needs `consentConfirmed`; `alsoApplyToCardCodes` saves it on the same shop's other currency cards in one transaction. The number documents are sent from is refused: `400` `CustomerDocuments.SendingNumberGiven` |
| PUT | `/api/customer-whatsapp-contacts/{id}` | `customers.whatsapp.manage` | Change the name, or whether new invoices go to it automatically |
| POST | `/api/customer-whatsapp-contacts/{id}/opt-out` | `customers.whatsapp.manage` | Stop every document to that number, on every customer it is saved on |
| POST | `/api/customer-whatsapp-contacts/{id}/check` | `customers.whatsapp.manage` | Ask WhatsApp whether the number has an account. Capped a day |
| DELETE | `/api/customer-whatsapp-contacts/{id}` | `customers.whatsapp.manage` | Take the number off the customer. `204` |

A number is stored in E.164: `0771 234 567` becomes `+263771234567`. A customer holds at most three.
Selling-account cards are refused (shop tills, vans, cart vendors), because their invoices belong to
many buyers. A van's shops are route customers: their numbers are saved with `routeCustomerId`. An opt-out is by number, and holds until the number is saved again with new consent.

**Sends**

| Method | Endpoint | Permission | Description |
|--------|----------|------------|-------------|
| GET | `/api/customer-document-deliveries` | `invoices.view` | One invoice's sends (`sapDocEntry`), numbers masked |
| POST | `/api/customer-document-deliveries/invoices/{docEntry}` | `invoices.send_whatsapp` | Send an invoice to saved numbers (`contactIds`), a number typed for this send (`oneOffPhone` with `consentAffirmed`), or both. `202`. A typed number that is the one documents are sent from is a `400` `CustomerDocuments.SendingNumberGiven` |
| GET | `/api/customer-document-deliveries/invoices/{docEntry}/preview` | `invoices.send_whatsapp` | The PDF, file name and caption that would be sent, or why it cannot go yet |
| POST | `/api/customer-document-deliveries/{id}/retry` | `invoices.send_whatsapp` | Send again as a new row. `confirmNotReceived` is required when the first may have arrived. `202` |
| POST | `/api/customer-document-deliveries/{id}/cancel` | `invoices.send_whatsapp` | Withdraw a send that has not started |
| GET | `/api/customer-document-deliveries/log` | **Admin** | Every send, newest first (`status` or `attention`, `trigger`, `search`, `fromDate`, `toDate`, `page`, `pageSize` ≤ 200) |
| GET | `/api/customer-document-deliveries/status` | **Admin** | The session, today's counts against the caps, and what is waiting |
| PUT | `/api/customer-document-deliveries/settings` | **Admin** | The session documents go from (`whatsAppSessionId`; blank leaves it to be chosen automatically), `stopSending` to stop every send, automatic sending on or off, and the automatic daily cap |

**Nothing has to be set up before a send.** With no session saved, the gateway's ready session is
chosen and saved the first time one is needed, by a send or by the delivery job's next pass: the one
named `CustomerDocuments:PreferredSessionName` (`customer-documents`) when several are ready, otherwise
the only ready one. `status` then shows it with `settingsChangedBy: "Chosen automatically"`. A send is
refused with `CustomerDocuments.SessionNotConfigured` only when the gateway was asked and has no ready
session, or several with none carrying that name; a node that cannot reach the gateway queues the send
for the node that can. `stopSending: true` is the one thing that is never overridden: `status` reports
`sendingStopped`, sends answer `CustomerDocuments.SendingStopped`, and no session is chosen until the
settings are saved again without it. Automatic sending is **on** until someone saves it off.

A manual send refuses a cancelled invoice, a reposted one, and a consolidated till or van invoice,
whose buyer is not the card it is posted to. With `saveAsContact` the typed number is saved on the
invoice's customer; on a selling account, where no number may be saved, the invoice is still sent to
it for that send only and the row carries no `contactId`.

**The document is the one the sale was filed as.** A sale filed with ZIMRA as a 48 mm receipt goes out
as the **till slip** the van's printer gives (`Kefalos-Receipt-{number}.pdf`): one narrow page, 32
columns, seller block, buyer, lines, total, QR and the fiscal details under it. Everything else is the
A4 Fiscal Tax Invoice PDF the invoice download serves (`Kefalos-Invoice-{number}.pdf`). The form is
the one the fiscaliser chose: the partner's print form on Settings → Fiscalisation
(`/api/fiscalisation-settings/print-forms`) for the sale behind the invoice's `U_Van_saleorder`, which
only till, vending and van sales follow; a receipt a handset signed itself is always a slip, and an
invoice with no such sale behind it is always A4. Both print the same lines and totals. `preview`
answers with whichever would be sent.

Either goes only once its fiscal receipt is confirmed: by the invoice's sale reference first, then by
a fiscal transaction whose customer, total and date all agree, then by asking the device. Until then
the send waits, and after `CustomerDocuments:MaxFiscalWaitHours` it is held for a person.

**Van sales.** After every sale the handset calls `POST /api/vansales/sale/{vanOrder}/whatsapp`
(§ Van Sales) with no number. A shop with a saved number has the invoice queued for it there and then,
with nothing asked of the rep or the customer; a shop without one answers `needs_number`, the rep
takes the number once, and it is saved on the shop for every invoice after. Either way the send is a
`trigger: Counter` row naming the sale; it waits as `WaitingForFiscal` until the sale's row carries its
SAP numbers, then takes them and goes as that invoice, printed with the route customer as the buyer.
A sale the handset never asks about — made offline, or raised at the office — is sent by the scan
below, because the saved number is marked for automatic invoices.

**The number documents are sent from is nobody's customer number.** Typed in the customer's place
it sends their invoice to the office, and saved on the shop it takes every invoice after; the one
such send that was tried was answered `500` by the gateway, which reads as a send that may have
arrived. So the sending session's own number is refused wherever a number is typed — at the van, in
the invoice's Send dialog, and when saving one on a customer — with
`CustomerDocuments.SendingNumberGiven`, before anything is queued or saved. The gateway is asked for
its number only then; when it cannot say, the number is accepted, and the delivery job fails such a
row with the reason before calling the gateway. That also covers a number saved before this rule,
and a session later paired to a number some customer already holds.

A van invoice is billed to the van's own card, so every send of one, automatic or by hand, goes to
the **shop**: the invoice's `U_Van_saleorder` is matched to the van sale row (or, for an online sale,
its confirmed reservation) and the route customer it records. Its numbers are the shop's
(`routeCustomerId`), a number typed for it is saved on the shop, and the PDF names the shop. A sale row
that records a different SAP DocEntry is a stale link: the invoice is not sent to anyone automatically
and a person must type the number to send it to. A number that was already sent the invoice, from the van or by
hand, is not sent it again automatically. `/van-sales/invoices` shows the WhatsApp panel in the drawer
of any invoice SAP holds; `GET /api/van-sales/invoices` rows carry `routeCustomerId` for it.

**Automatic sends.** A second clustered job, `customer-invoice-scan`, reads the invoices SAP has
posted since its last pass, every two minutes, and queues a `trigger: Auto` row for each number on
the invoice's own card that is marked for automatic invoices. It never sends anything itself; the
delivery job does, under the same checks. Its first pass only records the newest DocEntry, so no
invoice from before it started is ever sent. Cancelled and consolidated invoices, and anything on a
selling account, get no row. A reposted invoice, or one dated more than
`CustomerDocuments:AutoMaxDocumentAgeDays` (7) back, gets a `Skipped` row saying why. With automatic
sending off the scan still moves on, so switching it on never sends the backlog. `status` reports
when it last ran (`invoiceScanAtUtc`, `invoiceScanLastDocEntry`).

**Statuses.** `Pending`, `Preparing`, `WaitingForFiscal` and `Sending` are on their way. `Sent` and
`SentUnconfirmed` are finished; the second means WhatsApp accepted the message without giving it an
id. `Uncertain` means the call was cut off: the job settles it from OpenWA's own message log rather
than sending again. `Held` needs a person. `NotOnWhatsApp`, `Failed`, `Cancelled` and `Skipped` are
final. A send that may already have arrived is never repeated by the job.

**Limits.** Sends go one at a time with a randomised gap. They are capped per pass, per hour, per CAT
day, per number per day, and per person per day for typed numbers. Automatic sends also keep to the
window in `CustomerDocuments` and to the cap set on `/whatsapp-deliveries`. Choosing *None* there
(`stopSending`) stops every send; the job then waits without claiming anything.

---

### 40b. Daily Sales on WhatsApp

**Base route:** `/api/daily-sales-whatsapp` · **Admin** only

Yesterday's sales as one WhatsApp message, the two tables of the office's daily sheet: van takings per
route (US dollars, VAT included — the daily truck report's figures) and one shop's units sold for a
fixed list of products, with the shop's dollar total. Sent from the customer documents session. Off
until an admin saves it on in Settings → Email Reports.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/daily-sales-whatsapp/settings` | `enabled`, `recipients` (E.164), `shopWarehouseCode`/`shopName`/`shopHeading`, `vanRows` and `productRows` (each `label`, `codes`, `showArea`), who saved it, and `lastSentFor`/`lastSentTo` |
| PUT | `/api/daily-sales-whatsapp/settings` | Save them. Local numbers take `CustomerDocuments:DefaultCountryCode`; an unknown shop or a number that is not one is a `400`. Empty `vanRows` lists every route under its own name |
| GET | `/api/daily-sales-whatsapp/preview` | The report for `date` (yesterday when omitted) laid out by the saved settings, with the exact `message` text. Sends nothing |
| POST | `/api/daily-sales-whatsapp/send` | Send now: `tradingDate` (yesterday when null) to `recipients`, or the saved numbers when empty. Answers `sentTo`, `unconfirmed` and `failed` per number |

**The van table.** Each row adds up the route codes it lists; `showArea` appends where the truck
worked that day ("UPC 1 - Zaka"). A route no row lists is counted on an "Other routes" line, and van
sales by a login on no route on "No route", so the total is always the whole fleet. Takings in other
currencies are stated under the total, not in it.

**The shop table.** Units sold per row's item codes at the chosen shop's warehouse that day, shop tills
only (vending and van sales excluded), before credit notes and in any currency. The total is every
dollar sale at the shop, not only the listed products.

**The schedule.** `daily-sales-whatsapp` fires every quarter hour from 07:15 to 09:45 CAT and sends
yesterday only to the saved numbers that do not have it yet, so a gateway that is down at 07:15 is
caught up later and nobody is sent it twice. A send WhatsApp did not confirm (no answer in time, or
no message id) counts as sent and is not repeated.

---

### 41. Email

**Base route:** `/api/Email`  
**Auth:** Bearer + `ApiAccess`

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/Email/test` | Send a test email to the address in the body, to check the SMTP settings |
| POST | `/api/Email/send` | Send an email now |
| POST | `/api/Email/queue` | Queue one for later (`category`) |
| POST | `/api/Email/process-queue` | Drain the queue now; answers `{ message, sent, retrying, failed, expired }` |

The `email-queue` Quartz job drains the queue every minute, so `/process-queue` is only needed to
skip the wait. The queue holds what `/queue` is given and staff password reset emails
(`POST /api/Password/reset/request`). A pass does nothing while `Email:Enabled` is off. Each email
gets three attempts, and one still unsent 24 hours after it was queued is dropped (`Failed`) rather
than sent late. Before 2026-10-26 nothing drained the queue on a schedule, and reset emails were
stored in a shape the drain could not read, so none were ever sent.

Every route here needs a token. `/test` carried `[AllowAnonymous]` until 2026-08-17, which let an
unauthenticated caller make this server send mail from its own SMTP identity to any address they
named; nothing called it that way, and it is now authenticated like the rest.

---

### 42. Push Notifications

**Base route:** `/api/PushNotification`  
**Auth:** Bearer + `ApiAccess`; `/send` is Admin  
**Audit:** `register`, `unregister` and `send` each write a row. The `send` row names the audience — a
user, a role, or every registered device when neither is given — and how many devices were reached,
because nothing else records that a broadcast happened.

| Method | Endpoint | Auth | Description |
|--------|----------|------|-------------|
| POST | `/api/PushNotification/register` | `ApiAccess` | Register this device's FCM token |
| POST | `/api/PushNotification/unregister` | `ApiAccess` | Drop a token |
| GET | `/api/PushNotification/devices` | `ApiAccess` | The caller's registered devices |
| POST | `/api/PushNotification/send` | **Admin** | Send a push |
| POST | `/api/PushNotification/test` | `ApiAccess` | Send a test push to the caller's own devices |

Not every push is a tray notification: a merchandiser catalogue refresh is a data-only message the
app acts on silently. See [Notifications](#25-notifications) for the in-app bell, which is a
separate mechanism.

**Van stock arrivals are a second data-only message.** When the transfer listener's webhook records
a line landing in a warehouse (`ProcessTransferEventHandler`), it raises `StockTransferReceivedEvent`;
`StockTransferReceivedHandler` in the van sales feature sends the active `ADR`/`Sales` accounts
assigned to that warehouse a silent push with `changeType: "VanStock"`, `warehouseCode`,
`fromWarehouse`, `transferDocEntry`, `transferDocNum` and `changedAtUtc`. One push per transfer
document, not per line — the handset re-reads its whole warehouse on the signal and reconciles its
own ledger from that, so a load booked after the van's morning position reaches the handset the next
time it has signal instead of the next time the rep pulls the stock screen down. Every data-only push
also carries `is_silent_in_foreground: "true"`, which is what keeps the handset's FCM plugin from
raising a blank tray entry for it.

**Beside the signal, each `Sales` rep on that warehouse is told in words** — a stored notification
addressed to them (`Category`/`EntityType` `InventoryTransfer`, `EntityId` the transfer's
DocEntry, title "Stock loaded onto {warehouse}"), which the handset opens on the transfer. `ADR`
accounts get the signal only; they have no transfers screen. Once per rep per transfer, checked
against the stored notifications, so a restart does not repeat it and a rep the request conversion
already told about this transfer ("Stock request #N is on its way") is not told twice. A line with
no DocEntry raises no notice. The notice never carries `changeType`, or the handset would take it
for the signal.

---

### 43. Exception Center

**Base route:** `/api/exception-center`  
**Auth:** Bearer + `ApiAccess`

One place for the things that failed and are still waiting on a human — across sources, rather than
one queue per feature. An item is addressed by its `{source}` and `{itemKey}` together, because the
key is only unique within the source.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/exception-center` | The dashboard (`limit`, default 100; `assignee`) |
| POST | `/api/exception-center/items/retry-batch` | Retry many at once |
| POST | `/api/exception-center/items/{source}/{itemKey}/retry` | Retry one |
| POST | `/api/exception-center/items/{source}/{itemKey}/acknowledge` | Mark one as seen |
| POST | `/api/exception-center/items/{source}/{itemKey}/assign-to-me` | Take ownership |

---

### 43a. Live Transactions

**Base route:** `/api/live-transactions`  
**Auth:** Bearer + `ApiAccess`; **Admin, Manager**

One timeline of what is happening now: this system's till and van sales, invoices, incoming payments
and mobile payments, merged with the Fiscalisation platform's receipts (from every source), failed or
retried attempts and fiscal day opens and closes. Each fiscal receipt or attempt carries
`linkedEventId` when it could be matched to the sale (by external reference) or invoice (by SAP DocNum)
it fiscalised. Drives the `/live-transactions` page.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/live-transactions/feed` | Events at or after `since` (UTC; default the start of today, CAT; at most 7 days back), oldest first, up to `limit` (1–1000, default 300) |

Paging: when `hasMore` is true, ask again from the last event's `occurredAtUtc`. A poller should ask
from a little before its newest event, since a row stamped earlier can commit later, and de-duplicate
on `eventId` — an event whose row changes (a payment completing, a fiscal retry) arrives with a new id.

The fiscal events need a Fiscalisation platform release that serves its activity feed, and the `activity.read` scope on
`Fiscalisation:ApiKey`. A key issued without that scope cannot gain it; replace the key (see the Fiscalisation section). Without them the feed still answers with the local events,
`fiscalFeedAvailable: false` and a `fiscalFeedMessage` saying why.

---

### 44. Approval Process

**Base route:** `/api/approval-process`  
**Auth:** Bearer + `ApiAccess`; the stage and template routes are Admin

The approval engine's own configuration, plus the two decision routes that drive it. Stages are the
steps; a template is the sequence of stages a document type goes through.

| Method | Endpoint | Auth | Description |
|--------|----------|------|-------------|
| GET | `/api/approval-process/stages` | **Admin** | The stages |
| POST | `/api/approval-process/stages` | **Admin** | Create or update one |
| DELETE | `/api/approval-process/stages/{id}` | **Admin** | Delete one |
| GET | `/api/approval-process/templates` | **Admin** | The templates |
| POST | `/api/approval-process/templates` | **Admin** | Create or update one |
| DELETE | `/api/approval-process/templates/{id}` | **Admin** | Delete one |
| POST | `/api/approval-process/transfer-requests/{docEntry}/decision` | `ApiAccess` | Decide a transfer request |
| POST | `/api/approval-process/transfers/{pendingTransferId}/decision` | `ApiAccess` | Decide a held direct transfer |
| GET | `/api/approval-process/transfers/route-preview` | `ApiAccess` | Who a direct transfer with these warehouses would wait on. `transferType` is `Depot` or `Factory`; a factory transfer has no stages, and `sapApprovalTemplates` names the SAP templates that would hold it (empty: it posts at once; `sapApprovalKnown` false: SAP's templates could not be read) |

**A template names lists of warehouses, and every line must fit them.** `fromWarehouses` and
`toWarehouses` replaced the single `fromWarehouse`/`toWarehouse` codes (migration
`TransferApprovalWarehouseLists` carried each code into a one-item list). An empty list matches any
warehouse on that end. A transfer's lines can each name their own source and destination, so the
template holds it only when every line's source is on its From list and every destination on its To
list. One line from an unlisted warehouse passes the transfer to the next template by priority.

**A stage can be limited to one end of the transfer.** `warehouseScope` is `Any` (the default),
`Source` or `Destination`. On a scoped stage an authorizer must also be assigned to one of the
document's warehouses on that end (`User.AssignedWarehouseCodes`); administrators always qualify.
With `approvalPerWarehouse`, each of those warehouses needs its own `approvalsRequired`, so a
return to DISPYOG and DISPCH waits for a stock officer from each. One rejection still stops the
document. Every decision records the warehouses it spoke for (`warehouseCodes`), fixed when it was
given. The stage progress carries `scopeWarehouses` and, per warehouse, `warehouseProgress`.

Migration `SeedDispatchFactoryShopApprovals` added the **Receiving stock officer** stage (Stock
Officer, `Destination`, per warehouse) and two direct-transfer templates at priority 200: **Dispatch
to Factory Shop** (DISPCH, DISPYOG, DISPMILK, DISPICE → KEFSHOP) and **Factory Shop returns to
Dispatch** (the reverse). They are ordinary rows: rename, retarget or delete them like any other.
**Since 2026-11-16 neither template holds anything:** Dispatch ↔ KEFSHOP touches no depot and no van, so
it is a factory transfer, approved by SAP's own templates instead (see Depot and factory transfers above).

The factory shop's stock user is not a stock officer, so migration `SeparateFactoryShopStockApproval`
added a **Factory shop stock** stage (`ShopStock`, `Destination`, per warehouse) and moved **Dispatch
to Factory Shop** onto it, leaving the returns with the Receiving stock officer stage. It moved the
template only while it still held the seeded stage. Approvals opened before it keep their stages.

A warehouse-scoped role (DepotController, ShopStock) may decide a held transfer, and read its stock
check, when one of its `assignedWarehouseCodes` is at **either end**; which end the stage asks for is
the stage's `warehouseScope`. Its other held-transfer actions (editing lines, retrying or recording
the post, withdrawing) still need the source warehouse.

`GET /transfers/route-preview?from=WAREH&to=KEFGRC` answers which template and stages a
transfer would get (for a factory route, `transferType: "Factory"` and the SAP templates instead), without opening anything. `matched: false` means no active template fits and the
transfer cannot be submitted. For each stage, `warehousesWithoutAuthorizer` lists the scope warehouses
nobody but an administrator could approve for, and `authorizerCount` counts the people who could,
leaving out the caller (they cannot approve their own transfer).

The two decision routes are not interchangeable: one keys on a SAP `docEntry` (a transfer *request*
that exists in SAP), the other on a local `Guid` (a transfer held here before it ever reaches SAP).
`/api/InventoryTransfer/pending/{id}/decision` decides the same held transfers through the transfer
controller — see [Inventory Transfers](#17-inventory-transfers).

**Nobody approves their own document.** The engine refuses an approval from the person who raised
the document, and from the person who last sent an approved transfer back by raising its lines
(`ReopenedByUserId`), with 403 `InventoryTransfer.SelfApprovalNotAllowed`. Rejecting is allowed.
That includes Admin, who holds every stage: an administrator's own transfer needs another
administrator. Approvers are notified only of decisions they may give.

**This engine is the only approval control for documents this API creates.** Posting through the SAP
Service Layer bypasses B1's own approval procedures entirely, so a document that skips this engine
reaches SAP unapproved. Documents raised in the B1 client can still be held by SAP's own procedure;
[Credit Note Approvals (SAP)](#50-credit-note-approvals-sap) reads and decides those through SAP's
`ApprovalRequests` rather than mirroring them here.

---

### 45. Fiscal Device Offline Leases

**Base route:** `/api/fiscal-devices`  
**Auth:** Bearer + the `AdminOnly` policy  
**Audit:** `PUT {deviceId}/handset` writes `AssignFiscalDeviceHandset` naming who held the device
before and who holds it after; `PUT {deviceId}/offline-lease` writes `AssignOfflineSigningLease`. A
handover **forced** over a handset still carrying signed receipts is recorded as a failure, so it
stands out: the lease row afterwards is indistinguishable from an ordinary one.

Which handset is allowed to sign receipts for a fiscal device while it is offline. Distinct from the
lease a handset draws for itself at `GET /api/vansales/fiscal/lease` — this is the administrative
view of the same arrangement.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/fiscal-devices/offline-leases` | Every device's offline lease |
| GET | `/api/fiscal-devices/{deviceId}/offline-lease` | One device's |
| PUT | `/api/fiscal-devices/{deviceId}/offline-lease` | Assign or reassign it |
| GET | `/api/fiscal-devices/handsets` | Active van accounts, and the device each already carries |
| GET | `/api/fiscal-devices/{deviceId}/preview` | What the platform says a device is, and whether it may be given to a van |
| PUT | `/api/fiscal-devices/{deviceId}/handset` | Register the handset that signs as this device, or release it |

Registration and nomination are two steps, in that order: a device nobody carries has nobody to
nominate. `preview` answers for device ids this application has never seen — that is the point of it,
since a device being registered for the first time is by definition not one it knows — and reports
what would refuse the registration rather than only whether it passes. `handsetUserId` on `preview` is
optional; without it the device is judged on its own merits, which is what the screen needs while
someone is still typing an id.

The refusal that matters is the operating mode. An `Online` device is one whose receipt sequence FDMS
owns, so a handset signing its own receipts into it forks the chain — that is a server device, not a
van's. Also refused: this server's own `Fiscalisation:DefaultDeviceId`, an expired certificate, a
device another handset already carries, an inactive or non-van account, and a device the platform
cannot describe.

`PUT .../handset` with a null `handsetUserId` releases the device instead of registering it, and
clears its nomination with it. That is the only way a device leaves a handset, which is why it is
where the outgoing van's queue is checked: it answers **409** when that handset is still carrying
signed receipts, or has never said whether it is, and `?force=true` goes through — the same guard as
moving a nomination, for the same reason.

See [Fiscalisation](#32-fiscalisation) for the platform this signs against, and
[Fiscalisation Console](#45a-fiscalisation-console) for the read-only view of devices already in use.

---

### 45a. Fiscalisation Console

**Base route:** `/api/fiscalisation-console`  
**Auth:** Bearer + the `AdminOnly` policy

Read-only. What an operator needs to answer "is anything owed to ZIMRA, and what is stuck" without
reading three pages and a log. Backs `/fiscalisation` in the web app.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/fiscalisation-console/devices` | Per device: operating mode, certificate expiry, fiscal day and hours elapsed against the taxpayer's limit, last receipt numbers, offline-signing holder, receipts not yet handed to the platform |
| GET | `/api/fiscalisation-console/work-queue` | Documents and van sales eligible for or failed at fiscalisation, filtered server-side |
| GET | `/api/fiscalisation-console/fiscal-days` | Per device per day: how far the close-package-submit sequence got, and where it stopped |

The work queue is filtered in the query rather than after the fetch, unlike the fiscal-status filter
on `/api/invoices` — a queue that only sees one page of results cannot tell an operator whether
anything is outstanding.

---

### 46. Batches

**Base route:** `/api/Batch`  
**Auth:** Bearer + `ApiAccess`

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Batch/search` | Find batches by number (`term`, required) |
| PATCH | `/api/Batch/{batchEntryId}/status` | Change a batch's status |

Batch *availability* for a document line is elsewhere:
`GET /api/Invoice/{itemCode}/batches/{warehouseCode}` and
`GET /api/Product/warehouse/{warehouseCode}/item/{itemCode}/batches`.

---

### 47. App Version

**Base route:** `/api/AppVersion`  
**Auth:** anonymous on the policy route, `AdminOnly` on the settings

What a mobile build is told about itself: whether it may keep running, and whether an update is
required or merely offered.

| Method | Endpoint | Auth | Description |
|--------|----------|------|-------------|
| GET | `/api/AppVersion/mobile` | **anonymous** | The version policy for the calling build |
| GET | `/api/AppVersion/mobile/settings` | **AdminOnly** | The stored policy (`appId`) |
| PUT | `/api/AppVersion/mobile/settings` | **AdminOnly** | Update it |

`GET /api/AppVersion/mobile` identifies the caller from the `X-App-Id`, `X-App-Platform` and
`X-App-Version` **headers**, falling back to the `appId`, `platform` and `currentVersion` query
parameters. It is anonymous on purpose: a build that has been locked out still has to be able to ask
why, and a build too old to authenticate is exactly the one that needs the answer.

---

### 47a. Maintenance Mode

**Base route:** `/api/Maintenance`
**Auth:** anonymous on the status route, `AdminOnly` on the settings

The switch that freezes transactions while the system is being worked on — a database restore, a
schema migration, an SAP outage being cleared. An operator picks who it applies to, so it can stop
the vans for a stock take without stopping the office, or stop everything for a restore.

| Method | Endpoint | Auth | Description |
|--------|----------|------|-------------|
| GET | `/api/Maintenance/status` | **anonymous** | Whether the *calling* client is locked out, and what to tell its user |
| GET | `/api/Maintenance` | **AdminOnly** | The stored lockout |
| PUT | `/api/Maintenance` | **AdminOnly** | Turn it on or off |

`/api/Maintenance/mobile/status` and `/api/Maintenance/mobile` are the same three endpoints under
the names the shipped Android builds already call. They are kept, not deprecated: the apps ship on
their own schedule through the Play console.

Every route on this controller is exempt from the lockout itself, under either scope and every
audience. A lockout that froze the switch that lifts it would have to be cleared with a SQL
statement against the database somebody was in the middle of restoring.

#### Who it applies to

`audiences` names who is frozen. The three partition the traffic — every request the API serves is
exactly one of them — so ticking all three genuinely stops everything, and nothing can fall between
them.

| Audience | Who | Recognised by |
|----------|-----|---------------|
| `MobileApps` | The Android handsets: van sales, POD, customer orders | `X-App-Platform: android`, or no platform plus `X-App-Version`/`X-Device-Model` |
| `WebPortal` | The office web portal, including its background cache syncs | `X-Client-App: web-portal`, which `ShopInventory.Web` puts on every API client |
| `OtherClients` | The KefShop tills, the transfer listener, the fiscalisation tool, the customer portal, scripts | Everything else |

Phones are decided first, so a caller sending Android headers is a handset whatever else it claims.
`OtherClients` is a catch-all rather than a list because the till is in another repository and sends
nothing that identifies it — an audience that tried to name its callers would keep trading through a
lockout that claimed to have stopped it. It is blunt, and off by default: turning it on stops the
transfer listener and the fiscal feeds along with the tills.

Absent or empty `audiences` means `MobileApps`, which is what this switch covered before audiences
existed. A stored lockout from before then is read the same way, so an upgrade never widens a
running lockout.

#### Admins keep working in the portal

While `WebPortal` is frozen, a request carrying a signed-in **Admin**'s token is let through.
Somebody has to be able to correct the row that caused the maintenance and see whether it is fixed,
and it is the same person who threw the switch.

The role is read from the **user's own identity**, never from the merged principal. `ShopInventory.Web`
sends its `X-API-Key` and the signed-in user's token on the same request, and the key's identity
carries `Admin` — asked of the whole principal, the exemption would fire for every portal user and
the freeze would stop nobody. This is the same trap
[`ActingUserRoleAuthorizationHandler`](#authorization) exists for.

The exemption is `WebPortal` only. A handset held by an admin is still a handset in a van.

#### What a locked-out client gets

Every refused request answers **`503`** with `Retry-After` and this body, which is the same flat
shape `/api/AppVersion/mobile` uses when it blocks an out-of-date build:

```json
{
  "code": "Maintenance.MobileTransactionsSuspended",
  "message": "Down for the stock migration until 20:00.",
  "maintenance": true,
  "scope": "Transactions",
  "audience": "WebPortal",
  "endsAtUtc": "2026-09-22T20:00:00Z",
  "retryAfterSeconds": 1800,
  "checkedAtUtc": "2026-09-22T19:30:00Z"
}
```

`message` is the operator's own wording when they wrote one, and a built-in sentence otherwise.
`Retry-After` counts down to `endsAtUtc` where there is one and is a flat 300 seconds where there is
not, so a van full of handsets backs off instead of retrying in a loop against an API that is
mid-maintenance.

#### What is withheld

| `scope` | Effect |
|---------|--------|
| `Transactions` (default) | Anything that changes something is refused. Reads keep working, so a rep mid-round can still look up a customer and price an order |
| `All` | Reads are refused too. For maintenance the reads themselves cannot survive — a restore, or a migration that would have the API answer wrongly rather than not at all |

Reads that this API exposes as POSTs because their filter is a body keep working under
`Transactions`: `/api/vansales/sales-order/history`, `/api/vansales/order/history`,
`/api/stock/warehouse/{warehouseCode}/sales` and the two `pods/validate-bulk` routes. Any other POST,
PUT, PATCH or DELETE counts as a transaction, including a route added after this was written.

Signing in, the version check and every route on this controller stay reachable under either scope.
An app that could not sign in would show its user a failed login, and they would read that as their
password being wrong rather than as maintenance.

Under `Transactions` the portal is judged by the same rule as the phones, so the office's searches
that are POSTs because their filter is a body are refused along with its writes. That is the safe
direction, and the banner says so: "you can look, but not save".

#### Narrowing the mobile audience

`appIds` narrows a lockout to named apps (`cheeseman-driver`, `kefalos-so`, `kefalos-vansales`,
`kefalos-customer-orders`). It narrows `MobileApps` **only**, and has no bearing on the portal or the
tills: a lockout on van sales and the web portal still takes the whole portal.

A handset too old to send `X-App-Id` is covered by a lockout that names no apps and is not covered by
one that does — a blanket lockout must not be escapable by an app that declines to identify itself,
and a lockout aimed at van sales must not take down the POD app because a handset could not say which
one it was.

#### Setting it

```json
PUT /api/Maintenance
{
  "enabled": true,
  "scope": "Transactions",
  "audiences": ["MobileApps", "WebPortal"],
  "message": "Down for the stock migration until 20:00.",
  "appIds": [],
  "endsAtUtc": "2026-09-22T20:00:00Z"
}
```

`appIds` empty or absent covers every app. `endsAtUtc` absent leaves the lockout on until somebody
turns it off; where it is set, the lockout stops applying once it passes, without anybody flipping
the switch back — which is what stops the vans being locked out at 08:00 because maintenance ended at
02:00 and whoever started it went to bed. An `endsAtUtc` already in the past is rejected rather than
stored, because it would show on the settings screen as a running lockout while refusing nothing.

The state lives in `SystemConfigs` under `Maintenance.*`, not in configuration, so throwing the
switch needs no deployment and no app pool recycle. Rows written before audiences existed are named
`Mobile.Maintenance.*`; those are read as a fallback and never written, so a lockout that is on
survives the deployment that introduces this. Each API node serves the switch from a snapshot it
refreshes every 5 seconds, so a change reaches every node within that window; the node handling the
write applies it at once. `ShopInventory.Web` drives all of this from **Settings → General →
Maintenance Mode**, and shows a banner on every page while a lockout that covers the portal is
running.

---

### 48. Purchasing Documents

**Auth:** Bearer + `ApiAccess`, plus the permission below

Four SAP purchasing documents on four controllers, all shaped the same way: list, fetch one by
`docEntry`, create. [Purchase Orders](#14-purchase-orders) is the fifth and has more to it.

| Document | Base route | View | Create |
|----------|-----------|------|--------|
| Purchase request | `/api/PurchaseRequest` | `purchasing.requests.view` | `purchasing.requests.create` |
| Purchase quotation | `/api/PurchaseQuotation` | `purchasing.quotations.view` | `purchasing.quotations.create` |
| Goods receipt PO | `/api/GoodsReceiptPurchaseOrder` | `purchasing.grpo.view` | `purchasing.grpo.create` |
| Purchase invoice | `/api/PurchaseInvoice` | `purchasing.invoices.view` | `purchasing.invoices.create` |

Each one answers:

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/PurchaseRequest` | List (`page` 1, `pageSize` 20, `fromDate`, `toDate`) |
| GET | `/api/PurchaseRequest/{docEntry}` | One document |
| POST | `/api/PurchaseRequest` | Create. Answers `201` |
| GET | `/api/PurchaseQuotation` | List (`page` 1, `pageSize` 20, `cardCode`, `fromDate`, `toDate`) |
| GET | `/api/PurchaseQuotation/{docEntry}` | One document |
| POST | `/api/PurchaseQuotation` | Create. Answers `201` |
| GET | `/api/GoodsReceiptPurchaseOrder` | List (`page` 1, `pageSize` 20, `cardCode`, `fromDate`, `toDate`) |
| GET | `/api/GoodsReceiptPurchaseOrder/{docEntry}` | One document |
| POST | `/api/GoodsReceiptPurchaseOrder` | Create. Answers `201` |
| GET | `/api/PurchaseInvoice` | List (`page` 1, `pageSize` 20, `cardCode`, `fromDate`, `toDate`) |
| GET | `/api/PurchaseInvoice/{docEntry}` | One document |
| POST | `/api/PurchaseInvoice` | Create. Answers `201` |

There is no update and no delete on any of the four. `/api/PurchaseRequest` is the one that takes no
`cardCode` filter — a request names what is wanted, not who it will be bought from.

---

### 49. Van Sales Customer Ordering

Orders van sales customers place for themselves in the Kefalos Orders Android app, replacing the
free-text WhatsApp messages someone used to read and retype.

The intake is deliberately **standalone**: a customer's order lives in `VanSalesOrders` and never
touches `SalesOrders` until staff explicitly convert it. That table feeds the SAP posting jobs and
the staff reports, and letting an unvetted customer-facing channel write into it would mean auditing
every existing query in the system for "is this row one a shopkeeper typed?".

#### Customer sign-in

**Base route:** `/api/van-sales-customer/auth`
**Auth:** none on the first four - a customer has no session yet, and refresh exists precisely to be
callable once the access token has expired. Rate limited under the `auth` policy.

**Audit:** every call writes exactly one row, on every path, keyed on the account id with the phone
number masked. Sign-in by password or code writes `VanSalesCustomerSignIn` or
`VanSalesCustomerSignInFailed`. `otp/request` writes `VanSalesCustomerOtpRequest` and records whether a
code was **actually** sent — the response is identical either way, so the row is the only place that
is written down. A refresh token presented after it was rotated is recorded as a failed
`VanSalesCustomerSessionRefresh` with the error `Refresh token replay`: that is the theft signal. One
row per path is deliberate — a write on only the branches that found an account would make those
branches measurably slower, and give back through the clock the answer the uniform error withholds.

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/van-sales-customer/auth/login` | Exchange a phone number and its password for a session |
| POST | `/api/van-sales-customer/auth/otp/request` | Send a sign-in code to a phone number |
| POST | `/api/van-sales-customer/auth/otp/verify` | Exchange a code for a session |
| POST | `/api/van-sales-customer/auth/token/refresh` | Rotate the refresh token for a new session |
| POST | `/api/van-sales-customer/auth/logout` | End this device's session (requires a session) |

`login` is what the Kefalos Orders app uses. It takes `phoneNumber`, `password`, and the optional
`deviceId`/`deviceName` pair, and returns the same session body `otp/verify` returns. The password is
set by back-office staff when the shop is given access, stored as a BCrypt hash, and never returned
by any endpoint.

An unregistered number, an account with no password, and a wrong password are **one refusal**:
`VanSalesCustomerAuth.InvalidCredentials`, with the same wording and - because a verification runs
against a decoy hash when there is no account - the same time on the clock. Telling them apart would
name both the shops that trade with us and the accounts that cannot yet sign in.

The code endpoints remain for accounts that have no password and as the way back in when one is
forgotten. `otp/request` answers **200 with the same body for every well-formed number**, registered
or not, and the resend cooldown is a silent no-op rather than an error. Any observable difference
between a known and an unknown number would turn that endpoint into a way to read a supplier's
customer list one number at a time. `retryAfterSeconds` and `expiresInSeconds` come from
configuration, not from what happened.

Codes are delivered over **WhatsApp** through the OpenWA gateway - the channel these customers
already use - and are stored only as a keyed HMAC. A six-digit code has a million possibilities, so
what protects an account is the cap on attempts and the account lockout, not the code.

Failures of either kind spend **one** budget: the account's consecutive-failure counter, which locks
the account when it fills. Two counters would let an attacker use whichever credential still had
attempts left.

#### The customer's own surface

**Auth:** Bearer + the `VanSalesCustomerAccess` policy, which requires the `VanSalesCustomer` role and
a customer-code claim. That role is deliberately absent from `ApiAccessRoles`, so a customer token is
refused by every staff endpoint - including ones not yet written.

Every action resolves the customer **from the token**. Nothing in a body or a route identifies whose
order it is; an id a caller can supply is an id a caller can change.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/van-sales-customer/profile` | The shop, its route, calling days, next delivery and cut-off |
| GET | `/api/van-sales-customer/catalogue` | Priced items with a stock band. Honours `If-None-Match` |
| POST | `/api/van-sales-customer/devices` | Register this handset's push token |
| POST | `/api/van-sales-customer/orders` | Place an order |
| GET | `/api/van-sales-customer/orders` | Order history (`page` 1, `pageSize` 20) |
| GET | `/api/van-sales-customer/orders/{orderId}` | One of the caller's own orders |
| GET | `/api/van-sales-customer/orders/by-client-request/{clientRequestId}` | Did this key already produce an order? |
| POST | `/api/van-sales-customer/orders/{orderId}/cancel` | Withdraw an order before its cut-off |

`POST /orders` is **idempotent on `clientRequestId`** - a GUID the app mints when the draft is
created, not when it is sent. Sending the same key again returns the original order with `200` rather
than creating a second one or reporting a conflict: a handset that never saw the first reply is not
in error, and a `409` would make it retry forever. A replay carrying different lines still returns
the original; the key identifies the order, not the payload.

`by-client-request` is the reconciliation an offline app depends on. After a submit whose reply was
lost, `404` means no order exists and it is safe to send again.

The request carries **no prices**. The app shows a cached catalogue that may be days old; the server
prices against the current list and returns the priced order.

Stock is a **band** (`Unknown`, `InStock`, `Low`, `OutOfStock`), never a quantity - a depot figure
taken the afternoon before loading is not a promise, and what a supplier holds is not a customer's
business. An out-of-stock item is still accepted: orders are auto-accepted and the rep adjusts at
delivery, so refusing would throw away demand the depot may restock before the van loads.

#### Operator: accounts

**Base route:** `/api/van-sales-customer-accounts`
**Auth:** Bearer + `ApiAccess`, roles Admin and Cashier (giving a shop a sign-in is set-up, so not the manager's)

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/van-sales-customer-accounts` | List sign-ins (`routeCustomerId`, `includeInactive`) |
| POST | `/api/van-sales-customer-accounts` | Give a customer a sign-in, or re-point one at a new handset |
| POST | `/api/van-sales-customer-accounts/{accountId}/deactivate` | Withdraw a sign-in |

There is no self-registration: a customer who could sign themselves up could order as a shop they do
not own, and the rep visiting the shop is the only party able to confirm otherwise. Deactivating
**revokes the refresh tokens and push registrations in the same operation** - clearing the flag alone
would leave a lost handset signed in for the ninety days its token was issued for.

The POST carries the shop's `password`, which is **required for a sign-in that does not exist yet**
and optional for one that does: blank keeps the password already set, anything else replaces it. That
replacement is the reset path - a shop that has forgotten its password is re-onboarded by the rep
standing in it, which is the same check that justified creating the account. No endpoint reads a
password back, so an operator who loses one sets a new one.

#### Operator: the van's load list

**Base route:** `/api/van-sales-orders`
**Auth:** Bearer + `ApiAccess`, plus the permission below

| Method | Endpoint | Permission | Description |
|--------|----------|------------|-------------|
| GET | `/api/van-sales-orders/route-load` | `salesorders.view` or `vansales.customer_orders.fulfil` | What a van has been asked to carry |
| POST | `/api/van-sales-orders/{orderId}/delivery` | `salesorders.edit` or `vansales.customer_orders.fulfil` | Record what was actually delivered |
| POST | `/api/van-sales-orders/{orderId}/convert` | `salesorders.create` or `vansales.customer_orders.fulfil` | Turn a customer's order into a sales order |

`route-load` takes `assignedBusinessPartnerCode`, `routeCode`, `visitDate` and `status`, and returns
two views of the same orders: per-item totals for the depot to load to, and the orders themselves for
the door. It defaults to open orders only - a cancelled or delivered order on a load list is stock
loaded for nobody.

`delivery` **derives** the resulting status from the quantities rather than taking one: everything
delivered is `Fulfilled`, some is `PartiallyFulfilled`, none is `Expired`. A line left out of the
request is untouched, not zeroed, so a rep recording the one line they were short on does not thereby
declare the rest undelivered. Delivering more than was ordered is refused - extra goods handed over
at the door are a sale that belongs on an invoice, not inflated onto the order the customer can see.

`convert` is the single crossing into the SAP-bound pipeline, and always a person's decision. The
sales order it creates carries `SalesOrderSource.VanSalesCustomer` and lands as **Draft** for the
normal approval flow rather than auto-posting; credit is enforced here, where whoever is converting
can act on it.

---

### 50. Credit Note Approvals (SAP)

**Base route:** `/api/credit-note-approvals`  
**Auth:** Bearer + permissions as noted

A/R credit memos raised in the SAP B1 client and held by **SAP's own approval procedure**. SAP is the
source of truth: the list is read live from `ApprovalRequests` and the `Drafts` they hold, a decision is
a `PATCH ApprovalRequests(code)` recorded as the service approver (`SAP:ApprovalApproverUsername`, else
`SAP:Username`) with the caller named in the remarks, and the add is `DraftsService_SaveDraftToDocument`.
Nothing is mirrored into the local approval engine (§44), which governs documents this API posts.

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/credit-note-approvals` | `creditnotes.approve` or `creditnotes.add_approved` | The held requests: `status` open (default), pending, approved, rejected or all; `page` 1, `pageSize` 25, `beforeCode` for cursor paging. Optional `raisedFrom` / `raisedTo` (days, inclusive) and `originatorId` (SAP user key) narrow the rows, the count and the cursor in SAP |
| GET | `/api/credit-note-approvals/counts` | either | How many requests are pending, approved (not yet added) and rejected, in the caller's stage scope: `{ "pending": 12, "approved": 41, "rejected": 3 }`. Three SAP `$count` reads, one after another. Takes the list's `raisedFrom`, `raisedTo` and `originatorId`, so a tile counts what it opens |
| GET | `/api/credit-note-approvals/originators` | either | The SAP users who have raised a request in the caller's stage scope, in any status, for the list's `originatorId`: `[{ "id": 31, "userCode": "…", "name": "…" }]`. One `$apply=groupby` read; `name` is null when SAP could not name the user |
| GET | `/api/credit-note-approvals/{code}` | either | One request: draft header and lines, attachments, approver lines, current stage |
| GET | `/api/credit-note-approvals/{code}/attachments/{lineNum}/download` | either | The bytes of one attached file, streamed from SAP |
| POST | `/api/credit-note-approvals/{code}/decision` | `creditnotes.approve` | Approve or reject: `{ "decision": "Approved" or "NotApproved", "remarks": "…", "clientRequestId": "…" }` |
| POST | `/api/credit-note-approvals/{code}/add` | `creditnotes.add_approved` | Convert the approved draft into the credit note, append ` | Raised by <name> (<user code>)` (the request's originator) to its Remarks, then project and fiscalise it. Optional `{ "lineQuantities": [{ "lineNum": 0, "quantity": 80 }] }` changes those lines' quantities on the SAP draft first (up or down, above 0); the answer's `quantityChanges` lists what changed |

**Paging the queue.** There are two ways, and they are not equivalent. `page` offsets from the top,
which is fine for a single read. `beforeCode` — the previous answer's `nextCursor` — continues below
the last row that answer carried, and is the one to use when walking the queue: `ApprovalRequests` is
ordered `Code desc` and it is live, so every credit memo raised while somebody pages takes the highest
Code yet, lands above everything they have read, and pushes one row they have already seen onto their
next offset page while burying another they never see. A cursor names where to carry on instead of
counting in from a top that has moved. `nextCursor` is null when the page is the end of the queue;
`totalCount` is always of the whole status set, never of what is below the cursor, and `page` is
carried through for the range label only. The approvals screen pages this way and keeps one cursor per
page reached so Previous is a re-read of the same window rather than a fresh count.

Each row says what may happen next: `canDecide` when the request is pending and SAP's current stage
lists the service approver, `canAdd` when SAP shows the request approved and its draft is still open and
itself `dasApproved`, and `statusNote` in a sentence otherwise. SAP can approve a request and leave its
draft Pending, usually because another template's request holds the same draft; that row cannot be
added, and its `statusNote` names the other pending or rejected request and its stage, or says to raise
the draft again in SAP when no other request holds it. The decision answer follows the same rule: an
approval that leaves the draft Pending comes back `status: "Approved"` with `canAdd: false` and a
message that says so. A decision or an add that SAP refuses comes back as
`400 CreditNoteApproval.SapRejected` carrying SAP's own message, except an add refused because SAP's
Service Layer cannot reach its attachments folder (`[Message 131-102]`, a draft with an attachment):
that is `400 CreditNoteApproval.AddBlockedByAttachmentsFolder`, which says nothing was added and to add
it in the SAP Business One client instead. One that got no clear answer comes back
as `CreditNoteApproval.DecisionUncertain` / `AddUncertain`, and the request should be reloaded before
trying again.

A draft already credited some other way is one with a credit note for the same customer, Customer Ref.
No. and total, entered no earlier than the draft, and not cancelled. The `open`, `pending` and `approved`
lists leave such requests out, as SAP leaves out a draft once it is added. `totalCount`, the cursor and
`/counts` all allow for them. The index behind this is cached for ten minutes and cleared by any decision
or add made here. `status=all` still returns them, with `alreadyCredited` set: `docEntry`, `docNum`,
`enteredDate`, and on the detail only `enteredByUserCode` / `enteredByName`. Such a row has
`canApprove: false` and `canAdd: false`. It keeps `canDecide`, because a rejection is how it leaves the
queue, and `statusNote` says what to do. `canApprove` otherwise follows `canDecide`. Both POSTs check
again, fresh. An approval or an add of such a draft is `409 CreditNoteApproval.AlreadyCredited`, naming the
credit note. One SAP could not check is `CreditNoteApproval.AlreadyCreditedUnchecked`, and nothing was
recorded. A rejection is never checked. See `docs/sap-credit-note-approvals.md`.

Both POSTs own their idempotency: a decision repeated with the same `Idempotency-Key` (or
`clientRequestId`) replays the first answer, and a draft is added at most once whoever clicks.

The credit note is fiscalised right after the add — a document added through the Service Layer never
passes the fiscalisation platform's B1 print bridge — unless `CreditNoteApprovals:FiscaliseAfterAdd` is
off. A fiscal failure is an Exception Center incident; the add still stands.

**SAP prerequisite:** the service approver must be listed as an approver on every stage of every SAP
approval template covering A/R credit memos, or every decision is refused with
`CreditNoteApproval.ApproverNotOnStage`.

**Stage scope.** A role named in `CreditNoteApprovals:RoleStageScopes` sees, decides and adds only the
requests whose current SAP stage carries one of the names configured for it. The list and its `totalCount`
are filtered in SAP; the detail, the attachment download, the decision and the add answer
`403 CreditNoteApproval.OutsideStageScope` for any other request. A repeated add is checked against the
stage the first answer recorded (`stageCode` on the add result), because SAP deletes the request once it
is added. `WashBay` ships scoped to `Factory Washbay` and holds both `creditnotes.approve` and
`creditnotes.add_approved`; if its entry is missing it is refused the queue
(`CreditNoteApproval.StageScopeNotConfigured`) rather than shown all of it, and a configured name SAP does
not have is `CreditNoteApproval.StageScopeUnresolved`.

---

### 50a. Held Transfers (SAP)

**Base route:** `/api/sap-transfer-approvals`  
**Auth:** Bearer, `Admin,StockController,WashBay,DepotController,ShopStock` — decided by the account in the database, see below

Inventory transfers and transfer requests keyed in the SAP B1 client, held by **SAP's own approval
procedure** and approved there, that nobody has added yet. SAP is the source of truth: the list is read
live from `StockTransferDrafts` (open, `sasApproved`, `DocObjectCode '67'` for a transfer or
`'1250000001'` for a transfer request — the set serves every kind of draft) joined to the
`ApprovalRequests` (`ObjectType '67'` or `'1250000001'`) holding them, and the add is the bound action
`POST StockTransferDrafts({docEntry})/SaveDraftToDocument`. A draft still waiting for approval is listed
with `awaitingApproval=true` (`sasPending`), and a request waiting at one of the caller's SAP stages can be
approved or rejected here, as the app's SAP approver — the same decision the credit memo queue makes (§50).
Nothing is mirrored into the local approval engine (§44). See `docs/sap-transfer-approvals.md`.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/sap-transfer-approvals` | The approved drafts waiting to be added, newest first: `page` 1, `pageSize` 25, `beforeDocEntry` for cursor paging, `kind` (`transfer` or `request`; omitted reads both, each row's `kind` saying which), `warehouse` for drafts leaving or entering one warehouse; `from` and `to` (repeatable) for drafts leaving or entering any of several; `createdFrom`/`createdTo` (`yyyy-MM-dd`, SAP's `CreationDate`); `attachedOnly`; `draftNum` (the draft number or the draft entry); `awaitingApproval=true` for the drafts still waiting for SAP's approval instead of the approved ones. Every filter is applied in SAP, so `totalCount` is of the filtered queue; `transferCount` and `requestCount` are each kind's total for the same filters, null when that count could not be read |
| GET | `/api/sap-transfer-approvals/{draftEntry}` | One draft, either kind: lines with their batch picks (a transfer's only), the approval requests and approver lines, and the transfer requests a transfer draft was copied from. Each pending request carries `canDecide`, and `decideNote` saying why not when the caller holds the permission but the request waits at a stage that is not theirs |
| POST | `/api/sap-transfer-approvals/requests/{code}/decision` | **`transfers.approve_sap`** (Admin, WashBay, ShopStock by default). Approve or reject SAP approval request `{code}` on a transfer or transfer request draft. Body `{ "decision": "Approved" \| "NotApproved", "remarks": "…", "clientRequestId": "…" }` (or an `Idempotency-Key` header). Only a pending request at one of the caller's stages (`CreditNoteApprovals:RoleStageScopes` — the wash bay's is `Factory Washbay`; a role with none configured, ShopStock, is not narrowed by stage), on a draft in the caller's warehouses (see below), at a stage SAP lists the app's approver on. Answers `canAdd` from the draft read back afterwards, since a draft held by a second template stays Pending |
| POST | `/api/sap-transfer-approvals/{draftEntry}/add` | Add the approved draft as the document it describes: a transfer draft as the inventory transfer, then close any transfer request it was copied from; a request draft as an open transfer request, which moves no stock. Body `{ "clientRequestId": "…" }` or an `Idempotency-Key` header |

**Who may see, decide and add** (`SapTransferApprovalAccess`, 2026-11-23/24). Admin and StockController:
every draft. DepotController: sees and acts on a draft leaving the warehouses on its account — the header
and every line — and its list and `totalCount` are filtered in SAP on them (`scopedWarehouses`).
**WashBay and ShopStock: see every warehouse's drafts, and decide and add a draft leaving or entering
their warehouses**, header or line — for ShopStock the warehouses on its account, for WashBay `WASHBAY`
(a WashBay account holds no assignments). Their rows outside those warehouses carry `canAdd: false`
with a `statusNote`, and a pending request on one `canDecide: false` with a `decideNote`. The role is
read from the account by user id, never from the request's role claims, because the Web's integration
key carries Admin. The decision and the add answer `403 SapTransferApproval.OutsideWarehouseScope` for a
draft outside the caller's warehouses, as does the detail for a depot controller. A conversion (§50)
that reaches the add has already asked the conversion rule on its request, so it is not asked this one.

Each row carries `canAdd` and, when false, `statusNote`. The list sees only the draft's header; the
detail reads the draft by key — the only read SAP answers with each line's batch picks — and also
withholds `canAdd` when a batch- or serial-managed line's pick does not cover it.

**The add.** Refused before anything reaches SAP, in these words, when: the draft is not approved
(`SapTransferApproval.NotApproved`), an approval request on it is still pending
(`ApprovalNotSettled`), a batch-managed line's picks fall short of it or go over it (`SelectionMissing`,
naming the lines — also what SAP's own refusal for a missing pick maps to, said differently when every
pick was found complete and in stock first), a picked batch holds less in the source warehouse than the
draft takes from it (`BatchesShort`, naming the batch and what the warehouse holds, read live), the transfer request it was copied from was
already converted here (`409 AlreadyTransferredByApp`), or a till has sold units out of the source
warehouse that SAP has not invoiced yet (`TillSalesWouldBeTaken`, the conversion's check). A closed draft
answers `409 SapTransferApproval.AlreadyAdded`, naming the transfer when SAP's request does and any
copied-from request still open. Any other SAP refusal is `SapTransferApproval.SapRejected` with SAP's
message. A call that got no clear answer is settled by reading the draft back — SAP closes it when it
converts — and is `SapTransferApproval.AddUncertain` only while the draft still reads open.

One add per draft, whoever clicks: a repeat replays the first answer (checked again against the
caller's warehouses). The result names the transfer (`transferDocEntry`, `transferDocNum`; `resolved`
false when SAP did not say and it could not be recognised by its lines), the copied-from requests it
closed (`closedRequestDocNums`) and any it could not (`requestsLeftOpen`).

**A transfer request draft** (`kind: "Request"`) adds as an open transfer request and moves no stock, so
the batch, copied-from-request and till-sales checks do not apply; the who-may-add rule does, on the
warehouse the request asks stock from. The result carries `kind: "Request"` and the request it made
(`createdRequestDocEntry`, `createdRequestDocNum`, recognised like a transfer when SAP's answer does not
name it); `transferDocEntry` stays null. A closed request draft answers `409 AlreadyAdded` naming the
request. The request is then converted on the Transfers page like any other (§ Inventory transfers),
through the app's own approval.

---

### 51. Shops

**Base route:** `/api/Shops`  
**Auth:** Bearer, `[Authorize(Roles = "Admin")]` on the whole controller

The retail shop master. A shop holds the three values a till sells on — the business partner its
sales are invoiced to, the warehouse its stock leaves, and the cost centre its takings book against —
and every `TillOperator` account assigned to it inherits all three.

Administrator-only throughout, and not merely as tidiness: a shop's warehouse decides both what its
tills sell from and **which sales its operators may read**, so editing one changes who can see whose
money. See `/api/DesktopIntegration/sales` in [Desktop Integration](#30-desktop-integration) for the
read side.

| Method | Endpoint | Description |
|--------|----------|-------------|
| GET | `/api/Shops` | List shops; closed ones excluded unless asked for |
| GET | `/api/Shops/{id}` | One shop |
| POST | `/api/Shops` | Open a shop |
| PUT | `/api/Shops/{id}` | Change its name, business partner, warehouse or cost centre |
| PUT | `/api/Shops/{id}/active` | Close a shop, or reopen one |

##### GET `/api/Shops`

| Parameter | Default | Notes |
|-----------|---------|-------|
| `includeInactive` | `false` | Bring back closed shops too; they still own their sales history |

**Response:** `List<ShopDto>` — `id`, `code`, `name`, `businessPartnerCode`, `warehouseCode`,
`costCentreCode`, `isActive`, `assignedOperatorCount`, `createdAt`, `updatedAt`.

`assignedOperatorCount` counts **active** accounts only. A disabled account cannot sell, so it is not
something closing the shop would strand.

##### POST `/api/Shops`

**Body:** `CreateShopRequest`.

```json
{
  "code": "MACHIPISA",
  "name": "Machipisa",
  "businessPartnerCode": "C00123",
  "warehouseCode": "CORMACH2",
  "costCentreCode": "CC-MACH"
}
```

`costCentreCode` is optional — SAP defaults a missing one, so requiring it would stop an otherwise
correctly configured shop from trading over a reporting dimension. The other four are required.

**Response:** `ShopDto`. `409 Conflict` on a duplicate `code`, and `409` again if another shop
already uses that `warehouseCode` — including a **closed** one. Each shop needs its own warehouse
because the warehouse is what scopes an operator's view of the day's takings; two shops sharing one
would show each other's sales to both, and a closed shop still owns the history behind its warehouse.

##### PUT `/api/Shops/{id}`

**Body:** `UpdateShopRequest` — `name`, `businessPartnerCode`, `warehouseCode`, `costCentreCode`.

Carries no `code` and no `isActive`. The code is what sales history and reporting group on, so a shop
needing a different one is a new shop; `isActive` has its own endpoint because closing has a rule
attached that an edit form silently flipping a checkbox would walk past.

**Response:** `ShopDto`. `404` for an unknown id, `409` for a warehouse another shop holds.

##### PUT `/api/Shops/{id}/active`

| Parameter | Notes |
|-----------|-------|
| `isActive` | `false` closes the shop, `true` reopens it |

**Response:** `ShopDto`. `409 Conflict` when closing a shop that still has active till operators
assigned, naming how many — their accounts would keep authenticating and then fail at the first sale
with a refusal naming the shop, which reads to an operator as a broken till rather than a closed one.
Reopening runs no such check: it strands nobody. Setting the state it already has is a no-op rather
than an error, so a double-click is not something an administrator has to read and dismiss.

There is no delete. A shop owns its sales history, and its warehouse stays reserved after it closes so
that history cannot be handed to a new shop.

### 52. Market Breakages

**Base route:** `/api/market-breakages`  
**Auth:** Bearer + `vansales.breakages.confirm` throughout

Broken or damaged stock a van rep collected back from shops. The rep swaps the shop's broken units
for good ones off the van and carries the broken ones home, so the van is physically short while SAP
still counts the stock as sellable. The rep reports it from the handset
(`POST /api/vansales/breakages`, which moves nothing); the office counts what comes off the van and
**confirms** it, which posts a SAP stock transfer of the counted quantities from the van's warehouse
into the returns warehouse (`MarketBreakages:ReturnsWarehouseCode`, default `RETURNS`). Or it
**rejects** the report, with a reason, and nothing moves.

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/market-breakages` | `vansales.breakages.confirm` | Reports newest first, except `status` open (pending, failed or stranded), which puts failed then stranded transfers first and the oldest report first within each; other `status` values `Pending`, `Transferring`, `Transferred`, `TransferFailed`, `Rejected` or empty for all; `search` matches the report number (`12` or `#12`), the rep, van, shop, or an item's code or description; each row carries `firstItemName` and its lines' `reasons`; `page` 1, `pageSize` 25. `statusCounts` holds every status, filters aside |
| GET | `/api/market-breakages/export` | `vansales.breakages.confirm` | Every report the list holds for `status` and `search` (same meanings as the list), every page, newest first, with lines — plus `totals`, `byVan` and `byProduct`. At most 2,000 reports; `truncated` says there were more. The Web builds its Excel workbook from this |
| GET | `/api/market-breakages/export/pdf` | `vansales.breakages.confirm` | The same reports as `export`, as a landscape A4 PDF (`application/pdf`): figures, by van, by product, then each report with its lines |
| GET | `/api/market-breakages/{id}` | `vansales.breakages.confirm` | One report: lines with the reported and confirmed quantity, who decided, the transfer's `sapDocNum`, `lastError` |
| GET | `/api/market-breakages/{id}/stock` | `vansales.breakages.confirm` | What the report's van holds of each item on it — plus any repeated `item` query codes (`?item=YOG102&item=YOG110`, at most 100) for products the office is about to add — live from SAP: per `itemCode`, `inStock`, `heldByTills` (sold at a till, not yet in SAP) and `available` = `inStock` − `heldByTills`, never below zero — the figure a confirm is held to. `stockWasRead` false means SAP did not answer and the figures are null, not zero. `MarketBreakage.SapDisabled` when SAP integration is off |
| POST | `/api/market-breakages/{id}/confirm` | `vansales.breakages.confirm` | `{ "lines": [{ "lineId": 1, "confirmedQuantity": 2 }], "addedLines": [{ "itemCode": "YOG102", "itemDescription": "…", "reason": "Damaged", "confirmedQuantity": 2 }], "remarks": "…" }` — every line, exactly once; zero drops a line; all zeros (added lines included) is refused (reject instead). `addedLines` is optional: products the rep did not report, each counted above zero, none already on the report (`MarketBreakage.LinesMismatch`), at most 100 lines in all. Posts the transfer |
| POST | `/api/market-breakages/{id}/reject` | `vansales.breakages.confirm` | `{ "remarks": "…" }` — required. Nothing is transferred |

**The report's van, not the rep's current one.** The van warehouse is snapshotted when the report
arrives, so moving a rep to another van before the office confirms does not take the stock off the
wrong van. A rep with no van assigned is refused at the handset (`MarketBreakage.NoVanWarehouse`).

**Reported and confirmed are kept apart.** `reportedQuantity` is what the rep sent and never changes;
`confirmedQuantity` is the office's count and the only figure the transfer uses.

**The office can add what the rep left off.** A product counted off the van that is not on the report
goes in the confirm's `addedLines`. It is saved as a line of the report with `reportedQuantity` 0 and
`addedByName` set to whoever confirmed, together with the counts and before SAP is called, so it moves
in the same transfer — and if SAP refuses the transfer it stays on the report as an ordinary line for
the retry. Only an office-added line may have a reported quantity of zero.

**One transfer per report.** The confirm holds a post lock keyed on the report alone (scope
`market-breakage-transfer`), so two people confirming at once get one transfer and a
`409 MarketBreakage.PostInProgress`; a confirm after the transfer replays it. The report is claimed as
`Transferring` in one conditional update before SAP is called, which is also what stops a reject landing
mid-transfer. From the claim on the request's token is dropped, so a closed tab cannot strand it.

**Failures are retried by confirming again.** A SAP refusal, short stock on the van
(`MarketBreakage.InsufficientStock`), or stock SAP could not read leaves the report `TransferFailed` with
`lastError`, and the office may correct the count on the retry. A SAP timeout is recorded the same way
but says the transfer may exist — check SAP before confirming again. A report read back as
`Transferring` was stranded mid-post; confirming finishes it once the lock has expired.


---

### 53. Stock Write-offs

**Base route:** `/api/stock-write-offs`  
**Auth:** Bearer + `stock.writeoffs.view` to read, `stock.writeoffs.post` to write anything off, or to
post or reject a till's report. Shop tills report wastage on
[`/api/DesktopIntegration/write-offs`](#30-desktop-integration) with `stock.writeoffs.request`.

Counted stock issued out of a warehouse as a SAP **goods issue** (`InventoryGenExits`) — the one
document that takes stock off SAP's books with no business partner on the other side of it. Every
other path here either sells stock, buys it, or moves it between warehouses, so a warehouse that only
ever receives (the returns warehouse market breakages transfer into) had no way to be drained.

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/stock-write-offs` | `stock.writeoffs.view` | Write-offs newest first: `status` `Requested`, `Pending`, `Posting`, `Posted`, `PostFailed`, `Rejected`, `Cancelled` or empty for all; `warehouseCode`; `page` 1, `pageSize` 25 (max 200). `statusCounts` holds every status, `0` included, filters aside. Each item also carries `source` and `docDate` |
| GET | `/api/stock-write-offs/reasons` | `stock.writeoffs.view` | The reasons a write-off may carry, and `recordedInSap` — see **Where the reason comes from** below |
| GET | `/api/stock-write-offs/{id}` | `stock.writeoffs.view` | One write-off: its lines with batch or serial, who raised it, the goods issue's `sapDocNum`, `lastError`, and `docDate`, `source` (`Web` or `Till`), `decidedByName`, `decidedAtUtc`, `decisionRemarks` |
| POST | `/api/stock-write-offs` | `stock.writeoffs.post` | `{ "warehouseCode": "RETURNS", "reason": "Breakage", "remarks": "…", "docDate": "2026-09-20", "clientRequestId": "…", "lines": [{ "itemCode": "…", "quantity": 4, "batchNumber": "B-0099" }] }`. `201` with the posted write-off, or `200` when a resend replays one already posted |
| POST | `/api/stock-write-offs/{id}/post` | `stock.writeoffs.post` | Post a recorded write-off to SAP on its stored `docDate` — a till's `Requested` report, a `PostFailed` one, or one stranded in `Posting`. Body `{ "remarks": "…" }` or none. `200` with `{ message, alreadyPosted: false, writeOff }`, recording who decided |
| POST | `/api/stock-write-offs/{id}/reject` | `stock.writeoffs.post` | Turn a `Requested` or `PostFailed` write-off down; nothing is written off. Body `{ "remarks": "…" }`, **required**, at most 500. `200` with `{ message, alreadyPosted: false, writeOff }` |

**A line is one thing counted.** An item, and the batch it came out of where SAP manages the item that
way. Five of one batch and three of another are two lines, because that is how they were counted and
how SAP records them. A serial-managed line names one serial number and is one unit.

**A batch-managed line must name its batch.** SAP refuses the *whole document* when one does not, so
nineteen good lines are lost with the twentieth. The API refuses such a line before anything is sent.

**SAP decides what the write-off is worth.** No `AccountCode` and no price are sent, so SAP's own item
and warehouse G/L determination charges the issue and values it at the item's cost — exactly as it
would for a goods issue keyed into B1 by hand. There is no `CardCode`: it is not a business-partner
document.

**Where the reason comes from.** A user field belongs to a table in Business One, so whether a reason
can be recorded in SAP at all depends on whether this company database defines one on the goods-issue
line table (`IGE1`). Where it does, `GET /reasons` returns SAP's own valid values and `recordedInSap`
is true — SAP rejects any value its field does not carry, so the picker and the payload must come from
the same place. Where it does not, the configured list (`StockWriteOffs:Reasons`) is offered,
`recordedInSap` is false, and the reason is kept on the local record and in the document's `Comments`.

**One goods issue per write-off.** `clientRequestId` (or the `Idempotency-Key` header) identifies the
count: resending it returns the write-off already raised rather than issuing the stock twice, and is
how a failed post is retried. On top of that the post holds a lock keyed on the record alone (scope
`stock-write-off-post`), so two people posting at once get one goods issue and a
`409 StockWriteOff.PostInProgress`. The record is claimed as `Posting` in one conditional update before
SAP is called, and from the claim on the request's token is dropped, so a closed tab cannot strand it.
A `clientRequestId` another account already used is a `409 StockWriteOff.DuplicateRequest`.

**Stock SAP could not be read is not written off.** Short stock is a
`StockWriteOff.InsufficientStock`; a warehouse SAP would not answer for is a `StockWriteOff.PostFailed`
that says so. Unread is not the same as zero, and the difference decides whether stock is destroyed, so
the check fails closed either way. A SAP timeout leaves `PostFailed` saying the goods issue may exist —
check SAP before posting again.

**The local ledger is not moved.** A write-off out of a warehouse the daily stock ledger monitors
leaves that ledger overstating it until `StockLedgerDivergenceJob` corrects it, within the hour. The
returns warehouse is in neither `DailyStock:MonitoredWarehouses` nor `ReconcileWarehouses`, so a
write-off out of it needs nothing local at all.

**There is no reversal here.** A posted goods issue is cancelled in B1, or offset with a goods receipt.

#### Reported at the till

A shop till reports wastage and damage it saw at the counter; the office decides. The till's report
is saved as `Requested` with `source: "Till"` and **nothing reaches SAP** — SAP need not even be
answering. The office then posts it by id, which raises the goods issue on the day the till gave
(`docDate`) and runs the same stock check, lock and claim as the Web's own count, or rejects it with a
reason the till is shown. Either way the decision is recorded (`decidedByName`, `decidedAtUtc`,
`decisionRemarks`).

| Status | Meaning |
|--------|---------|
| `Requested` | Reported at a till, waiting for the office. May be posted or rejected |
| `Pending` | The Web's count, recorded and about to post (the Web's create only) |
| `Posting` | Claimed for SAP; a post is running or was cut off. May be posted again by id once the lock frees |
| `Posted` | The goods issue exists: `sapDocEntry`, `sapDocNum` |
| `PostFailed` | SAP refused it, or the stock check failed or could not be read. `lastError` says why. May be posted again or rejected |
| `Rejected` | Turned down by the office. Nothing was written off |
| `Cancelled` | Reserved; nothing sets it today |

**Who may call.** `TillOperator` and `Cashier`, holding `stock.writeoffs.request` (in both roles'
defaults; effective permissions are role defaults plus the account's own, so existing accounts have
it). Neither role holds `stock.writeoffs.view` or `.post`, so neither reaches `/api/stock-write-offs`.
The account must be active and assigned to an active shop with a warehouse, or every call is a `403`
naming what is missing (`StockWriteOff.TillAccountInactive`, `StockWriteOff.NoShop`,
`StockWriteOff.ShopInactive`, `StockWriteOff.ShopHasNoWarehouse`). A role or permission the account
lacks is a bare `403` with no body.

**`POST /api/DesktopIntegration/write-offs`**

```json
{
  "clientRequestId": "GRC-TILL1-20261211-0007",
  "reason": "Breakage",
  "remarks": "Crate dropped off the trolley",
  "docDate": "2026-12-10",
  "warehouseCode": "GRC-FAC",
  "lines": [
    { "itemCode": "ICS024", "itemDescription": "Ice cream 2L", "quantity": 3, "uoMCode": "EA", "batchNumber": "B-0099", "serialNumber": null }
  ]
}
```

- `clientRequestId` — required, at most 100. The till's own id for the report; a resend with the same
  id from the same account is answered `200` with the report already recorded and
  `alreadyRequested: true`, and nothing more is recorded. The `Idempotency-Key` header is used when the
  body leaves it out. The same id from another account is a `409 StockWriteOff.DuplicateRequest`.
- `reason` — required, at most 100; one of `GET …/write-offs/reasons` (SAP's list where it keeps one,
  else `StockWriteOffs:Reasons`; when neither has any, any reason is taken). `remarks` at most 500.
- `docDate` — required, `yyyy-MM-dd`: the day the stock spoiled or was damaged, and the date the goods
  issue is posted on. Not in the future and at most 31 days back, counted in CAT.
- `warehouseCode` — optional. The report is always for the shop's warehouse; naming another is a
  `403 StockWriteOff.WarehouseOutsideShop`, not a silent rewrite.
- `lines` — 1 to 100. `itemCode` required (≤ 50), `quantity` > 0, `itemDescription` ≤ 200, `uoMCode`
  ≤ 20 (settled from the item cache as on the Web), `batchNumber` and `serialNumber` ≤ 50; a line naming
  a serial number has quantity 1. A batch-managed item's batch is checked by the stock check when the
  office posts.

`201 Created` (no `Location` header), or `200 OK` on a resend:

```json
{
  "message": "Write-off request #812 sent. The office will post it to SAP or reject it.",
  "alreadyRequested": false,
  "writeOff": {
    "id": 812,
    "clientRequestId": "GRC-TILL1-20261211-0007",
    "status": "Requested",
    "raisedByUserId": "8f0c…",
    "raisedByName": "Tendai Moyo",
    "warehouseCode": "GRC-FAC",
    "reason": "Breakage",
    "remarks": "Crate dropped off the trolley",
    "createdAtUtc": "2026-12-11T07:42:10.512Z",
    "sapDocEntry": null,
    "sapDocNum": null,
    "postedAtUtc": null,
    "lastAttemptedAtUtc": null,
    "lastError": null,
    "docDate": "2026-12-10",
    "source": "Till",
    "decidedByName": null,
    "decidedAtUtc": null,
    "decisionRemarks": null,
    "lines": [
      { "id": 1903, "lineNum": 1, "itemCode": "ICS024", "itemDescription": "Ice cream 2L", "quantity": 3, "uoMCode": "EA", "batchNumber": "B-0099", "serialNumber": null }
    ]
  }
}
```

**`GET /api/DesktopIntegration/write-offs?days=30`** answers `{ "items": [ …writeOff as above… ] }`:
the reports raised at a till (`source: "Till"`) for the caller's shop warehouse in the last `days`
days, by any till of that shop, newest first, each with its lines and the office's decision.
`days` outside 1–90 is a `400`.

**Errors.** Every refusal is `application/problem+json`. A request that fails its shape checks is a
`400` titled "One or more validation errors occurred." with `errors` keyed by field —
`"Request.ClientRequestId"`, `"Request.DocDate"`, `"Request.Lines"`, `"Request.Lines[0].Quantity"`,
`"Days"` — each an array of sentences, and `errorCodes` alongside. A reason or unit the API refuses is
a `400` with `errors` keyed by code (`"StockWriteOff.UnknownReason"`, `"StockWriteOff.LinesInvalid"`)
plus `code` and `errorDetails`. Every other refusal (`403`, `404`, `409`) carries the sentence to show
in both `title` and `detail`, with `code` and `errorDetails`:

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.4",
  "title": "This till reports write-offs for its shop's warehouse GRC-FAC only, not CORMACH2.",
  "status": 403,
  "detail": "This till reports write-offs for its shop's warehouse GRC-FAC only, not CORMACH2.",
  "instance": "/api/DesktopIntegration/write-offs",
  "code": "StockWriteOff.WarehouseOutsideShop",
  "errorDetails": [{ "code": "StockWriteOff.WarehouseOutsideShop", "description": "…", "type": "Forbidden" }],
  "traceId": "00-…"
}
```

**The office's decision.** `POST /{id}/post` and `POST /{id}/reject` each change the record in one
conditional update, so of two people deciding the same report the second gets a `409`:
`StockWriteOff.NotActionable` ("This write-off is Posted and can no longer be posted.") for a post,
`StockWriteOff.NotRejectable` for a reject, and `StockWriteOff.PostInProgress` while somebody else's
post is running. A post that fails leaves the report `PostFailed` with `lastError`, to be posted again
or rejected. An unknown id is `404 StockWriteOff.NotFound`. The goods issue's `Comments` say it was
reported at the till and who posted it.


---

### 54. Count Variance

**Base route:** `/api/count-variance`  
**Auth:** Bearer + `stock.view`

What an SAP **Inventory Counting** document (`InventoryCountings`) came up short or over, valued at
**selling price excluding VAT** rather than at cost. Read-only: closing a count is B1's Inventory
Posting.

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/count-variance/documents` | `stock.view` | Counts newest first, headers only (50): `status` `open` (default), `closed` or `all`; `search` matches a document number or text in the count's remarks. Each carries `documentEntry`, `documentNumber`, `countDate`, `countTime`, `status`, `remarks`, `counterName` |
| GET | `/api/count-variance/vans` | `stock.view` | Every van's latest count dated `fromDate`–`toDate` (inclusive, at most 92 days), valued the same way: `vans` (each with its `document`, `totals` and `supersededDocumentNumbers`), `vansNotCounted`, `items` rolled up across vans, fleet `totals`, and `truncated` when the range held more than 150 counts |
| GET | `/api/count-variance/{documentEntry}` | `stock.view` | One count's lines — `rowNumber` as B1 shows it, `inWarehouseQuantity`, `countedQuantity` (null until counted), `variance`, `sellingPrice`, `varianceValue`, `status` `Short`/`Over`/`Matched`/`NotCounted` — with `totals`, the `warehouses` it covers and the price list it was valued at |

**The variance is SAP's own.** Counted minus in-warehouse on the count date, taken as SAP reports it
and not recomputed, so the report and the B1 screen cannot disagree about a quantity. A line nobody
has counted carries a variance of zero in SAP; it is reported as `NotCounted`, not as a match.

**The price is the van sales price list's.** The list `VanSales.CustomerOrderPriceList` names in
`SystemConfigs` (the van customers' ordering list, seeded as 1), read from the synced price catalogue, which holds prices before VAT. A missing or zero price
means the list does not sell the item, not that it is free: the line stays in the report with a null
`sellingPrice` and is left out of the money totals, counted in `totals.unvaluedVarianceLines`.

**All vans at once.** A van is a warehouse assigned to a rep a depot supplies — the Van Stock report's
rule, not a code prefix. Each van is valued on its **latest** count in the range (a recount replaces the
earlier one, which is listed as superseded, so no van's stock is counted twice), and on its own lines only:
a document spanning two warehouses is split between them, and lines in a warehouse that is not a van are
ignored. A count's header does not name its warehouse, so every count in the range is read in full, three
at a time.


---

### 55. Factory Transfers

**Base route:** `/api/factory-transfers`  
**Auth:** Bearer + a `factory.transfers.*` permission on every route, narrowed again to the warehouses on the account

Production releasing stock to dispatch, and dispatch returning it, through the holding warehouse `FSRW`
(Factory Stock Released). Each transfer is two SAP stock transfers. **Sending** posts the "out" leg at
once, from the sender's warehouse into `FSRW`, stamped `U_OrderNumber` = `FT-000123-OUT` and `U_ToWhs` =
the destination. The receiving side then **accepts** (with the count of every line), **part-accepts**
or **rejects** it, or the sender **recalls** it, and that posts the "in" leg out of `FSRW`
(`FT-000123-IN`): what was accepted to the destination and the rest back to the sender's warehouse, in
one document, moving exactly the batches the out leg put in.

| Department | Production | Dispatch |
|------------|-----------|----------|
| Yoghurt | `PROYG`, `PROYG 2` | `DISPYOG` |
| Market Milk | `PROMM` | `DISPMILK` |
| Ice Cream | `PROIC` | `DISPICE` |
| Cheese | `PROCH`, `PROPC`, `PROCS` | `DISPCH` |

| Method | Endpoint | Permission | Description |
|--------|----------|-----------|-------------|
| GET | `/api/factory-transfers` | `factory.transfers.view` | Transfers whose source or destination is one of the caller's warehouses (every one for `accept_any`), newest first. `view` is `awaiting` (in transit and the caller's to decide), `open`, `all`, or a status; `search` matches `FT-000123`, the sender, a warehouse or an item code; `page` 1, `pageSize` 25. `awaitingMeCount` counts the caller's queue across every page. Each row carries `canDecide`, `canRecall`, `canRetry`, `canCancel` |
| GET | `/api/factory-transfers/options` | `factory.transfers.view` | The caller's `routes`: each of their warehouses that can send, with its department (or depot), direction and allowed destinations; `depotDelivery` (the caller's dispatch warehouses and the depots) for `factory.transfers.deliver`; plus `canSend`, `canAccept`, `canAcceptAny` |
| GET | `/api/factory-transfers/depot-orders` | `factory.transfers.deliver` | `depot` (KEFGRC, CORMACH, KEFBYC): that depot's open SAP transfer requests, newest first, with lines. A truck loaded for one closes it |
| GET | `/api/factory-transfers/{id}` | `factory.transfers.view` | One transfer: lines with sent and accepted quantity and the batches SAP moved, both SAP documents, the decision and `lastError`. `404` for a transfer outside the caller's warehouses |
| POST | `/api/factory-transfers` | `factory.transfers.send` or `factory.transfers.deliver` | `{ "clientRequestId", "sourceWarehouseCode", "destinationWarehouseCode", "reason", "lines": [{ "itemCode", "quantity", "fromWarehouseCode" }], "vehiclePlate", "driverName", "sourceRequestDocEntry" }`. The source must be on the account; the destination must be the same department's other side (left empty only where there is one). A depot centre as the destination makes it a depot delivery (below). Posts the out leg. A repeat `clientRequestId` returns the transfer it made |
| POST | `/api/factory-transfers/{id}/decision` | `factory.transfers.accept` or `factory.transfers.accept_any` | `{ "decision": "Accept", "lines": [{ "lineId", "acceptedQuantity" }], "reason" }` — every line, none above what was sent; `reason` required when short. `{ "decision": "Reject", "reason" }` sends everything back. The caller must hold the destination (or `accept_any`) and must not be the sender |
| POST | `/api/factory-transfers/{id}/recall` | `factory.transfers.send` | `{ "reason" }` — the sender only, while in transit. Everything goes back |
| POST | `/api/factory-transfers/{id}/retry` | `factory.transfers.view` | Re-posts the failed or stranded leg. Looks it up in SAP by its order number first, so a post whose reply was lost is adopted, not repeated |
| POST | `/api/factory-transfers/{id}/cancel` | `factory.transfers.send` | The sender abandons a send that failed. SAP is checked first: one that reached SAP after all is finished into transit instead |

**Depot deliveries and returns** go through `DEPOTRAN` instead of `FSRW`. Distribution
(`factory.transfers.deliver`, role `DistributionOfficer`) loads one truck per delivery to KEFGRC, CORMACH
or KEFBYC. Each line names the dispatch warehouse it is loaded from (`fromWarehouseCode`, one of DISPYOG,
DISPMILK, DISPICE, DISPCH on the account), and `vehiclePlate` and `driverName` are required. The plate
goes into SAP's `VehiclePlate` on both legs. Only somebody holding the depot (a `DepotController`)
accepts the delivery; `accept_any` does not reach a depot. Short or rejected lines go back to the
dispatch warehouse each came from. `sourceRequestDocEntry` names the depot's open order the truck
fulfils; once the truck is loaded it is closed in SAP and its approval marked generated. A depot sends
stock back from its centre or shop (KEFGRS, CORMACH2, KEFBYS) to one dispatch warehouse, and whoever
holds that warehouse accepts. That is for sound stock only: breakages and expired stock keep their existing
path, a depot transfer straight into RETURNS under Inventory Transfers, and this route never offers RETURNS. Whoever may accept a transfer is notified once it is in transit,
addressed to them by username.

**The washbay** (role `WashBay`, which holds `WASHBAY` here without an assignment) has two one-step moves,
crates (`CRA…`) and buckets (`BUC…`) only (`FactoryTransfer.NotPackaging` otherwise). Each is a single SAP
transfer straight to its destination, settled as it posts, with nobody to accept it:
- **Issue:** `WASHBAY` to a production or dispatch warehouse, or to `WAREH` for buckets.
  `sourceRequestDocEntry` may name production's open request from WASHBAY, which is then closed.
- **Receipt:** into `WASHBAY` from production, dispatch, `RETURNS` or Cheeseman (`CMH`, `CMB`, `CMTRANS`,
  `CMFC`), at the washbay's own count.

Only the washbay posts into WASHBAY here. Depot crates keep their direct transfer
(`FactoryTransfer.WashbaySourceNotAllowed`).

**Nobody accepts their own transfer**, the dispatch manager included (`FactoryTransfer.CannotDecideOwnTransfer`).
`factory.transfers.accept_any` is granted on the account, never by a role's defaults.

**Remarks.** Both legs carry `Comments` of at most 254 characters: the number, department, direction and
warehouses, `Sent by <name> <CAT time>`, then on the in leg `Accepted|Part-accepted|Rejected|Recalled by
<name> <CAT time>`, then `Reason:` and `Note:` in what space is left.

**One post at a time.** Each leg holds a post lock keyed on the transfer and leg (scope
`factory-transfer-post`); a second post while one runs is `409 FactoryTransfer.PostInProgress`. A decision is
claimed with its line quantities in one transaction before SAP is called, and from the claim on the request's
token is dropped. Failures leave `SendFailed` or `SettleFailed` with `lastError`; retry from there.

## DTOs Reference

### Batch Allocation

Used when creating invoices with batch-managed items.

**Batch Allocation Request:**

```json
{
  "lines": [
    {
      "lineNumber": 0,
      "itemCode": "PRD001",
      "warehouseCode": "WH01",
      "quantity": 10,
      "uoMCode": "Each",
      "batchAllocations": [
        { "batchNumber": "B2026-001", "quantity": 6 },
        { "batchNumber": "B2026-002", "quantity": 4 }
      ]
    }
  ],
  "autoAllocate": true,
  "strategy": "FEFO"
}
```

**Allocation Strategies:**
- `FEFO` — First Expiry, First Out (default for perishable goods)
- `FIFO` — First In, First Out (by admission date)
- `Manual` — Client specifies exact batch allocations

**Batch Allocation Result:**

```json
{
  "isValid": true,
  "validationErrors": [],
  "warnings": [],
  "allocatedLines": [
    {
      "lineNumber": 0,
      "itemCode": "PRD001",
      "warehouseCode": "WH01",
      "totalQuantityAllocated": 10,
      "batches": [
        {
          "batchNumber": "B2026-001",
          "quantityAllocated": 6,
          "availableBeforeAllocation": 80,
          "remainingAfterAllocation": 74,
          "expiryDate": "2027-01-15",
          "allocationOrder": 1
        },
        {
          "batchNumber": "B2026-002",
          "quantityAllocated": 4,
          "availableBeforeAllocation": 50,
          "remainingAfterAllocation": 46,
          "expiryDate": "2027-06-01",
          "allocationOrder": 2
        }
      ]
    }
  ],
  "totalLinesValidated": 1,
  "linesPassedValidation": 1,
  "batchesAutoAllocated": 2,
  "strategyUsed": "FEFO"
}
```

### Stock Validation Error

Returned when stock is insufficient for an operation:

```json
{
  "lineNumber": 0,
  "itemCode": "PRD001",
  "itemName": "Widget A",
  "warehouseCode": "WH01",
  "requestedQuantity": 100,
  "availableQuantity": 45,
  "shortage": 55,
  "batchNumber": null,
  "message": "Insufficient stock: requested 100, available 45"
}
```

### Webhook Event Type Info

```json
{
  "eventType": "invoice.cancelled",
  "category": "Invoice",
  "description": "An invoice was cancelled and reversed by a credit note."
}
```

### SAP Connection Status

```json
{
  "isConnected": true,
  "status": "Connected",
  "lastConnectedAt": "2026-04-01T10:00:00Z",
  "lastErrorAt": null,
  "lastError": null,
  "consecutiveFailures": 0,
  "responseTimeMs": 120,
  "sapVersion": "10.0",
  "companyDb": "SBO_Production"
}
```

---

## Error Codes

| HTTP Status | Meaning |
|-------------|---------|
| 200 | Success |
| 201 | Created |
| 400 | Bad Request / Validation Error |
| 401 | Unauthorized (missing or invalid token) |
| 403 | Forbidden (insufficient permissions) |
| 404 | Resource Not Found |
| 409 | Conflict (duplicate idempotency key or concurrency issue) |
| 429 | Too Many Requests (rate limited) |
| 500 | Internal Server Error |
| 502 | SAP Service Layer Unavailable |
| 503 | Service Unavailable |

---

## Currencies

The system operates with dual currencies:

| Code | Name |
|------|------|
| `USD` | United States Dollar |
| `ZIG` | Zimbabwe Gold |

Exchange rates are managed via the `/api/ExchangeRate` endpoints and are used for currency conversion across all financial documents.
