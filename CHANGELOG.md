# Changelog

Changes that callers outside this repository have to act on: endpoints removed or renamed, request
or response shapes changed, and behaviour changes that would surprise somebody who had read the old
documentation.

There is no version number and no release tag — deploys run continuously from `main` — so entries
are dated by the day they merged, newest first. `Unreleased` is what is merged to `main` but not yet
deployed to production.

Ordinary features and fixes are not listed here; the git history is the record for those. Something
belongs in this file when a client that worked yesterday needs changing, or when an operator would
otherwise be surprised.

---

## Unreleased

### Changed

- **The API's general rate limit is counted per signed-in user, also when an API key comes with the token.**
  It used to be counted per key, so everybody on the Web shared one allowance of 100 requests a minute, and
  one busy page had other people's requests answered 429. A key with no user token still has one allowance of
  its own. The limits themselves are unchanged.

- **A credit note approval counts what ZIMRA shows credited against a REVMax invoice.** The approval page and
  Add used to count the credit notes the fiscal console and SAP hold, so invoice 661791 showed USD 370.66 left
  while ZIMRA had all USD 1,120.35 of it credited. When ZIMRA shows more, the page says "ZIMRA already shows
  USD … credited against it" and Add refuses a draft for more than that leaves. Opening such an approval, and
  adding one, can take a few seconds longer while the console reads ZIMRA's page. When it cannot be read, the
  page says so and counts what is known. **This needs the fiscal console release that reads ZIMRA's credited
  total**; until then the figures are as before. In the approval's `invoiceRoom`, `credits` may hold
  `other credits at ZIMRA`, which is not a document number, and `platformNote` may be set beside a
  `platformOrigin`.

- **An invoice raised in ZiG can be cancelled, and credited up to its full ZiG value.**
  `POST /api/Invoice/{docEntry}/cancel` and `POST /api/CreditNote/from-invoice/{invoiceId}` compared the credit,
  in ZiG, with SAP's US dollar total, and refused anything past about a thirtieth of the invoice. A credit is
  still refused when SAP gives no ZiG total for the invoice, or holds a credited line's price in dollars. The
  `InvoiceCancelled` push to the tills and the `invoice.cancelled` webhook now give `docTotal` in the `currency`
  beside it: ZiG 2,772.00 where they said ZiG 92.40, or USD when SAP gave no ZiG total. Dollar invoices are as
  before.

- **The daily incoming payment is now one SAP document for each method of payment.** A partner whose day was
  paid in cash, Ecocash and by swipe gets three payments, not one carrying them all. A sale paid two ways is on
  two of them. The accounts are unchanged: cash to the partner's cash account, everything else to its
  electronic account. A payment's SAP `Remarks` and `JournalRemarks` now start `DAYPAY-yyyyMMdd-CARDCODE-METHOD`;
  its `CounterReference` is still `DAYPAY-yyyyMMdd-CARDCODE`, the same on all of the day's. The cash holders
  still get one email. Payments already claimed when this deploys post as they were, on one document.
  `GET /api/daily-incoming-payments` gains `method`, **and returns several rows for a partner and day where it
  returned one**. A desktop sale's `paymentStatus` may be `PartlyPosted`, and it gains `paymentSapDocNums`.
  Migration `AddDailyPaymentMethod`, applied at startup.

### Added

- **A transfer can be changed while it waits for approval, and a transfer request's due date and comments can
  be changed.** `PUT /api/InventoryTransfer/pending/{id}/lines` now accepts an `AwaitingApproval` transfer.
  Asking for less keeps the approvals already given; asking for more clears them and asks the approvers again,
  and is for the person who raised it or an administrator. Held transfers gain `linesVersion`,
  `canCurrentUserEditLines`, `canCurrentUserAskForMore` and `canCurrentUserWithdraw`; held changes to a request
  gain `canCurrentUserWithdraw`. **A client that approves transfers should send
  `linesVersion` back with its decision**, or it may approve lines that changed after they were shown; without
  it decisions work as before.
  `PATCH /api/InventoryTransfer/request/{docEntry}` takes `dueDate` and `comments`; requests gain `commentText`
  and held changes `proposedDueDate` and `proposedComments`. Migration
  `AddTransferRequestEditDueDateAndComments`, applied at startup.

- **From 1 January 2027 every new password needs an uppercase letter, a lowercase letter, a number and a
  symbol, and staff without one must choose a new password on the Web.** Until now only self-service change
  and the emailed reset link asked for the mix. From midnight in Harare so do creating an account, an
  administrator's reset, the van app's change-password screen and setting up a shop on the ordering app; a
  refusal is the same 400 as before. On the Web, a member of staff whose password is not known to meet the
  rules is held on Security until they change it; one who has signed in with a password that meets them
  since this deployed is not asked. **Deploy this before 1 January**, so people have time to be recognised or
  to change. Migration `AddPasswordMeetsPolicyToUsers`, applied at startup.
  Sign-in and refresh replies gain `passwordRulesChangeFrom`, for the Web. **Tills and handsets are not asked
  to change anything** until `Security:PasswordPolicy:EnforceOnApiClients` is on, when
  `passwordChangeReason` may also be `RulesChanged`. The day is `Security:PasswordPolicy:StrictFrom`. See
  `docs/password-policy.md`.

- **Calling days can belong to one of an upcountry truck's trips.** The Calling schedule page reads the UPC
  workbooks, a sheet per trip, and works out the truck and trip from the towns in the sheet name; the office can
  change either. Shops the workbook marks 🚫 are left out and listed. The van reports take the week's trip from
  the shops the truck called on, so an upcountry day has its own planned customers and CCR, past days included,
  once a truck's workbook is saved.
  `GET /api/route-customers/visit-days` gains `tripDays`; its `visitDays`, and the days the customer app is
  given, hold only days called on every week. `PUT …/visit-days` leaves trips alone. On
  `POST /api/route-customers/schedule-import` a sheet may carry `weekNumber`, and each result sheet and day
  count has one (`0` is every week). Migration `AddRouteCustomerVisitDayTrips`, applied at startup.

- **`amountsCurrency` on `GET /api/DesktopIntegration/invoices/customer/{cardCode}` and
  `GET /api/DesktopIntegration/invoices/{docEntry}`, and ZiG credits on ZiG sales.** Both routes sent a ZiG
  invoice's `docTotal`, `vatSum`, `paidToDate` and line totals as SAP's US dollar figures beside `docCurrency:
  "ZiG"`. They are now in ZiG, credits included, and `amountsCurrency` names the currency; it is absent when
  the amounts are dollars, so a dollar invoice is unchanged. `creditedAmount` on
  `GET /api/DesktopIntegration/sales`, and the credits in the sales reports, counted a SAP credit memo against
  a ZiG sale in dollars; they count it in ZiG. The credit-memo projection keeps each foreign memo's own
  figures for this, in two nullable columns (migration `AddCreditNoteLineForeignAmounts`, applied at startup).
  **After deploying, the projection job reads the older ZiG memos again by itself, 200 a sweep every two
  minutes, newest first.** Until it logs `now holds every foreign-currency memo in its own currency`, a ZiG
  invoice carrying an unread memo comes without `amountsCurrency`, and a ZiG sale carrying one that no till
  credit raised shows the memo's number with nothing credited. **Deploy this, and let that finish, before
  giving any shop a ZiG account.**

- **`POST /api/vansales/order/history` sends a ZiG invoice in US dollars and in ZiG, and says which is which.**
  New on a ZiG invoice: `doc_currency` (`"ZiG"`), `doc_price`, `doc_gross` and `doc_credited`, and on each line
  `doc_price`, `doc_price_total`, `doc_credited_quantity` and `doc_credited_amount`. All are in ZiG, and all are
  absent on a dollar invoice and on a ZiG one with any amount that could not be stated in ZiG. **A handset
  release has to read them before a rep sees ZiG**; until then a phone goes on showing dollars. The existing
  fields stay in dollars and are now consistent. A ZiG invoice
  already went out at SAP's dollar totals, but under `currency: "ZiG"`, with each line's `price` in ZiG, and
  with a credit SAP did not hold yet added to `credited` in ZiG. Now `price` agrees with `price_total`, such a
  credit is converted at the invoice's own rate, and `currency` is `"USD"`. A credit that cannot be converted
  keeps its number in `credit_notes`, adds nothing to `credited`, and is logged as a warning. Dollar invoices
  are unchanged.

- **Split payments at the shop till: `payments` on `POST /api/DesktopIntegration/sales`, `payments` on
  every sale in `GET /api/DesktopIntegration/sales`, and `GET /api/DesktopIntegration/sales/payment-options`.**
  A shop till sale may be paid with 2–20 tenders: header `paymentMethod: "Split"`, `paymentReference:
  null`, `amountPaid` the sum of each payment's `tendered` (or `amount`), and `payments` of `{
  "paymentMethod": "Cash", "paymentReference": null, "amount": 20.00, "tendered": 25.00 }` — `amount`
  net of change, a reference on each Ecocash and Innbucks payment, `tendered` above `amount` on Cash
  only. The amounts must come within 0.05 of the server's total; the Cash payment, else the largest,
  absorbs the difference. `Split` is refused without `payments`, a single payment is refused (send the
  tender on the header), and vending cannot split. The payments are stored in the new
  `DesktopSalePayments` table (migration `AddDesktopSalePayments`), declared to the fiscal platform as
  the receipt's `payments` (`[{ "paymentType": 0, "amount": 20.00 }, …]`, money types as integers,
  beside the existing `paymentType` — the largest — and `paymentAmount`), settled in SAP from their
  amounts (cash to CashSum, card and wallets to TransferSum; one payment that maps to no payment means
  leaves the sale `Unmapped`, naming it), and described in the invoice Remarks. Every sales report reads
  a split sale's money from its payments: once in the totals, under each of its tenders in a
  by-tender breakdown (so those counts can add up to more than the sales), its credit shared across its
  tenders by what each paid. Sales-list rows carry `payments` always — one synthesized from the header
  for a sale paid one way — and the tender filter matches a split sale on any payment. Gated by
  **`DesktopSales:SplitPaymentsEnabled`, default `false`**: while off, a sale with `payments` is refused
  with `DesktopSales.SplitPaymentsDisabled` and nothing is sold. **Deploy order: the Fiscalisation
  platform update, then this API, then turn the switch on** (see DEPLOYMENT.md). A request without
  `payments` serialises and hashes exactly as before, so retries of older sales still replay.

- **A shop till asks the office for a credit, and an administrator approves or declines it.** A till
  signed in as a TillOperator or a Cashier now reads a sale's credits and its credit form
  (`GET /api/DesktopIntegration/sales/{reference}/credit-notes` and `.../prepare`) and can post the same
  form to the new `POST .../sales/{reference}/credit-notes/requests`. The request is checked and its
  lines held exactly as a credit's are, but it is saved as `PendingApproval`: nothing is filed with
  ZIMRA and nothing counts it as credited. Replaying the same `requestKey` and body answers the saved
  request and never issues it. Shop & Vending Credits (`/desktop-credit-notes`) gains a **Waiting for
  approval** tab with its count, showing the sale, shop, lines, amount, reason, note and who asked,
  where an administrator **approves** it (`POST /api/DesktopIntegration/credit-notes/{id}/approve`,
  which issues it at once) or **declines** it with a reason
  (`POST /api/DesktopIntegration/credit-notes/{id}/decline`, which frees the lines and pushes
  `DesktopCreditDeclined` to the sale's `warehouse:{CODE}` group). Two deciding at once cannot both win;
  the second gets 409. A credit's answer gains `requestedByName`, `decidedByName`, `decidedAtUtc`,
  `decisionNote` and its `lines`; the office list gains those and `note` per row, and
  `pendingApprovalCount`. A till is held to its own shop's sales (403 otherwise), and the credit writes
  themselves still admit no till role. New statuses `PendingApproval` and `Declined`; migration
  `20261211064001_AddDesktopCreditNoteTillRequests` adds the request and decision columns. See
  `docs/desktop-credit-notes.md`.

- **Shop tills report wastage and damage; the office posts it to SAP or rejects it.** Three endpoints
  under `/api/DesktopIntegration/write-offs`, for `TillOperator` and `Cashier` holding the new
  `stock.writeoffs.request` permission (in both roles' defaults, so existing accounts have it):
  `GET /reasons`; `POST` with `clientRequestId` (required), `reason`, `remarks`, `docDate`
  (`yyyy-MM-dd`, the day the stock spoiled, not in the future, at most 31 days back), an optional
  `warehouseCode` and 1–100 `lines`, answered `201` with `{ message, alreadyRequested: false, writeOff }`
  or `200` with `alreadyRequested: true` on a resend; and `GET ?days=30` (1–90) listing the shop's own
  till reports as `{ items }`. A report is for the caller's shop warehouse only — another is a `403
  StockWriteOff.WarehouseOutsideShop`, and an account with no shop a `403 StockWriteOff.NoShop` — and
  is saved as the new status **`Requested`** without touching SAP. The office posts it with
  `POST /api/stock-write-offs/{id}/post` (`{ remarks? }`; raises the goods issue on the report's
  `docDate`, with the usual stock check and lock; also retries a `PostFailed` write-off) or rejects it
  with `POST /api/stock-write-offs/{id}/reject` (`{ remarks }` required), to the new status
  **`Rejected`**; both need `stock.writeoffs.post` and the second of two people deciding gets a `409`.
  Write-off responses gain `docDate`, `source` (`Web` or `Till`), `decidedByName`, `decidedAtUtc` and
  `decisionRemarks`; list items gain `source` and `docDate`; `statusCounts` now names every status,
  `0` included. A client that switches on `status` must expect `Requested` and `Rejected`. The Web's
  `/stock-write-offs` gains a **From tills** tab where the office reads each report and posts or
  rejects it. Migration `AddTillStockWriteOffRequests` adds six columns to `StockWriteOffs`; existing
  rows become `source: "Web"` with no `docDate`. Deploy the API before the Web and before any till
  build that reports wastage.
- **A shop till cashes up its own day, and the office approves it on the Reconciliation page.** Two new
  endpoints for the tills, roles TillOperator, Cashier and CartVendor: `GET /api/DesktopIntegration/cash-up`
  (`?date=` yyyy-MM-dd, today in CAT when left out) answers the till's own sheet, the same shape as
  `GET /api/vending/cash-ups/sheet`; `PUT /api/DesktopIntegration/cash-up` keys its count with the body of
  `PUT /api/vending/cash-ups` (`businessDate` required) and is saved the same way: same validation, 409
  `VendingCashUp.Stale` and `VendingCashUp.AlreadyApproved`. The cashier is always the signed-in account
  and the warehouse the one it sells from (its shop's, or a cart vendor's one warehouse); a body
  `cashierUserId` or `warehouseCode` naming anything else is 403 `VendingCashUp.NotYourDrawer`, and an
  account with no such warehouse is 403 `VendingCashUp.NoTillWarehouse`. A shop till's day is held
  against its `KefalosShopTill` sales; a vending day is still held against `KefalosVending` sales only,
  with figures unchanged. The sheet and every reconciliation row gain `source` (`Vending` or `Shop`); for
  a shop till `depotName` is the shop's name and `businessPartnerCode` the shop's.
  `GET /api/vending/cash-ups` takes `source=vending|shop|all`; left out it is `vending`, so a caller that
  names none gets exactly the rows it got before. Approve and query work on shop counts as on vending
  ones. **A till account now keys only its own drawer on `PUT /api/vending/cash-ups` too**: an older shop
  till signed in as Cashier with a shop, which could key any vending cashier's count, is refused with
  `VendingCashUp.NotYourDrawer`; office Cashiers and Admins are unchanged. `/vending/reconciliation` has a
  Vending / Shop tills switch (vending stays the default; `?source=shop` opens on the shops), says Shop
  where it said Depot, and exports a Shop till reconciliation workbook. An Admin or Cashier can open a
  shop till's day from its row and save a count or recount there; Open cash-up stays vending-only.
  Migration `AddVendingCashUpSource` adds `VendingCashUps.Source` (`Vending` for every existing row).
  Deploy the API with the Web: an older API ignores `source` and would show vending rows under the shop
  switch.

- **`newCustomers` on `GET /api/van-sales/truck-report`, and the van sales daily report shows customers
  seen and new customers.** The truck report now names the customers each day's `newCustomers` count
  counts, on the same truck and day: `routeId`, `routeCode`, `routeName`, `tradingDate`, `code`, `name`,
  `addedBy` and `addedAt` (CAT). The field is additive; an older API leaves it out. The daily report
  email and its Daily Report sheet gain a Customers group (Seen, the shops checked into, as the
  management report's Customers counts them; New, the customers added) per truck and for All trucks.
  Its workbook's Raw Data sheet shades each truck-day that added customers and lists them by name under
  the days, tagged NEW. **None of the daily workbook's three sheets has an AutoFilter any more**: its
  arrows sat over the column headings and management asked for them gone. Raw Data's total row reads
  TOTAL and still sums with SUBTOTAL, so a filter turned on in Excel (Ctrl+Shift+L) totals what it
  leaves. The Daily Truck Report's own export and the management workbook keep their filters. Deploy
  the API with the Web: against an older API the Raw Data list says no customer was added.

- **A `whatsapp` check on `/api/health`, and an email when the WhatsApp documents session stays down.**
  The check, under `dependencies`, reads the session customer documents and the morning daily sales
  report go from (`CustomerDocuments.WhatsAppSessionId`, or the one the delivery job would choose). It is
  `Degraded` while that session is not `ready` (`qr_ready`, `disconnected`, `failed`, gone from the
  gateway) or the gateway cannot be reached, and `Healthy` when it is ready. A node with
  `OpenWA__Enabled` off, as .58 is, reports `Healthy` with a note. Its data gives the session id and
  name, its status, `statusSinceUtc`/`minutesInStatus` and, while down, `downSinceUtc`/`minutesDown`;
  never the phone number, the API key or the webhook secret. The reading is reused for a minute. Every
  node with the gateway now also reads the session once a minute itself, whether or not the delivery job
  runs, automatic sending is on, or anything is queued. While the session is down it raises the existing
  in-app SessionDown alert to the Admin role (every 6 hours). Once it has been down for
  `CustomerDocuments:SessionDownEmailAfterMinutes` (120) it also queues an email to
  `CustomerDocuments:AlertRecipients`, or `SystemHealthAlert:AlertRecipients` when that is empty, then a
  reminder every `SessionDownReminderHours` (24) while it lasts, and a "WhatsApp is back" email when it
  is ready again. From 2026-11-21 to 2026-12-03 the session sat logged out after the gateway's host
  rebooted, `/api/health` said Healthy throughout, and twelve days of sales reports were never sent.
  With `SystemHealthAlert:Enabled` on, the system health alert mail now lists `whatsapp` too when it is
  Degraded. The check is never `Unhealthy` and is not tagged `ready`, so it cannot take a node out of
  rotation or block a deployment.

- **The wash bay and shops' stock users see every SAP-held transfer, and approve and add those into or out
  of their warehouses.** On SAP-Held Transfers, WashBay and ShopStock now see every warehouse's held drafts.
  They approve and add a draft that leaves *or enters* their warehouses — WASHBAY for the wash bay, the
  warehouses on the account for a ShopStock user; any other row says it is not theirs and offers neither.
  Before, a ShopStock user saw only drafts leaving its warehouses (so never Dispatch → KEFSHOP), and the
  wash bay could add every warehouse's. ShopStock now holds `transfers.approve_sap` by default and opens on
  the *Waiting for approval* view, like the wash bay. Converting a transfer request on the Transfers page
  is unchanged. An add outside the caller's warehouses answers `SapTransferApproval.OutsideWarehouseScope`
  instead of `InventoryTransfer.WarehouseNotAssigned`.
  `InventoryTransfer.WarehouseNotAssigned`.

- **The wash bay approves transfers coming into WASHBAY from SAP-Held Transfers.** The page has a
  second view, *Waiting for approval* (`GET /api/sap-transfer-approvals?awaitingApproval=true`), and
  the wash bay opens on it, filtered to drafts going to WASHBAY. A request waiting at its SAP stage,
  `Factory Washbay` (template 91 "Washbay Transfers"), can be approved or rejected in the drawer, through
  `POST /api/sap-transfer-approvals/requests/{code}/decision`. The decision is recorded in SAP as the
  app's SAP approver, with the person's name in the remarks, as credit memo decisions are. It needs the
  new permission `transfers.approve_sap`, which Admin and WashBay hold by default. Drafts held at a
  sending warehouse's stage (Bulawayo Depot, Graniteside, Returns, Dispatch) are listed with whom they
  wait on, and are still decided in SAP Business One.

- **An `attachment-storage` check on `/health/dependencies` and `/api/health`.** Once a minute the
  API writes a small file into the attachments folder and into each folder directly under it, then
  deletes it. The check reports the last result. One failed write is `Degraded`. Two in a row, or a
  write that has not come back after 15 seconds while the one before it also failed, are
  `Unhealthy`. That puts a dead upload share in the system-health alert mail and on the dashboard.
  On 2026-11-23 the share dropped and every POD upload from 06:25 failed, and nothing reported it,
  because no check looked at the store. The check is tagged `dependencies` only, so a dead share
  never takes the API out of rotation or blocks a deployment. The probe file is
  `.health-probe-<machine>-<pid>.tmp`, and the server log records one error when the store fails
  and one line when it recovers.

- **Failed invoices and credit notes pick up their fiscal receipt on their own.** A new
  `fiscal-receipt-pickup` job (every 5 minutes, `FiscalReceiptPickup` in appsettings) asks the
  fiscalisation platform whether it holds a receipt for each SAP invoice and credit note whose
  fiscalisation failed in the last 14 days, and records the receipt it finds as a `Fiscalised` row with
  source `FiscalReceiptPickup`. The document then reads Fiscalised on every list, PDF and the console
  without anyone pressing Fiscalise. It only reads and never files, so it also covers what the filing
  passes leave to a person: a failed Fiscalise press, an unresolved outcome, and a credit note the sweep
  has stopped sending. Each document is asked 5, 10, 20 … up to 60 minutes after its latest failure. A
  receipt dated more than a day before the document was first recorded is taken to belong to an earlier
  document SAP gave the same number, and is logged and left alone. `IncludeCreditNotes: false` limits it
  to invoices.
- **The receipt pick-up also re-checks invoices raised in SAP.** The status backfill reads such an invoice
  once, when the invoice list first shows it, and records `Not Fiscalised`; nothing asked again, though it is
  usually fiscalised later when printed from B1, so it kept a Fiscalise button until someone pressed it. The
  pick-up now takes a `Not Fiscalised` invoice as it takes a failed one. `FiscalReceiptPickup:InvoicesFrom`
  (a CAT date, `2026-11-16`) limits it to invoices first seen in the fiscal log on or after that day.

### Changed

- **`GET /api/DesktopIntegration/sales/month-on-month` prices ZiG at SAP's rate, and can give a tender or item
  more than one row a month.** Each row of `tenders` and `items` gains `perUsd`, SAP's rate on the days of its
  sales (null for USD, and for days SAP has none for), and a new `rates` list gives it by day. ZiG rows are split
  by rate, so a caller that expected one row per month, place, currency and tender or item must add them up. The
  Web page no longer asks for a rate; **deploy the API and the Web together**, or the page cannot build the report.

- **The van sales daily report counts only the day's customers, and the CBD truck's round is one weekday's.**
  The email and its workbook no longer have the Route column. Planned is the day's round; a truck with no
  round known for the day (an upcountry trip whose area nobody named) shows a dash there and for its CCR,
  where it used to show its whole customer list. Naming the area worked on the Daily Truck Report gives it a
  round, once the truck has worked that area before in the last 13 weeks, and so does loading its trips on
  the Calling schedule page. Separately, where a route's stops name the same area on several weekdays, as "CBD town" is from Wednesday to Friday, a day's round no longer
  takes in the other weekdays' customers. **That lowers the CBD truck's planned customers and restates its
  CCR, for past days too, in every report built on van truck-days.** No request or response shape changes.

- **ZiG invoices post their standard-rated VAT under `O8`, not `O1`.** SAP names `O1` "15.5% Output VAT
  ZWL" (the retired Zimbabwe dollar, tax account 805000); `O8` is "15.5% Output VAT ZiG" (805650). Most of
  the item master still carries `O1`, and a ZiG document passed it through, so the first ZiG till sale
  (invoice 842436 on COR013, 21 Dec 2026) booked its VAT to the ZWL account. On a ZiG document any
  standard-rated group (`O1`, `O01`, `O8`) now becomes `O8` and is pinned as the line's `VatGroup`; on a USD
  document `O8` now becomes `O01` as `O1` already did. Exempt and zero-rated groups, and documents in other
  currencies, are unchanged. The rate is 15.5% throughout and `O1`/`O8` share FDMS tax id 515, so no total
  and no fiscal receipt changes: only the ledger the VAT lands in. **ZiG invoices already posted under `O1`
  are not corrected by this change; finance decides how to move them.**

- **Sales reports file ZiG under one currency key, `ZIG`, and state the counters' day per currency.** A shop
  till sends ZiG as `ZWG` on some builds and `ZiG` on others, and the reports upper-cased it into two sections.
  Every report keyed by currency (management report, item analysis, desktop sales analysis and review, van
  sales analysis, counter month-on-month, sales tracker, daily WhatsApp, credit-note list) now files both as
  `ZIG`; `ZWL` keeps its own key. **A caller that matched a section on `"ZWG"` must match `"ZIG"`.**
  `GET /api/DesktopIntegration/end-of-day/report` adds `currencyTotals` (count, total, VAT, paid, credited and
  gross profit per currency, USD first) and a `currency` on each partner, sale and unposted sale; partners are
  grouped by card code and currency. The top-level `totalSalesAmount`, `totalVatAmount`, `totalAmountPaid`,
  `totalCreditedAmount` and `grossProfit` are kept but add every currency together: do not show them as money.
  The nightly end-of-day email and the Shop & Vending Sales page show one line per currency. The daily
  WhatsApp report's `salesCount` now counts the dollar sales its figures describe, and each other currency
  carries its own count and tender split. The desktop sales review ranks its large sales within each currency.

- **A ShopStock account reads both of its shop's selling accounts.** From 2026-12-21 a shop's ZiG till sales
  are invoiced to the shop's ZiG account, so a stock user given the US dollar account saw half the takings.
  `GET /api/DesktopIntegration/sales` and the sales analysis now read the user's partner and, when that is a
  shop's account, the shop's other one; naming either narrows to it, and naming any other is still refused.

- **The shops' ZiG accounts are excluded from POD tracking** (COR013, COR014, MAC013 and the retired COR012),
  as their US dollar accounts already were. The POD upload page and the POD Excel report now use the API's
  list, which also adds COR011 and CIS006 to the Web's copies.

- **A van converting a sales order is refused when it names a currency the order is not in.**
  `POST /api/vansales/order/convert-to-invoice` answers `400`
  `DesktopIntegration.ConversionCurrencyMismatch` and reserves, signs and queues nothing. The handset says
  USD on every conversion and sends the order's own prices, so a ZiG order at 120.00 was signed with ZIMRA
  and invoiced at USD 120.00. The office has to invoice a ZiG order on a van's account. A blank `currency`
  is still read as USD, an order with no currency is USD, and a handset that sends `ZiG` for a ZiG order is
  accepted. Dollar orders, `POST /api/DesktopIntegration/sales-orders/convert-to-invoice` and
  `POST /api/SalesOrder/{id}/convert-to-invoice` are unchanged.

- **Every staff page now calls the API as the signed-in user for as long as it stays open.** The
  access token is renewed as each request leaves, on the one client all pages share, so it no longer
  depends on the page having navigated. Until now a page that stayed open kept sending the token its
  last navigation attached, and an hour later the API refused it with a 401 (it no longer answers an
  expired token beside the API key as the key): timers, hub pushes and long forms failed, and some
  pages said "Your session has expired" to somebody still signed in. Operators may also notice that a
  tab that stays open stays signed in. It used to be signed out the first time it was touched after
  seven idle days; now it is renewed while it sits there, until the tab is closed.

  Two kinds of call are not covered and still need `ApiTokenAuthentication`: one made on a client a
  class builds for itself from `IHttpClientFactory`, and the retry of a refused upload, whose body
  cannot be sent twice.

- **A van customer added today is in neither the CCR nor the PCR that day.** On the trading day a rep
  adds a route customer (the customers the daily report's New column counts), that shop is taken out of
  both halves of both rates: off the day's round even where the office scheduled it for that weekday,
  out of the planned calls made, and out of the PCR's calls made and productive calls, whether it was
  checked into, sold to, or both. From the next day it is an ordinary customer: the next round in the area
  it was first called in holds it, and every call on it counts. A shop added but never checked into or
  sold to is on no round until it is called on or given a visit day. Every report built on van truck-days
  moves together — the daily truck report and its email and workbook, the management report, Departure
  Compliance, Van Sales Performance and Coverage — so a day with sign-ups reads a little differently
  from before, usually a slightly lower PCR. Customers visited is unchanged.

- **Choosing a till sale's posting date can be limited to some business partners, and
  `GET /api/DesktopIntegration/sales/posting-date-policy` now answers for the caller.** Settings → SAP
  Connection has a new Posting Date: Business Partners row under the Till Sales: Choose Posting Date
  switch: every business partner, or only those listed. A till sells as its shop's business partner, so
  listing a partner covers every till that sells as it. A switch saved before this has no list and still
  covers every partner until someone narrows it.
  - `allowCustomPostingDate` in the `GET` is now whether the **caller's own** till may choose: the switch
    is on and covers the partner the account sells as. An account that sells as no partner, such as an
    admin, reads `false` while the switch covers only some partners. The switch as saved is in the new
    `enabled` field, and the partners it covers in `businessPartnerCodes` (empty for every partner). The
    till reads only `allowCustomPostingDate`, so it needs no release; anything else that read
    `allowCustomPostingDate` as the switch should read `enabled`.
  - The `PUT` takes `businessPartnerCodes` (up to 200 SAP card codes, empty for every partner), and
    `allowCustomPostingDate` may now be left out. Either one omitted is kept as saved, and a body with
    neither is refused with a 400.
  - A till sale with an earlier `postingDate` whose partner is not covered is refused with the existing
    `DesktopSales.PostingDateNotAllowed` code (a 400). The message says the date is not switched on for
    that partner, rather than that the switch is off.
  - `PostingDatePolicyChanged` is pushed to each selling account's `user:` group with that account's
    own answer, instead of the same policy to `all`.
  - A saved partner list the API cannot read turns the switch off rather than opening it to every
    partner. Saving the list again from Settings puts it right.

- **Sales reports count a backdated till sale on the SAP posting date the till chose, not the day it
  was keyed in.** A sale keyed in on 10 Dec with 9 Dec as its posting date is in SAP on the 9th, and is
  now on the 9th in the reports too: the vending outlet cards and vendor pages
  (`/api/route-customers/sales-summary`, the vendor's sales, product mix and product sales), the sales
  tracker and its emails, the management sales report and its item drill-down, the sales analysis, the
  month-on-month report, the desktop sales review and the daily sales WhatsApp report. Its credits move
  with it. A report already sent for the 9th did not have it, and the 10th's no longer will. On the
  vendor's sales, the sale's `soldAt` is now the posting date. The till's own records stay on the day it
  was sold: the fiscal receipt and fiscal day, the end-of-day report, cash-ups, consolidation, posting,
  and the desktop sales list's date filter. Migration `AddDesktopSaleReportDayIndex` adds an index on
  `COALESCE("PostingDate", "DocDate")`, built concurrently.

- **The Sync special prices button on the Settings page reads SAP's special prices four pages at a
  time.** `POST /api/price/special-prices/sync` (and the desktop integration's
  `prices/special-prices/sync`) read the 8,600-odd special prices with a current header 100 at a time,
  one page after another: about 50 s, five times on 9 Dec 2026. SAP now counts them first, and up to four
  pages are at SAP at once on the sync's own connections, so other SAP calls do not wait behind it. The
  rows reach the parser in the same order, so the same prices are kept. When SAP cannot count them, the
  read goes one page at a time as before and logs a warning starting "Could not count special prices".

- **Opening a credit note approval, and adding one, asks SAP only for the credit notes that may be
  against the draft's invoice.** To show and check what is left to credit on the invoice, both read
  every credit note of the customer since the invoice, lines and all, and kept the few that name it in
  Customer Ref. No. or were copied from it: 12–13 s for the busiest customers. A bound SAP query
  (`CN_ROOM_CANDIDATES`) now finds those, and only they are read whole. The first use after the deploy
  creates the query object in SAP, about 50 s once; its timings show under that code on the
  call-timings page. Should SAP refuse the query or not answer it in 20 s, the API reads every credit
  note of the customer as before and logs a warning starting "Could not ask SAP which credit notes".

- **Approving a sales order no longer waits for SAP.** The approve button records the approval and
  answers at once; the order is posted to SAP behind it, by a clustered job (`sales-order-approval-post`)
  that the approval wakes and that also sweeps every 30 s. The post is the same approval the button used
  to run (live prices, credit check, duplicate guards, the posting lock), one order at a time, in the
  approver's name. On 9 December the 25 approvals made kept their approvers waiting 4 to 22 s each, 220 s
  in all, and 157 s of that was SAP adding the document, which nothing on our side can shorten. Until SAP
  takes the order it keeps its status and shows *Posting to SAP* on Sales Orders and Mobile Drafts, the
  page says how the post went when it settles (posted as Doc #N, or SAP's reason), and edits, status
  changes and deletes of it are refused. A refusal returns the order to where it was with the reason in
  its sync error, as before. The job does not try it again by itself, and the approver now gets a
  "Sales Order Not Posted" notification with the reason. When SAP could not confirm whether it took the
  order, the notification says so instead: approving it again after the 5-minute hold looks for it in
  SAP before posting. The "approved" notifications to a mobile order's rep and the office are sent once
  SAP has the order rather than when the button is pressed. A node that stops mid-post leaves the request
  for the next pass, which finds the order in SAP if the create had already gone.
  `POST /api/SalesOrder/{id}/approve` returns the order with `sapPostRequestedAt` set while the post is
  owed. Van orders still post themselves straight after they are saved.

- **The van handset's invoice history is read whole behind the call, not in front of it.** When a van's
  window of invoices was last read whole from SAP over an hour ago, `POST /api/vansales/order/history`
  now answers from the held window topped up with new invoices, and reads the whole window again in
  the background for the next call. The rep waited for that full read before: 9–30 s at about 60 ms an
  invoice, and on 9 Dec 2026 it was 42 of the route's 62 calls slower than a second. A header field
  edited by hand in SAP after posting (customer reference, due date) now reaches the handset one call
  after the hourly re-read, not on it. New invoices still appear on every call. A window not read whole
  for 4 hours, or not held at all (the first call of the day, or after a restart or slot switch), is
  still read whole in front of the call. The slow-call log line ends `; N read whole behind the call`,
  and each background read logs `Read <window> whole behind the call` with its time.

- **The van handset's sign-in, refresh, customer list, check-in and start of day reuse the van
  account's SAP business partner for 30 minutes.** Each of them read it from SAP, and a sign-in or a
  refresh read it twice. A change to a van account's currency, price list or branch in SAP, or to the
  name shown for its route, now reaches the handsets within 30 minutes, or at once after an API
  restart. Reps without a route account have their customers' partners kept the same way. A partner
  SAP has no record of, or a failed read, is not kept.

- **The API and Web keep 31 days of log files, where they kept about two weeks.** Each slot's `logs`
  folder was limited to 31 files, and one day often took several: every start opened a new file, and
  a new process opened another while the one it replaced still held the day's file. On 2026-12-02 each
  API slot had nine. Files are now deleted once they are 31 days old, however many there are, and a
  restart carries on in the day's file when it is free. A slot's folder holds only the days that slot
  was live, so look in both the Blue and Green folders. Across both slots that is about 150 MB for the
  API and 25 MB for the Web.

- **Uploads no longer fail while the attachment store is down.** POD, crate POD, van POD and every
  other attachment upload is written to `attachments-spool` under the upload root, on the API server's
  own disk, when the store cannot take it. It goes there straight away once the `attachment-storage`
  probe has failed, and after the store's own error for uploads that arrive before the probe notices.
  The upload answers as usual, and its row points at the spooled file, so the attachment can be viewed
  and downloaded at once. Every minute, once the store takes the probe's test write again, the API
  copies each spooled file into the same place under `attachments`, points the row at the copy, and
  deletes the spooled file. Only one process moves files at a time (`attachments-spool\.mover.lock`),
  so both slots can run during a deploy. An upload is still refused with the retryable 503 if the spool
  cannot be written either, or if the store failed after reading a request body that cannot be read
  again (no controller sends one). Between 20 November and 2 December the store was down for about four
  days in all, and every POD upload in that time was refused.
  The `attachment-storage` check still reports an outage as `Unhealthy`, because only the server that
  took a spooled upload can serve it until it is moved. Its message now says uploads are kept on the
  server, and how many are waiting. Its data gains `spooledUploads`, `oldestSpooledUtc`,
  `spooledWithoutRecord`, `lastSpoolMoveUtc` and `spoolMoveError`. It is `Degraded` while the store
  takes test writes but refuses the moves. A spooled file no row points to is counted in
  `spooledWithoutRecord`, left where it is, and never alerted on. See
  `docs/operations/attachment-store.md`.

- **The approval pages keep SAP user and template names for 12 hours instead of 10 minutes.** This
  covers the credit note approvals and the SAP-held transfers, their lists and their details. A user or
  approval template renamed in SAP can show its old name until the next day, or until the API restarts.
  Stages are still held for 10 minutes, because they carry their approvers: adding the service approver
  to a stage in SAP still opens it within 10 minutes. Before this, each page was opened about once
  every 8–12 minutes, so most loads read every name from SAP again. On 2026-12-07 a held-transfers list
  load averaged 14.5 SAP calls, where 5 do the work.

- **The IIS app pools recycle at 03:00 every night instead of every 29 hours, and a deploy no longer
  restarts the live API before its cutover.** `Update-Production.ps1` sets each pool it manages (the
  API and Web slots and the old public pools) to `periodicRestart.time` 0 with one recycle scheduled
  at 03:00. IIS's 29-hour default reached working hours about twice a month: the API froze for about
  20 s and every open Web page lost its connection. The first deploy to apply the setting recycles
  each pool once when it writes it, the live one included, so run that deploy outside trading hours.
  The deploy also no longer saves the live slot's web.config when the API-key expiry it writes is
  unchanged. That save had restarted the live API for 10–35 s about 40 s before every cutover. The
  live slot is still written, and restarted, when the expiry is renewed.

- **The van handset's invoice history is read whole from SAP once an hour and topped up in between.**
  `POST /api/vansales/order/history` keeps each van's window of invoices in memory after the first
  read, and on later calls asks SAP only for invoices with a higher `DocEntry` (new ones, backdated ones
  included). The response is unchanged. Fiscal state, sale numbers and credits are still read from the
  database on every call. What can lag: a header field edited by hand in SAP after posting (customer
  reference, due date) reaches the handset at the window's next full read, up to an hour later. A
  window of 500 invoices or more is still read whole every time. Between 6 Nov and 6 Dec 2026 the route
  averaged 9.4 s over 15,550 calls. A read the handset gives up on now finishes and is kept for the
  retry. Each call slower than 1 s logs its SAP and database time at Information.

- **A cashier reads the shop, vending and van sales and no longer credits them.** Cashier now has the
  Shop & Vending Sales link (`/desktop-sales`), and keeps posting and fiscalising those sales.
  `POST /api/DesktopIntegration/sales/{reference}/credit-notes` and its `/{id}/reconcile` and
  `/{id}/continue` now answer 403 to a Cashier. They still admit Admin, ApiUser and CartVendor, and a
  cart vendor that also holds Cashier still credits through its CartVendor role. On Shop & Vending
  Sales, Vending Sales and Van Invoices, a cashier or a manager sees **View credit notes** (read only)
  in place of **Credit notes**, and only on a sale that already has credits. SAP credit notes at
  `/credit-notes/create` are unchanged.

- **A till sale checks its batches against SAP in one read, not one per line.** Before a till sale is
  taken, its stock is checked against SAP. That check used to read each batch-managed line's batches
  on its own, one after another, while the customer waited. A sale with two or more batch-managed items
  now reads all their batches at once, through a new stored query, `ITEMSET_BATCHES_V1`. It returns the
  same rows the per-line reads did, so a sale is refused, or allowed, exactly as before.
  - Why: each read is quick (54 ms median on 2026-12-07), but any SAP read can take about six seconds
    instead. In the API logs for 23 Nov to 6 Dec, 600 of the 889 till sales that took over five
    seconds finished between 6.0 and 7.75 s. Fewer reads per sale means fewer chances of that wait.
  - The new query is set up in SAP in the background the first time it is needed. Setting it up for
    the first time takes 30 to 40 seconds, so until it is ready, and if SAP ever refuses it, each line
    reads its own batches as before. A failed set-up is retried after 15 minutes.
  - Everything else that allocates batches through the same check reads them the same way: web
    invoices and their validation, the till sale posting job, the 18:00 consolidation, van end-of-day
    posting and stock reservations.

- **Stored SAP queries ask for their decimals as text, and a read SAP never answers is not sent again.**
  A Service Layer worker writing a decimal into a `SQLQueries` answer can stall for good, at a full core
  and up to 8 GB; on 23 Nov 2026 thirteen of them held 76.8 GB on the SAP server and HANA's index server
  was killed six times. What an operator will see after this deploys:
  - 42 stored queries are rewritten on first use: `LEFT(T0."Quantity", 40) AS "Quantity"` for each
    decimal column (25 statements) and `LEFT(SUM(T1."LineTotal"), 40) AS "Revenue"` for each total
    (17: the reports, the statement and GL opening balances, the sales quantities and the packaging
    stock). Six get new objects in SAP and leave the old ones behind: `STOCK_QTY_V2_<whs>`,
    `WHS_BATCHES_V2_<whs>` and `NOBATCH_QTY_V2_<whs>` per warehouse, `BATCH_SEARCH_V2`,
    `SHOP_PRICES_V2` and `SALES_QTY_V2`. The content-addressed ones (`…_<12 hex>`) get new codes too,
    as any SQL change gives them. The first read of each pays for the create, tens of seconds on this
    OUQR.
  - The stuck-read hold (`SAP:StuckReadHoldMinutes`, 10) now grows fourfold each time the same read
    sticks again before SAP answers it, up to `SAP:StuckReadMaxHoldMinutes` (1440, new).
  - The `sale-invoice-cost-sync` job ends its run on a read SAP never answered and records the
    warehouse and invoice range in the new `SaleInvoiceCostStalledReads` table. Those invoices show no
    gross profit until the statement changes or the row is deleted. It used to ask again every
    15 minutes all night.
  - Amounts read from stored queries now arrive in full (`21336.13`, where SAP's number was `21336.1`),
    and text that is not a number fails the read instead of counting as zero.
  See `docs/sap-interaction-audit.md` §7b.

- **Transfers are now depot or factory transfers, and factory transfers are approved in SAP.** A
  transfer that touches no depot and no van — a direct transfer or a transfer request, the factory shop
  (`KEFSHOP`) included — no longer goes through the app's approval templates and stages. Its approval opens
  settled, and SAP's own transfer approval templates decide it: on a route one of them covers it is saved
  to SAP as a draft (status `HeldInSap`) for a B1 user to add, which starts SAP's approval, and the app
  adds it once SAP approves it (`POST /api/InventoryTransfer/pending/{id}/post`, or Convert on a
  request); on any other route it posts at once. Depot transfers are unchanged. Held transfers and
  requests carry `transferType`; held transfers carry `sapDraftDocEntry`, `sapDraftDocNum`,
  `sapApprovalState`, `sapApprovalTemplates` and `sapCheckedAtUtc`; the route preview carries
  `transferType`, `sapApprovalKnown` and `sapApprovalTemplates`. A factory request with an app approval
  still pending from before this change converts through SAP all the same. The "Dispatch to Factory
  Shop" and "Factory Shop returns to Dispatch" templates no longer hold anything. Replaces 2026-11-12's "both
  approvals" for conversions on SAP-approved routes.

- **Sales reports show a sale's margin from the evening it posted, not minutes after.** The
  `sale-invoice-cost-sync` job, which copies SAP's booked gross profit for the reports, now runs every
  15 minutes from 20:00 to 05:45 CAT instead of every 5 minutes all day. Margin is measured only on
  sales already costed (`costedSalesCount`, `costedNetAmount`), so during the day a report asked for
  `includeMargin=true` leaves today's sales out of it until the evening. The job's SAP reads were
  among those the Service Layer hangs on, and each hang leaves a Service Layer worker eating memory on
  the SAP host.

- **A credit memo added from an approved draft names who raised it in its Remarks.** `POST
  /api/credit-note-approvals/{code}/add` now appends ` | Raised by <name> (<user code>)` to the new
  credit memo's Remarks (ORIN.Comments) after SAP adds it, because SAP records the app's own account
  as its creator. Anything that reads a credit memo's Remarks verbatim will see the extra text; the
  fiscal receipt does not.

- **Every odometer reading is kilometres; the per-route Miles setting is gone.** CBD, West 1 and
  Bulawayo UPC were set to read miles, and every report multiplied their readings by 1.609. Their
  readings are now taken as kilometres like every other truck's, so their reported distances (and km
  a litre) drop to about 62% of what reports showed before, including for past days. `odometerUnit`
  is removed from `RouteDto`, `SaveRouteRequest`, the compliance report's days and the truck report's
  days; a client still sending it on a route save is ignored. The fleet export
  (`scripts/FleetReport/Export-FleetMonth.sql`) no longer has an `odometer_unit` column, and the
  fleet workbook's Van days sheet has no Unit column. Migration `RemoveOdometerUnit` drops both
  columns; its Down restores the three seeded miles routes.
- **An Admin can correct the odometer readings on a rep's trading day.** `PUT
  /api/van-sales/route-days/{id}/mileage` (Admin only), from the Departure Compliance page. The day
  is corrected in place, so every report and the handset read the new figures; each correction is
  kept with what the rep typed, who changed it and why, and the compliance report's days carry it as
  `mileageCorrection`.

- **Converting a transfer request on a route SAP's own approval covers no longer posts the transfer.**
  Where an active SAP approval template on inventory transfers would hold the route (for example
  "Transfer To CMFS1" for anything into CMFS), and the route touches no depot or van, Convert — once
  the request's approval in the app is complete — saves the transfer to SAP as a draft instead. Someone
  adds that draft in the SAP client, which is when SAP's template holds it for its approver; once SAP
  approves it, Convert (or SAP-Held Transfers) posts it and closes the request. `POST
  /api/InventoryTransfer/request/{docEntry}/convert` and the approval decision route answer 200 with
  `transfer: null` and the new `sapApproval`, `sapDraftDocEntry`, `sapDraftDocNum` and
  `sapApprovalTemplates` fields meanwhile; a client that read `transfer: null` as "awaiting approval in
  the app" should read `sapApproval` too. A draft SAP rejected answers 409
  `InventoryTransfer.SapApprovalRejected`. Depot and van requests convert exactly as before. Each draft
  line names the item's inventory unit (`UoMEntry`), because SAP refuses a transfer draft without one
  ("specify a UoM code"); posted transfers are unchanged.

- **Credit memo fiscalisation no longer stops at a memo held for REVMax.** When REVMax could not be
  asked whether it filed a memo's original invoice, the scheduled sweep (`sap-credit-note-fiscalisation`)
  ended the whole pass. That memo was the oldest, so it came first every pass, and no newer memo was
  reached until it left the 14-day window. The sweep now passes over such memos, files the rest, and
  tries the held ones again next pass. They do not count toward `BatchSize`. The log no longer says
  "Stopped early: REVMax could not be asked what it already holds."; look instead for the warning
  "Credit memos held back because REVMax could not be asked…", which names them, and the
  "N held for REVMax" count on "Credit memo fiscalisation finished". To find them in the database and
  see REVMax's own error, run `scripts/Check-RevmaxHeldCreditNotes.ps1` on the API box (it runs the
  `.sql` beside it read-only and reads the API logs); to test REVMax from the API
  server, run `scripts/Test-RevmaxReachable.ps1`.

- **REVMax is retired: the API no longer calls it.** The shipped appsettings.json sets `Revmax:Enabled`
  to false. REVMax has not answered since 2026-11-30, and in December 2026 Kefalos asked ZIMRA to
  deregister its device, 22862, with eight older devices. The platform's devices, 46668–46670, are not
  affected. The cut-over runbook had this step due before the licence ended on 21 Nov 2026.
  - REVMax is never called: not before filing, not by status reads, the receipt pickup or the
    fiscalisation console. A call to it could wait out the 5 s connect timeout before failing.
  - A document dated on or before `Revmax:LastFilingDate` (2026-09-30) is still held back
    (`REVMAX_HISTORY_UNAVAILABLE`), now without asking, and a till sale created by then is left
    unsigned. REVMax may hold either, and the platform cannot tell, so filing them could sign a second
    receipt. Until now this guard lapsed when REVMax was switched off. It now stays while
    `Revmax:LastFilingDate` is set.
  - A credit note against an invoice REVMax filed goes to the platform, which refuses it (RCPT032) and
    raises an incident. Before, it was held back to wait for REVMax, which can no longer credit
    anything.
  - There is no rollback to REVMax. With REVMax off, the REVMax provider answers every document
    "skipped" with success, and that is recorded as handled. So an unset `Fiscalisation:Provider` now
    means the platform, not REVMax, and `scripts/Set-FiscalProviderOverride.ps1 -Provider Revmax`
    refuses.
  - A slot whose web.config sets `Revmax__Enabled` overrides this. `scripts/Check-PlatformCutover.ps1`
    lists each slot's `Revmax__` settings.

- **A credit note the fiscalisation console refuses says why, and names who raised it.** Creating a credit note
  (`POST /api/CreditNote` and `POST /api/CreditNote/from-invoice/{invoiceId}`) answers with two new fields, `fiscalisationRefusal` (the console's
  plain sentence for the person, e.g. "The note credits more than is left on its invoice. Reduce the note to 265.65
  or less...") and `fiscalisationErrorCode` (`RCPT035`); both are null when it was fiscalised. The Create credit
  note page and the Invoices modal show the sentence instead of "created successfully", and an approval Add's message
  uses it in place of the console's detail. Credit notes created or added here now name their ShopInventory user to
  the console, which showed SAP user "Software" for all of them. Operators: the credit memo sweep no longer resends
  a memo the console refused for a ZIMRA rule no retry can satisfy (RCPT015, 029, 033-036, 042); its Exception
  Center incident is raised on the first refusal, not the third attempt.

- **New: transfers SAP approved and nobody added can be added from the Web** (`/inventory-transfers/sap-approvals`,
  "SAP-Held Transfers" under Transfers). Inventory transfers keyed in the B1 client and approved by SAP's
  own approval templates sat as drafts until somebody added them in B1: on 9 Nov 2026, 519 approved
  transfer drafts dated back to January 2024 had never been added. Three endpoints back the page, for
  the roles that convert a transfer request (`Admin,StockController,WashBay,DepotController,ShopStock`):
  `GET /api/sap-transfer-approvals` (open, approved drafts; `page`, `pageSize`, `beforeDocEntry`,
  `warehouse`), `GET /api/sap-transfer-approvals/{draftEntry}` (lines with their batch picks, the
  approvals, the transfer request it was copied from) and `POST /api/sap-transfer-approvals/{draftEntry}/add`.
  A depot controller or a shop's stock user sees and adds only the transfers leaving the warehouses on
  its account, as for a conversion. The add is made once per draft whoever clicks; it is refused, in
  words, for a batch-managed line with no batch picked, for a draft whose transfer request was already
  converted here, and for units a till has sold that SAP has not invoiced. A transfer request the draft
  was copied from is closed afterwards. Deciding stays in the B1 client. **The add itself has not yet
  been run against SAP** — see `docs/sap-transfer-approvals.md` for what to record on the first run.

- **A transfer request now waits for the owner of each warehouse it delivers to before it posts.**
  Every transfer request's approval gains a stage, `Receiving warehouse owner`, after whatever its
  template routes it to. Someone assigned to each destination warehouse, holding one of its roles
  (stock officer, depot controller, shop stock, wash bay, dispatch, production or distribution
  officer), approves for that warehouse; an administrator can approve for any. Three cases skip it:
  - **vans** (`VAN` + digits), so a rep's van stock request is unchanged;
  - **a warehouse the requester runs**: their request counts as its approval, and the drawer marks it
    "requester's own";
  - **an owner who approves another stage of the request**: that approval counts for their
    warehouses too. Without this, a stock officer's request into a depot would ask the depot's
    controller twice, once as `Depot Acceptance` and once as the owner.

  Applies to approvals opened from now on: requests the app raises, and SAP-raised requests on their
  first conversion. Requests already awaiting approval keep their stages until they are changed and
  reopened. To switch it off, or change who holds it, deactivate or edit the stage on the Approval
  Process page; it is re-seeded only if deleted.

  To let the factory officers answer requests into their warehouses, `DispatchOfficer`,
  `ProductionOfficer` and `DistributionOfficer` can now open `/inventory-transfers`, read only apart
  from that stage, and call `POST /api/approval-process/transfer-requests/{docEntry}/decision`. Posting
  still refuses them (`403 InventoryTransfer.TransferRequestConverterRoleRequired`), and so does
  closing a request that has no approval. A depot controller who holds a pending stage can now turn
  a request down even when they do not run its source warehouse; approving never asked about the
  source. Approval progress per warehouse carries a new field, `consentedByRequester`.

- **The wash bay now adds the SAP credit memos it approves, and its queue opens.** Every `WashBay`
  account holds `creditnotes.add_approved` as well as `creditnotes.approve`, and `/credit-notes/approvals`
  offers it "Add credit note", which posts the credit note to SAP and fiscalises it. Both stay limited to
  the requests at the SAP stages `CreditNoteApprovals:RoleStageScopes` names for the role:
  `POST /api/credit-note-approvals/{code}/add` now answers `403` `CreditNoteApproval.OutsideStageScope` for
  any other request, as the decision already did, and the add result carries the new field `stageCode`.
  The shipped stage is now `Factory Washbay` (production stage 44, template #89 "Washbay Credit Notes").
  It was `Wash Bay Approvals`, which production does not have, so the wash bay's page had been answering
  `CreditNoteApproval.StageScopeUnresolved`. A server that overrides this setting needs the same change.
  Administrators are unaffected.

- **A customer statement stops waiting for a SAP read after 30 seconds and tries it once more**
  (`GET /api/statement/{cardCode}`, and the PDF at `/api/statement/generate/{cardCode}`). Each read used
  to wait out the SAP client's five minutes, the same five minutes the portal waits, so one stuck read
  cost the customer the whole statement: 4 of 12 builds in early November 2026. Now:
  - if the opening balance or ledger read still gets no answer, the statement answers `400`
    `Statement.SapNotAnswering`, "Our accounting system didn't answer in time…", in about a minute;
  - if the aging read gets no answer, the statement is returned with the new field
    `agingAvailable: false` and empty aging buckets. The portal and the PDF then say aging could not be
    loaded rather than printing `0.00` outstanding, and that statement is not kept in the 5-minute
    cache. `agingAvailable` is `true` in every other case, including a customer with nothing open.

  The limits are `SAP:StatementSqlRequestTimeoutSeconds` (30) and `SAP:StatementSqlMaxAttempts` (2). A read
  running out of its budget is not counted towards the SAP circuit breaker. Each retry is logged as
  `Statement leg … got no answer from SAP within 30s (attempt 1 of 2); retrying`, and
  `scripts/Measure-StatementBuildTimes.ps1` counts them.

- **New: customers can view and download their credit notes in the portal** (`/customer-portal/credit-notes`,
  under Invoices in the portal's menu). Two endpoints back it, both `invoices.view`:
  `GET /api/CreditNote/customers?cardCodes=…&fromDate=…&toDate=…` (a year at most, read from SAP with the
  lines, in each note's own currency, with how much is applied and the credited invoice) and
  `GET /api/CreditNote/{docEntry}/pdf`, the memo on the invoice's A4 sheet titled **Credit Note** with its
  fiscal block. With `cardCode` the PDF answers `404` for a memo on another account. A fiscal receipt is
  printed or linked only when the fiscal log ties it to the memo's own account, since a DocNum alone can
  name another customer's memo after SAP's September renumbering. Every SAP credit memo read now also
  selects `PaidToDate` and `CancelStatus`.

- **New: a daily trading cut-off, off until an admin turns it on** (Web → Settings → Trading Cut-off,
  `GET`/`PUT /api/trading-cutoff`). Per channel — shops, vending, vans — a time (CAT) from which no new
  transaction is taken until midnight, with per-account exceptions: never cut off, or an own time. Once a
  channel is closed, `POST /api/DesktopIntegration/sales`, `POST /api/vansales/order`,
  `POST /api/vansales/order/with-batches`, `POST /api/vansales/sales-order` and
  `POST /api/vansales/order/convert-to-invoice` answer `400` `TradingCutoff.Closed`, "Trading closed at
  17:00 today for …", with nothing reserved, signed or posted. A resend of a transaction already held, a
  van sale carrying a handset-signed receipt, and the offline upload `POST /api/vansales/sales` are never
  refused. The till and the van handset already show a 400's reason as written.

- **A sales order is converted to an invoice once, whatever reference it arrives under.**
  `POST /api/vansales/order/convert-to-invoice` (and the desktop conversion it shares a handler with) was
  idempotent per reference only, so a second attempt under a new reference — a handset that retired its
  first one after an answer it could not read — could sign a second receipt and queue a second invoice
  for one order while the first was still running. It is now a `409`:
  `DesktopIntegration.SalesOrderConversionInProgressElsewhere` ("already in progress") while the other
  attempt runs, `DesktopIntegration.SalesOrderAlreadyConverted` ("already been converted") once it has
  queued. The handset already reads those phrases as "not confirmed" and "invoiced".

- **New: `GET /api/vansales/sales-order/{vanOrder}`** answers whether a van sales order whose reply was
  lost actually landed, the sales-order twin of `GET /api/vansales/sale/{vanOrder}`. Always `200`;
  `found: false` for an order that is not there or is not the caller's to see.

- **The invoice fiscalisation retry takes only invoices this app posted.** The retry job also took any
  SAP invoice whose last Fiscalise press had failed, so a document raised in SAP that someone had once
  tried was later filed with nobody present: export reserve invoice 793468 was filed at 19:04 on
  2026-10-18, minutes after the job was deployed. Now an invoice is retried only if
  `InvoiceFiscalizationBackgroundService` fiscalised it (`SourceSystem = InvoiceFiscalisation`), and never
  once a person's failed press (`InvoiceFiscalisationManual`) is its latest row. A press that failed is
  repeated by a person, on the console or the invoice list.

- **SAP invoices whose fiscalisation failed are filed again on a schedule.** Until now an invoice this
  app posts to SAP was fiscalised once, straight after it was created; one that failed then (ZIMRA
  unreachable on 2026-10-17 and -18) stayed owed until someone pressed Fiscalise on the fiscalisation
  console. The new `invoice-fiscalisation-retry` job (every 2 minutes, `InvoiceFiscalisationRetry`
  section, on by default) sends each one again through that same Fiscalise route, so its refusals still
  hold: reposted, consolidated, filed as a till sale or posted before its sale's receipt. Each invoice
  waits 2, 4, 8 ... up to 60 minutes between attempts, for 7 days after it first failed. A pass stops at
  the first failure, so an outage costs the device one request per pass. An invoice whose outcome was
  never established is never sent again; it stays on the console for a person. Its attempts are recorded
  under `SourceSystem = InvoiceFiscalisationRetry`. A reconciliation result from the manual route is now
  recorded with the "Unresolved: " marker, so the console no longer offers Fiscalise on it after a reload.

- **SAP invoices of sales posted before their receipt are updated once the sale is signed.** A till or
  vending sale an Admin posted with *Post without receipt* now has its SAP invoice PATCHed after it
  fiscalises: `U_Fiscal_Code` and `U_Fiscal_Url` (per `Fiscalisation:Udf`) are filled, and
  "FISCAL RECEIPT PENDING - …" in its remarks is replaced by the receipt. It runs after each
  desktop sale posting pass. Sales already signed when this deploys are updated on the first pass.
  An invoice whose DocNum does not match the sale, or that already holds a different fiscal code,
  is left alone and the reason is stored in `DesktopSales.SapReceiptWriteError`.

- **`scripts\Stop-OpenWA.ps1` stops only its own folder's gateway.** It ends the node, Chrome and
  runner of one `OpenWA` folder (beside the script, or `-OpenWARoot`) and leaves a gateway run from
  any other folder alone; before, it ended every OpenWA gateway on the machine. `Run-OpenWA.ps1` and
  `Start-OpenWA.ps1` now start node as `node <OpenWA>\dist\main.js` (absolute) so the command line
  names the folder, and refuse to start only when their own folder's gateway is running. A
  `.\dist\main.js` node that no runner started still counts as every folder's.
- **`POST /api/DesktopIntegration/webhook/transfer-event` takes SAP cancellations.** A negative
  `Quantity` is now applied as the reverse movement (stock back from `DestinationWarehouse` to
  `SourceWarehouse`) instead of being refused with a 400; only zero is refused. SAP books a cancelled
  transfer as a new document with the same warehouses and negated quantities, and those lines were
  being dropped. The `transfer-listener` health check also stops reporting Degraded for refusals
  that all fall in an earlier ledger day.
- **The van sign-in reply says where the password stands.** `POST /api/vansales/auth/login` and
  `/refresh` now carry `password_change_required`, `password_change_reason`, `password_expires_at`,
  `password_expires_in_days` and `password_expiring_soon` — the five members `/api/Auth/login` has
  carried since the password policy, in the handset's snake_case. Additions only; a handset that
  does not read them is unaffected.
- **The Shop & Vending sales reports say what was credited back.** The day card on /desktop-sales,
  the sales analysis, the management report and its item drill-down, and the business review totalled
  each sale at what it was rung up for even after the office had credited it, so a credited sale read
  as takings. Each now shows what was sold, what was credited back and the net — on screen, in its
  workbook, in the review's PDF and email, and in the nightly end-of-day email. Nothing sold is
  reduced: takings, quantities, rankings, shares, the comparison with the period before and SAP's
  margin are what was rung up, and the credited figures stand beside them so a credited sale reads as
  a correction rather than a smaller sale. A credit counts on the day of the sale it reverses, not the
  day it was raised, and only once it gave something back (a till credit ZIMRA accepted, a SAP memo
  not cancelled) — the till's and the van handset's rule.
  - **Response additions** (nothing removed or renamed). `end-of-day/report`: `totalCreditedAmount`,
    `totalNetOfCredits`, `creditedSalesCount`, `fullyCreditedSalesCount`; `creditedAmount` and
    `netOfCredits` on each business partner; `creditedAmount` and `creditNoteNumbers` on each sale.
    `sales/analysis`: `creditsCounted` (false on `api/van-sales/sales-analysis`, which shares the
    shape and does not read credits); `creditedAmount` and `netOfCredits` on each currency and on every
    tender, day, hour and breakdown row, with `creditedSalesCount`, `fullyCreditedSalesCount` and
    `creditedQuantity` on the currency; `creditedQuantity`, `creditedNetAmount`,
    `quantityAfterCredits` and `netAmountAfterCredits` on each best seller, and the first two on each
    business. `sales/management-report`: the same on the summary, each day, each breakdown row, each
    item, item group and matrix cell; `sales/management-report/item`: the item figures on its summary,
    days and rows. `sales/review`: the headline, shop, best-seller and large-sale rows, the large
    sales with `creditNoteNumbers` and `isFullyCredited`, and a `credits` finding. `netAmount` still
    means before VAT; the net of credits is `netOfCredits` (tax-inclusive, like `totalAmount`) or, for
    an item, `netAmountAfterCredits` (before VAT, like its `netAmount`).
  - An item's credited value is what the credited units were sold for on its own line, before VAT,
    so it nets against the item's value; a sale's credited amount is VAT-inclusive and nets against
    its total. A credit whose plan names no line still comes off the sale's money and off no item.
  - The review no longer asks for a customer account behind a large walk-in sale that was credited
    back in full: it was reversed, not bought.
  - /desktop-sales rows now carry the credited amount the API already sent (the Web's copy of the
    sale did not have it) and mark a credited sale under its total; the drawer marks credited lines.
    The /vending list marks credited settlements the same way.

- **Staff passwords are held to the company password policy, on every route that sets one.** A new
  password must be at least 8 characters, must not be a common one (`Password123`, `Welcome2026`,
  `12345678`, the company's own name), must not contain the account's name, username, email address
  or phone number, and cannot be one of the account's last five. A refusal is a 400 with each broken
  rule as a sentence in `detail`. This applies to creating an account, an administrator's reset,
  self-service change, the emailed reset link and the van app's change-password screen; before, each
  had rules of its own and three had none. The same three content rules now apply to portal customer
  passwords and to the passwords operators set for shops on the ordering app. See
  `docs/password-policy.md`.
  - **Passwords are renewed every three months.** Every existing account is given the full three
    months from the day this deploys. Sign-in and token-refresh replies carry
    `passwordChangeRequired`, `passwordChangeReason`, `passwordExpiresAt`, `passwordExpiresInDays`
    and `passwordExpiringSoon`. The portal reminds from 14 days out and, once a change is owed,
    opens nothing but Security until the password is changed. The tills and handsets ignore the new
    members and are unaffected until they read them or `Security:PasswordPolicy:EnforceOnApiClients`
    is turned on; accounts with the `ApiUser` role never expire.
  - **A password set by an administrator works once.** The account's holder is asked to choose
    their own at the next portal sign-in, and an administrator's reset now signs the account out on
    every device, which it did not before.
  - **New:** `POST /api/User/{id}/require-password-change` (User Management › Require Password
    Change) signs an account out everywhere and makes its holder choose a new password, for one
    that may be known to the wrong person. `POST /api/Auth/change-password` is the route the
    merchandiser app's change-password screen has always posted to; it did not exist, so that screen
    could not change a password.

- **A van or merchandiser order is answered before SAP is asked anything.** `POST
  /api/vansales/sales-order` and the merchandiser's mobile order used to read each line's sales unit
  from SAP, and the account's name when the order carried only its code, before storing the order;
  the rep waited on that read. Both are now filled in by the post-save queue, normally within ten
  seconds. Until then the order shows on Mobile Orders with no unit on those lines and, where the
  handset sent no shop name, the card code where the name goes. A fractional quantity whose unit
  nothing local knows is still checked against SAP before the order is stored, and refused as before
  if the unit is not KG. Orders raised on the web are unchanged.
  - `uom_code` on a van sales order line is now stored with the line. The order cart does not send
    one today.
  - Two log lines carry timings to read beside the handset's own: `Van sales order {VanOrder} answered
    in N ms` and `Created sales order ... in N ms (M ms validating the request)`.
    `scripts/Check-VanOrderResponseTime.ps1` (read-only, run on the API box) sets them and IIS's
    request durations beside one order's timeline.

- **A credit memo against a van, shop or vending invoice is posted on the invoice's date.** Its SAP
  posting date (`DocDate`) is the day SAP holds the invoice under, not the day the credit was raised,
  so a return keyed later lands in the trading day of the sale it reverses. The document date
  (`TaxDate`) and due date stay the day the credit was raised, and the ZIMRA credit receipt is dated
  as before. This applies to credits from the Shop & Vending Sales, Vending and Van Sales pages, and
  to the same invoices credited or cancelled from Invoices; every other credit note still posts
  today. Memos already in SAP are not re-dated.
  - If the invoice's posting period is locked in SAP, SAP refuses the memo. It shows as failed with
    SAP's message on the credit notes page and posts on **Retry SAP** once the period is open; it is
    not re-dated to today.

- **Desktop Sales is now called Shop & Vending Sales in the portal.** The sidebar reads Shop & Vending
  Sales, Shop & Vending Analysis and Shop & Vending Review, and the page titles, headings, Settings
  labels, Excel workbooks, the review PDF and the review email follow. Downloads are named
  `Shop_Vending_Sales_…` where they were `Desktop_Sales_…`, and the workbook's sheet is
  `Shop & Vending Sales`. The notification for a failed receipt is titled `Sale Not Fiscalized: …`.
  Nothing an integration calls has moved: the page addresses (`/desktop-sales`,
  `/reports/desktop-sales`), every `/api/DesktopIntegration/…` route, the audit actions and the
  remarks on SAP invoices are as they were.

- **Desktop Credit Notes is now Shop & Vending Credit Notes, and van credits have left it.** The
  sidebar shortens it to Shop & Vending Credits. Only the name and what it lists change; the address
  is still `/desktop-credit-notes`.
  - `GET /api/DesktopIntegration/credit-notes` with no `sourceSystem` leaves out credits against van
    sales, by either van source. Its counts, totals and warehouse list follow. Naming a van source
    still reads them.
  - Van credits are on Van Sales → Credit Notes, which now also lists a credit against an online van
    sale that SAP has not taken. Its drawer has **Retry SAP** for a memo SAP refused and **Mark
    raised** for one raised by hand (Admin, Manager), the two actions the old page offered.
    `GET /api/van-sales/credit-notes` rows gain `creditId` and `creditSapStatus` for them.

- **Desktop Transactions is now SAP Queue.** The page is the same queue of invoices, transfers and
  stock reservations SAP has not taken, from the tills, vending and the van app; the address is still
  `/desktop-transactions`.

- **Shop & Vending Sales no longer shows van sales. They are under Van Sales only.** Both van sources are
  left out together, the offline uploads (`KefalosVanSales`) and the receipts of online sales
  (`KefalosVanSalesOnline`). This changes five answers when no `sourceSystem` is named, and the
  portal pages drawn from them:
  - `GET /api/DesktopIntegration/sales/analysis` (Sales breakdown) reads shop tills and vending. It
    used to add both van sources. Takings and every breakdown fall by those sales.
  - `GET /api/DesktopIntegration/sales/management-report` and `…/management-report/item`
    (Management sales report) used to count the vans' offline sales as a channel. The page's
    channel filter no longer offers "Van sales".
  - `GET /api/DesktopIntegration/sales/review` and `…/review/pdf` (Business review, and the emailed
    review) have no "Van sales" section.
  - `GET /api/DesktopIntegration/sales` (the sales list) used to list the vans' offline sales.
    Its source facet no longer carries a van chip, and `unfilteredCount` no longer counts them.
  - `GET /api/DesktopIntegration/end-of-day/report`, which heads that list and is emailed after the
    18:00 consolidation, no longer counts the vans' offline sales. A day on which only vans sold now
    answers 404, as a day with no sales does.

  Naming `sourceSystem=KefalosVanSales` or `KefalosVanSalesOnline` still reads that source on the
  first four. Operators: van takings are on Van Sales → Sales Breakdown, and a van sale is found,
  posted to SAP, re-fiscalised and credited from Van Sales → Invoices.

- **Products are analysed one line of business at a time.** Shops, vending and vans sell different
  ranges, so no answer ranks, shares or totals an item of one against another's. A client that read
  these lists as one ranking must now read them by `business`:
  - `GET /api/DesktopIntegration/sales/analysis`: each `topItems` row gains `business` (`shops`,
    `vending` or `vans`). The list is the 25 best sellers of each business, one business after
    another, where it was the 25 best across all of them; `shareOfNetPercent` is of that business's
    lines. New `itemsByBusiness` states each business's item count, quantity and line value.
    `GET /api/van-sales/sales-analysis` answers the same shape with `vans`.
  - `GET /api/DesktopIntegration/sales/management-report`: `byItem`, `byItemGroup`,
    `itemDepotMatrix` and `itemPartnerMatrix` rows gain `business`. An item shops and vending both
    sell is two rows, each with its own share, previous period, price and SAP margin. Totals of
    `byItem` across businesses still add to the report's line value.
  - `GET /api/DesktopIntegration/sales/management-report/item` takes `business`, and reads that
    business's sales of the item alone.

  On the portal, Best sellers on the Sales breakdown and Products on the Management sales report
  show Shops or Vending, never both, and their Excel sheets carry a Channel column.

- **Six portal pages left open for more than an hour now act as the signed-in user, not as the
  portal's API key.** SAP Queue, Shop & Vending Sales, Local Stock, Live Transactions, Sync Status
  and the Exception Center, and the notification bell on every page, renew the access token as they
  poll. They used to keep sending the expired one, and because those routes also accept the portal's
  key the API answered for the key. Operators may notice two things: an action a role is not allowed
  that "worked" from a page open for an hour is now refused, and the audit trail names the person
  rather than the key. `scripts/inventory_api_token_renewal.py` lists what still sends without
  renewing.

- **The API can ask SL Health what state SAP is in. It is off until configured.** Set `SlHealth:Url`
  and the `SlHealth__Token` environment variable (the token SL Health lists for ShopInventory) on the
  API to turn it on. With either empty nothing is asked and nothing below applies. Once on:
  - The staff banner says why SAP is unavailable when SL Health knows: a planned maintenance window
    and when it ends, a restart, a failing login. `GET /api/Sync/sap-availability` gains
    `explanation`, and `SapOutages` gains an `Explanation` column (a migration).
  - **An outage can be declared about a minute sooner.** One failed probe is enough when SL Health
    also advises that SAP is unavailable. Without that, it is three failed probes as before. Ending
    an outage is unchanged.
  - A new banner, "SAP is answering slowly", appears when SAP answers the API's ping but SL Health
    has found its logins or queries failing for two minutes. `sap-availability` gains `isSlow` and
    `slowSinceUtc`. Nothing is held back or refused because of it.
  - The `sap` check in `GET /api/health` gains `slHealthLevel`, `slHealthAdvice`, `slHealthReasons`
    and `slHealthExplanation` in its data. That route is anonymous, and SL Health's reasons can name a
    host and port of a dependency it could not reach.
  - SL Health's word alone never opens or ends an outage and never stops any posting. See
    `docs/operations/sap-outages.md`.

- **A van sale that cannot be stock-checked is refused in different words.** This is the
  `STOCK_NOT_COUNTED` refusal on `POST /api/vansales/order`, `order/with-batches` and
  `order/convert-to-invoice`, reached when SAP gives no stock figure for a van and the van has no
  opening stock here for the day.
  - The text no longer tells the rep to open Start the day or to sync. It says whether SAP was
    unavailable or left the stock read unanswered, and whether the morning stock read is still to come
    or did not finish. The four wordings are in `docs/operations/sap-outages.md`.
  - The summary in front of it is `Van stock could not be checked`, where it was `Insufficient stock
    available for reservation`.
  - It is given once for the van. It used to be repeated for every line of the sale.
  - A morning stock read that is still running or has failed no longer counts as the van's opening
    stock. Such a van was refused line by line as holding none of each item; it now gets this refusal.
    `GET /api/vansales/stock/position` answers `counted: false` for it, where it answered `counted:
    true` with no lines.
  - Operators: a rep told "this morning's 07:00 stock read has not finished for van …" needs the stock
    fetch run for that van. Nothing retries a van's read during the day.

- **Sending documents on WhatsApp needs no set-up, and automatic sending is on.** Operators should
  know what changes on the deploy:
  - With no session saved, the sender takes the gateway's ready session on its next pass and saves
    it: the one named `customer-documents` (`CustomerDocuments:PreferredSessionName`) when several are
    ready, otherwise the only ready one. **If only one number is paired, customer invoices go from
    that number**, whatever it is called. `/whatsapp-deliveries` shows it, changed by *Chosen
    automatically*, and it can be changed there. Several ready with none carrying the name are left to
    a person.
  - **Automatic sending is on unless it was saved off.** Numbers marked for automatic invoices start
    receiving new invoices, inside the window and under the automatic cap. A switch someone saved off
    stays off.
  - `PUT /api/customer-document-deliveries/settings`: a blank `whatsAppSessionId` now means "choose
    automatically"; it used to stop all sending. Stopping is `stopSending: true`, the *None — stop all
    sending* row of the picker. `status` gains `sendingStopped`, `automaticSessionName` and
    `severalSessionsReady`.
  - A send is refused with `CustomerDocuments.SessionNotConfigured` only when the gateway has no
    ready session or several unnamed ones, and with the new `CustomerDocuments.SendingStopped` while
    sending is stopped.

- **A sale filed as a 48 mm receipt is sent as a till slip, not an A4 invoice.** The file is
  `Kefalos-Receipt-{number}.pdf` (`CustomerDocuments:ReceiptFileNameTemplate`), one narrow page laid
  out as the van printer's fiscal receipt. This follows the partner's document type on Settings →
  Fiscalisation, for till, vending and van sales only; every other invoice is the A4 PDF as before.
  `preview` answers with whichever would be sent.

- **`POST /api/vansales/sale/{vanOrder}/whatsapp` saves the number and can be called without one.**
  - With no `phone` it sends to the number saved on the shop and marked for automatic invoices, and
    answers `200` with `needs_number: true` when there is none. It used to answer `400`.
  - A `phone` given with `consent` is now saved on the route customer, marked for automatic
    invoices; it used to be kept on that send only. The answer gains `saved`, `needs_number` and
    `recipients`.
  - Typed numbers are capped per rep per day as before; sends to a saved number are not counted.
  - Needs the van app release that asks after every sale. An older handset keeps working: it always
    sends a number.

- **The number invoices are sent from can no longer be given as a customer's.** Typed at the van
  (`POST /api/vansales/sale/{vanOrder}/whatsapp`), in the invoice's Send dialog
  (`POST /api/customer-document-deliveries/invoices/{docEntry}`) or when saving a number on a customer
  (`POST /api/customer-whatsapp-contacts`), it is now a `400` `CustomerDocuments.SendingNumberGiven`
  and nothing is queued or saved. It used to be accepted and saved on the shop, so that invoice and
  every one after it went to the office's own number instead of the customer — and the one time it
  happened the gateway answered `500`. It arrives the way the other refusals on these routes do (`ConsentRequired`,
  `NumberOptedOut`), so no client needs changing; the handset shows the sentence as it is. A number
  saved before this is not removed — its next send is listed on WhatsApp Deliveries as failed, with
  the reason, and the number wants replacing on the customer.

- **A number typed in the invoice's Send dialog is kept by default.** *Save it on the customer* and
  *Send the customer's future invoices to it automatically* are ticked when the dialog opens. With
  `saveAsContact` on a selling account's invoice the API now sends to the number without saving it,
  where it used to refuse with `CustomerDocuments.SellingAccountNotAllowed`.

- **The Item Volume report shows items one trade channel at a time.** A partner's channel is SAP's
  `OCRD.U_Channel` (Shops, General Trade, Vending and so on). Where the partners picked sell through
  more than one, the Item volume view shows one channel's items with a switch between them, and no
  longer adds an item across channels. `Shop` and `Shops` are read as one channel, and partners with
  no channel are a group of their own. A run of partners in a single channel looks as it did, and
  Customer revenue is unchanged.
  - `GET /api/Report/item-volume-sales` gains `channel` on each account and `channelsRead` on the
    report. Each run makes one more short SAP read per twenty partners.
  - If SAP cannot be asked for the channels the report still runs, `channelsRead` is false, and the
    page says the items are every partner added together.
  - The exported workbook is the channel on screen, and is titled with it.

- **Every SAP request now goes to the Service Layer node that holds its session.** The API sends the
  `ROUTEID` cookie SAP's load balancer sets at login beside `B1SESSION`, as SAP documents. Without it
  the balancer spread one session over all four of KFLDB's nodes, and a node given a session it did not
  create logs it in again before answering. That is the leading explanation for a sharp 6.0 to 6.75 s
  band in about 4,600 handler runs over two weeks, and for the SAP availability probe's 6.2 s p95.
  New setting `SAP:PinSessionToNode` (default `true`). Each slot now sends all its SAP work to one
  node: the one its login landed on, or the one the balancer moves it to if that node stops
  answering. The log says which (`SAP login landed on Service Layer node .node2`). If SAP slot waits
  rise afterwards, set it to `false` to go back to the old spreading.

### Removed

- **REVMax's code is gone, and with it four routes and two settings.** REVMax (device 22862) has been
  retired since December 2026 (`Revmax:Enabled` false), so none of this was reachable except as a refusal.
  `GET /api/revmax/invoices/{invoiceNumber}`, `POST /api/revmax/transact-m-ext` (both answered
  `Revmax.Disabled`) and `GET /api/Invoice/by-docnum/{docNum}/revmax-credit-reference` (answered
  `RevmaxCredit.RevmaxDisabled`) now answer 404, as does `GET /api/fiscalisation-console/revmax`, which
  read this system's own history of REVMax filings and said the device was not asked. The Web's
  fiscalisation console loses its Compliance evidence tab, which showed that history. `Fiscalisation:Provider` and every `Revmax:` key but
  `LastFilingDate` are ignored; the platform is the only fiscal device. Documents dated on or before
  `Revmax:LastFilingDate` are still held back with `REVMAX_HISTORY_UNAVAILABLE`, as before. Item tax group
  sync now reads `Fiscalisation:TaxIdMappings`/`DefaultTaxId` instead of REVMax's. `scripts/RevmaxProbe`,
  `scripts/Test-RevmaxReachable.ps1`, `scripts/correct_till_fiscal_fields.py` and `scripts/vat_master_audit.py`,
  which called REVMax, are removed.

- **`SAP:SwipeTransferAccount` and `SAP:SwipeCreditCardCode` are gone, and so is the deploy's warning
  about them.** Nothing had read either setting since the daily payment moved to a G/L mapping per
  business partner (2026-09-19). A swipe reaches SAP as transfer money in the partner's
  `ElectronicAccount`, set on the G/L accounts tab of /reports/desktop-sales/payments. Each deploy was
  still logging "SAP__SwipeTransferAccount is not configured, so card swipes stay Unmapped" when nothing
  was unsettled. `Update-Production.ps1` no longer takes `-SapSwipeTransferAccount` or reads
  `SHOPINVENTORY_SAP_SWIPE_TRANSFER_ACCOUNT`, and the deploy workflow no longer reads the
  `SAP_SWIPE_TRANSFER_ACCOUNT` repo variable. Where a slot's web.config still holds
  `SAP__SwipeTransferAccount`, the API ignores it.

### Fixed

- **Converting a transfer request or approving a pending transfer no longer stops for about 50 s the
  first time a warehouse and item family meet.** Before a transfer posts, the API reads from SAP the
  batches its items hold in the source warehouse, one read per item-code family (`CHE`, `NRI`, …). That
  read ran a SAP stored query (`SQLQueries`) whose code and text named the warehouse and the family, so
  the first read of each new warehouse and family pair created a stored query first, and creating one
  takes 47–50 s on this SAP server. From 30 Nov to 7 Dec 2026, that wait was most of every transfer
  conversion (`ConvertTransferRequestCommand`) or pending-transfer approval (`DecidePendingTransferCommand`)
  that took over 50 s: eight of 49, the longest 79 s. The same read takes 0.1 s once its query exists,
  but there are thousands of possible pairs. Warehouse and family are now bound as parameters of one
  stored query, `WHS_BATCHES_PREFIX_V1`, so only the first read after the deploy creates anything. The
  same read serves stock validation before invoices and transfers post, and the stock ledger divergence
  job. The stored queries the old read created stay in SAP, unused.
  - Its timings show under `WHS_BATCHES_PREFIX_V1` on `/call-timings`, about 0.1 s a read expected. A
    bound prefix across a join has been slow on HANA before (see `MerchandiserItemSql`), so if these
    reads take seconds, revert this change.

- **SAP credit notes are fiscalised again, and adding one no longer waits 5 s on REVMax.** The fiscal
  document built from a SAP credit note (`MappingExtensions.ToFiscalDocument`) left out the credit
  note's date. Without one, fiscalisation assumed REVMax might already hold the credit note and asked it
  first, as it does for anything dated on or before `Revmax:LastFilingDate`. REVMax has not answered
  since 2026-11-30, so each lookup timed out after 5 s and the credit note was then held back unfiled
  (`REVMAX_HISTORY_UNAVAILABLE`). In the API logs for 30 Nov to 6 Dec, 165 credit notes added from the
  approval queue (`POST /api/credit-note-approvals/{code}/add`) were held back this way. A credit note
  dated after the last filing day now skips that lookup, as invoices already did. It is filed on the
  platform, or on REVMax when the invoice it credits is there; REVMax's own filing path checks what it
  holds first, so it cannot file one twice. A credit note dated on or before the last filing day is
  still asked about first. This covers the approval-queue add, credit notes raised through
  `CreditNoteService.CreateAsync`, and the scheduled credit memo sweep. The add's fiscalise step took
  1.1 s at the median before the outage, and 5.0 s during it.
  - Credit notes already held back are not refiled by the deploy itself. The scheduled credit memo
    sweep (`CreditNoteFiscalisation`) retries memos with no fiscal receipt dated within its last
    `LookbackDays` (14). Older ones have to be fiscalised from the console.

- **SAP approval decisions name the person who decided, not the integration key.** A credit memo or
  transfer approved or rejected in ShopInventory is recorded in SAP against ShopInventory's own SAP user,
  so the decision remark is the only place SAP keeps a person's name. That remark read "Approved in
  ShopInventory by MainIntegration" for every decision taken on the Web (for example approval requests
  97300, 97400, 98500 and 99580 in November 2026), because the Web's integration key rides ahead of the
  user's token and the API took the request's name. It now names the signed-in person's username, read
  from their account: "Approved in ShopInventory by tmoyo: …". The same name now goes into the fiscal
  record and audit text of an approved credit note or transfer added from the queue. A call carrying the
  key alone is still refused with 401, and anything that has to name such a caller says "an integration
  key". Nothing in SAP changes. Decisions already recorded keep their old remark; ShopInventory's audit
  log has the person for each one (actions `ApproveSapCreditNote`, `RejectSapCreditNote`,
  `ApproveSapTransfer` and `RejectSapTransfer`, entity id the approval request code).

- **Other records the Web writes name the person, not the integration key.** The same mistake signed
  these "MainIntegration": the Exception Center's *seen by* and *assigned to* (so its *Mine* filter never
  matched an item someone took on the Web), `UpdatedBy` on merchandiser product assignments and report
  product groups, `ChangedBy` on the till custom-posting-date switch, and the audit text of transfer
  request conversions, monitored-warehouse changes, and the Shop & Vending review and sales performance
  email schedules and sends. Rows written before this deploy keep the key's name. An Exception Center
  item can no longer be taken by a call carrying the key alone; it answers `ExceptionCenter.AssignFailed`.

- **Cashiers get their "Invoice Created" and fiscalised notifications.** An invoice raised on the Web
  (`POST /api/Invoice`) targeted both at "MainIntegration", so they never showed in the cashier's bell or
  live feed. They are now targeted at the signed-in person, as is `CreatedByUsername` on the fiscal record
  of an invoice raised or fiscalised (`POST /api/Invoice/{docEntry}/fiscalize`) on the Web, and the uploader
  of a POD sent without `uploadedByUsername`. A till or integration calling with its key alone is still
  named by the key, as before. A token whose account is gone or disabled now names nobody, so that
  invoice sends no "Invoice Created" notification. Notifications created before this deploy stay
  targeted at "MainIntegration".

### Added

- **The till can see which lines of a sale were credited, and which credit notes put stock back.**
  Both are additions; nothing a client reads today has moved.
  - `GET /api/DesktopIntegration/sales` gains `creditedQuantity` and `creditedAmount` on each line,
    beside the `creditedAmount` and `creditNoteNumbers` the sale already carried. The line amount is
    tax-inclusive like the sale's, and so not on the basis of a till sale's `lineTotal`. A line nothing
    was credited against reads 0. A credit keyed in SAP by hand carries no quantity, so there it is
    worked out from the memo's money and the line's price; a credit whose lines cannot be read still
    counts in the sale's total and marks no line.
  - `GET /api/DesktopIntegration/stock/{warehouseCode}/credit-returns` (`fromDate`, `toDate`: ledger
    days, at most 92) lists the units credit notes put back on the stock ledger, one row per item of
    each credit, with the credit number, the sale it reverses and the time. It reads the movement
    journal, so a fiscalise-only credit — which returns nothing — is not listed.
  - The KefalosTill build that reads these shows sold, credited and net on its Sales and stock page,
    its daily report and their workbooks, and names a return as a credit note on Stock movements. A
    till on an older build ignores both; a newer till against an older platform shows the sale-level
    credit as it does today and says the returns are not listed.

- **Invoices can be sent to customers on WhatsApp.** The new routes are under
  `/api/customer-whatsapp-contacts` and `/api/customer-document-deliveries` (see API.md §40a). There
  are two new permissions, `invoices.send_whatsapp` and `customers.whatsapp.manage`; Cashier has both
  by default and Manager has neither. Operators should know four things:
  - The job `customer-document-delivery` is scheduled on every node, because
    `CustomerDocuments:Enabled` ships `true`.
  - It sends nothing until an administrator chooses a session on `/whatsapp-deliveries`. (No longer
    so: see *Sending documents on WhatsApp needs no set-up* above.)
  - Automatic sending ships off. (No longer so, as above.)
  - OpenWA on .9 refuses every invoice with `413` until it runs Ngonie69/OpenWA#2, which this
    repository's `OpenWA` pointer now includes. Update the submodule there and re-run
    `Install-OpenWAProduction.ps1` (see "Upgrading OpenWA" in `docs/operations/whatsapp-production.md`).

- **Invoices can go to customers on WhatsApp automatically.** A new clustered job,
  `customer-invoice-scan`, is scheduled on every node where `CustomerDocuments:Enabled` and
  `SAP:Enabled` are both on in appsettings.json, which they are. It only queues; nothing is sent while
  **Send new invoices automatically** is off on `/whatsapp-deliveries`, and it ships off. Its first
  pass records the newest SAP invoice and sends nothing, so switching automatic sending on never
  sends the history. `GET /api/customer-document-deliveries/status` gains `invoiceScanAtUtc` and
  `invoiceScanLastDocEntry`.

- **A van rep can send a sale's invoice to the customer's WhatsApp from the handset.** New route
  `POST /api/vansales/sale/{vanOrder}/whatsapp` (permission `invoices.create`, the one that makes the
  sale). The invoice goes once the office has posted the sale, naming the shop rather than the van.
  Needs the van app release that adds the button. Adds a migration that relaxes
  `CK_CustomerDocumentDeliveries_OneDocument` to `CK_CustomerDocumentDeliveries_HasDocument`.

- **Van invoices go to the shop's WhatsApp numbers.** The invoice scan now finds the shop behind a van
  invoice (by its sale reference) and sends it to the numbers saved on that route customer with
  automatic sending on, naming the shop. A manual send of a van invoice offers the shop's numbers and
  saves a typed one on the shop. `/van-sales/invoices` shows the WhatsApp panel in the drawer.
  `GET /api/van-sales/invoices` rows gain `routeCustomerId`. A number already sent an invoice, by any
  route, is no longer sent it automatically as well.

### Changed

- **`Install-OpenWAProduction.ps1` now upgrades as well as installs.** It used to build only when
  `dist\main.js` was missing and to leave a running gateway alone, so a re-run after a submodule
  update kept serving the old build. It now rebuilds when the OpenWA commit or `package-lock.json`
  changed and restarts the gateway onto the new build or `.env`, through the boot task.
  - It writes `API_BODY_LIMIT=16mb` into `OpenWA\.env`.
  - It sets `PUPPETEER_SKIP_DOWNLOAD` for `npm ci`. Current Puppeteer ignores the
    `PUPPETEER_SKIP_CHROMIUM_DOWNLOAD` it set before, so every reinstall tried to download a browser,
    and failed when that download did.
  - It waits up to 180s (`-StartTimeoutSeconds`) for a started gateway while its node process is alive,
    and fails at once when that process exits. The first upgrade on .9 (2026-10-08) threw at the old
    60s limit while the gateway was still starting, and skipped the boot-task and firewall steps.

- **REVMax is no longer asked about SAP documents dated after 30 September 2026.** `Revmax:LastFilingDate`
  ships as `2026-09-30`, the platform cut-over day; it was null, and production never overrode it, so
  every invoice fiscalised after posting and every SAP credit memo asked REVMax first and was held back
  with `REVMAX_HISTORY_UNAVAILABLE` whenever REVMax could not answer. Documents dated on or before the
  30th are still checked against REVMax. Till, vending and van sales never asked it. Relies on the REVMax
  vendor's B1 add-on being off on every workstation (confirmed 2026-10-06).
- **`GET /api/vansales/attendance/status` now answers `status: 1` with `has_open_checkins: false`
  when the rep is not on a call.** It used to answer `status: 0` with the message "No active check-in
  found to check out from." — the no-open-call case was matched by error type, and the lookup reports
  it as a validation error rather than NotFound. The handset reads a `0` as a failed read and falls
  back to its own table, so a rep with any stale or unsent check-in there was shown on site and the
  check-out was then refused with the same message. Other failures still answer `status: 0`.
- **A van sale resent after its reservation lapsed, with nothing signed, now goes through.** If a
  first attempt reserved the stock and died before the device was asked (the handset timing out, or
  an API restart), the reservation expired an hour later and every resend of the unchanged basket was
  refused with "Reservation … is Expired, so its stock is not held". The resend now sets the lapsed
  reservation aside, renaming its `ExternalReferenceId` to `<van order>~lapsed-<UTC time>` with the reason
  in `CancellationReason`, and reserves afresh through the normal stock check. A reservation with a
  receipt row, a queue entry or a SAP document is never set aside, and a Cancelled one is still
  refused.
- **A till, van or vending credit's SAP memo now carries the credit's DCN- number in
  `U_Van_saleorder`.** It still carries it in `NumAtCard` too. The fiscalisation platform links a credit
  it filed to SAP through `U_Van_saleorder`, so its Credit Note Tracking showed these memos as "Not in
  SAP yet" after they had posted. A memo based on an invoice used to hold the original sale's reference
  there, which SAP copies from the invoice; the DCN- number now replaces it, and nothing read the copy.
  Memos posted before this change need a one-time update. A memo raised by hand in SAP and marked
  raised on `/desktop-credit-notes` carries neither field.
- **Till credit notes work on sales the fiscalisation platform filed.** Since the switch on
  2026-09-30 these were refused with "REVMax does not hold this sale's receipt … Raise the credit note
  in SAP". The credit is now filed on the platform against the original receipt. REVMax still credits
  the sales it filed, and is asked only when the platform holds nothing. A platform sale whose lines no
  longer add up to its receipt total (a tax mapping changed since it was filed) is refused and still
  has to be credited in SAP. See `docs/desktop-credit-notes.md`.
- **Van sales CCR and PCR are measured per truck-day, and the PCR can no longer pass 100%.** This
  applies to the performance, coverage and compliance reports. Before this, a route printed a
  1,700% PCR: a whole period's buyers divided by one day's check-ins.
  - Two reps share each van account and take turns through the day. Their check-ins and sales are
    pooled per truck-day, each shop counts once, and the truck's plan and odometer are read once.
  - A shop that bought without a check-in counts as a call for the PCR. Only truck-days with
    check-ins count, on both sides of the rate.
  - Both reps' rows show the truck's rates. Their own visited and bought counts are unchanged.
  - On the routes table, a rep who sold without tapping Start Day now falls under the route their
    truck-mate opened, not under "No departure record". This moves takings between those rows.
  - The responses gain `pcrCalls` and `pcrProductiveCalls`. Compliance rows also gain `truckKey`,
    `truckPlannedCustomerCount`, `truckCustomersVisited` and `truckProductiveCalls`. The compliance
    summary's planned and visited totals now count each truck-day once.

- **Fiscalisation moves from REVMax to the in-house platform** (`Fiscalisation:Provider=Platform`),
  on the three live Online devices ZIMRA issued in September 2026. Everything new is filed at
  <https://fiscal.kefaloscheese.com/>. REVMax files nothing new, but it stays on (`Revmax:Enabled`) for
  what it already holds:
  - A SAP document dated on or before `Revmax:LastFilingDate` is checked on REVMax first, and REVMax's
    receipt is adopted if it has one.
  - Credit notes against REVMax invoices, and till credit notes on REVMax-filed sales, are still filed
    there.
  - Invoice status reads fall back to REVMax.

  A filing that REVMax cannot vouch for fails with the new error code `REVMAX_HISTORY_UNAVAILABLE` and
  is retried later, rather than risk a second receipt. Handsets with no fiscal device of their own now
  get the tax table with the platform's ids instead of an error. `Fiscalisation:TaxIdMappings` moves to
  the live FDMS ids: 515 standard-rated and 2 zero-rated. Merging this is the go-live. Follow
  `docs/operations/revmax-to-platform-cutover.md`.

- **Online van sales are no longer flagged "Never stamped" after the platform cut-over.** The server
  fiscalised each one, but the row was marked `Unstamped` because the code assumed every van signs for
  itself under the platform. It now marks a sale `Unstamped` only when the van's user holds a fiscal
  device of its own, and `Fiscalisation:RequireStampedVanSales` refuses only those handsets' unstamped
  sales. Rows written from the cut-over until this deploy keep the flag: run
  `scripts/Repair-OnlineVanSaleUnstampedFlags.ps1` on the API box (a dry run by default, `-Apply` to
  commit).

### Added

- **The van catalogue read (`GET /api/product/warehouse/{warehouseCode}/paged?vanSaleOnly=true`) now
  carries `quantityAwaitingSap` on every product**: units of the van's own sales that this server holds
  and SAP's figure on the same row does not reflect yet.

  That is uploaded offline sales not yet posted, online sales waiting on the invoice queue or being
  posted, and anything SAP took in the last three minutes, since the SAP figure the page is built from
  can be two minutes old. Zero, never absent, on a van read; null on every other read of the route,
  including the web's master-data cache. The van handset takes it off SAP's figure instead of every
  sale it made that day, which it had been taking off twice since van sales began posting within
  minutes (VAN004 on 2026-09-29 showed YOG008 at 1 against SAP's 6). Handsets built before it ignore it.

- **The warehouses the daily stock snapshot covers are now edited on the Local stock page**
  (Tracked warehouses, Admin only), through the new
  `PUT /api/DesktopIntegration/stock/monitored-warehouses`.

  The saved list lives in `SystemConfigs` (`DailyStock.MonitoredWarehouses`) and takes effect on
  every node at the next read: the 07:00 snapshot, transfer adjustments, the hourly SAP comparison,
  the negative-stock census and the listener health check all read it. **Once a list has been saved,
  `DailyStock:MonitoredWarehouses` in appsettings.json no longer decides** — it is the default until
  then, and the fallback if the saved row is empty or unreadable. `ReconcileWarehouses` is still
  configuration only. A warehouse added has no snapshot until the next fetch; the page offers to
  fetch just that one. TransferEventListener keeps its own compiled list, so transfers into a newly
  tracked warehouse only adjust it once the listener watches it too — /transfer-listener names any
  that it does not.

- **The van handset's invoice history (`POST /api/vansales/order/history`) now reports a per-sale
  invoice as fiscalised, with the sale's own receipt, and carries the sale number beside the SAP
  identity.**

  A van sale is signed on the handset under its own reference and reaches SAP afterwards, one
  invoice per sale, so nothing in the fiscal transaction log names its DocNum. The history read only
  that log, and every such invoice came back `fiscalized: 0` with no verification code, QR, fiscal
  day or device — "Fiscalised: No" on the very phone that printed the receipt — while the Van Sales
  drawer showed it signed. The read now also asks the sale behind the invoice, through the same
  registry the invoice list and PDF use, and answers with the sale's receipt.

  Two more fields moved with it. `due_date` (the handset's "Sale date") and `timestamps.create_date`
  are the moment the receipt was signed rather than the SAP document date; and an invoice with no
  sale behind it now reports that document date as `00:00:00`, where it used to read the midnight-UTC
  value SAP serialises as an instant and show `02:00:00`. A new `sale_number` field carries the number
  the office quotes — `INV2327` — and is empty for an invoice that records no sale.

  `id` is unchanged and is still the SAP DocEntry, because the handset sends it back as the document
  to file a proof of delivery against, and the server reads that number as a sales order id first. A
  handset that wants to title the invoice `INV2327` rather than `INV{DocEntry}` reads `sale_number`.

- **An online van sale SAP refused can be posted from the Van Sales → Invoices drawer, the way
  Desktop Sales posts a held till sale.**

  A van sale is signed before SAP is asked, and when SAP then refuses the invoice the queue retries
  once and parks the sale for review — after which nothing offered it again, and
  `POST /api/DesktopIntegration/sales/{reference}/post` refused its receipt row as "already in SAP"
  because that row is written Consolidated before SAP is ever asked. The post now takes an online van
  sale's receipt row (signed, no SAP number) through its reservation, with fiscalisation off, and
  closes the invoice queue entry that was waiting for it; `outcome` is `Posted` or `AlreadyInSap` as
  for a till sale. A receipt row that already carries a SAP number is refused as before, and an
  unsigned one is refused with where the sale is signed instead (the handset's resend, or the queue
  entry's Retry in the Exception Center).

  `GET /api/van-sales/invoices/{reference}` gains `postRefusal` and `fiscaliseRefusal`: the reasons
  those two commands would refuse the invoice, null where they would not — the same rules Desktop
  Sales offers its buttons on. The drawer at `/van-sales/invoices` offers **Post to SAP** and
  **Retry fiscalisation** on exactly those terms, and states the reason in the buttons' place
  otherwise. A converted order, which has no sale row of its own, is pointed at the Exception Center.

  `ConfirmReservationResponseDto` gains `alreadyPosted`, true when the confirm found the invoice in
  SAP rather than creating it. Additive.

- **`GET /api/DesktopIntegration/sales/analysis` breaks each currency's takings down by business partner.**

  Every currency section now carries `byBusinessPartner` beside `byWarehouse`: one row per CardCode the
  sales were made as, labelled by the name those sales carried (the code where none did), with the same
  sales count, takings, share and split by payment method as the other breakdowns. Nothing existing
  moved. It backs the new "Business partner" view of "Who took it" on `/reports/desktop-sales`, the
  "By Business Partner" sheet of that page's Excel export — the partner's name with its card code
  beside it — and `/desktop-sales`, whose "Largest on the device" card now names the customers rather
  than listing their codes.

- **SAP user accounts can be unlocked and given a new password from the back office.**

  `GET /api/sap-users`, `POST /api/sap-users/{internalKey}/unlock` and
  `POST /api/sap-users/{internalKey}/password`, behind the new `sapusers.view`, `sapusers.unlock` and
  `sapusers.change_password` permissions — Admin holds all three by default and no other role holds
  any. The screen is `/sap-users`, under Administration.

  Two things an operator should know. **These are SAP Business One's own logins, not this
  application's accounts** — resetting one here does nothing to the person's ShopInventory sign-in,
  and the page says so. And **the Service Layer account this application signs in as must be a SAP
  superuser** for either write; where it is not, SAP refuses and says which authorisation is missing,
  and that sentence is what the page shows. Creating and removing SAP users is still done in the B1
  client, because it is a licensing decision.

- **Van sales document lists take new filters and return a period summary.**

  `GET /api/van-sales/invoices` takes `channel` (`Online` or `Offline`) and returns `summary`: online
  and offline counts, totals per currency with `netOnlyCount` (sales whose amount carries no VAT), and
  what SAP has not invoiced yet, per currency and by van. `GET /api/van-sales/invoices/{reference}`
  returns `creditNotes`, each with `givesBack` saying whether its amount actually came off the invoice.
  `GET /api/van-sales/credit-notes` takes `origin` (`SAP` or `Till`) and `includeCancelled` (default
  `true`) and returns `summary`; each credited invoice gains `amount`, `amountIncludesVat`, `currency`,
  `soldOn`, `channel` and `warehouseCode`. All additions; an unknown `channel` or `origin` is a `400`.

- **`transfer-listener/status` reports delivery and the ledger; the `transfer-listener` health check
  goes Unhealthy when transfer lines stop reaching the ledger.**

  On 2026-09-17 TransferEventListener read SAP on time while posting every line to
  `http://10.10.10.9/api/...` — port 80, where IIS answers 404 — so no transfer since the previous
  morning had reached local stock, and both the page and `/health/dependencies` said healthy. The
  status reply now adds `delivery` (lines waiting, the oldest wait, lines given up and rejected, the
  URL the listener posts to, and its last answer) and `ledger` (stock movements applied today from
  `StockTransferAdjustments`, the last one applied and per-warehouse document counts — read from this
  API's database, so present even when the listener is down). Each recent document gains `localStock`
  (`Applied`, `Waiting` or `NotApplied`) and `appliedAtUtc`. `poll` gains `resumedFromSavedState` and
  `processedDocuments`. `check-now` adds the listener's `notificationsDelivered`, `notificationsQueued`,
  `notificationsReplayed`, `notificationsRejected`, `notificationsAbandoned` and `pendingNotifications`.
  All additive; the delivery figures read zero or null against a listener older than
  TransferEventListener#11.

  The health check is **Degraded** once a line has waited `PollStalenessWarningMinutes` (20) and
  **Unhealthy** at `PollStalenessCriticalMinutes` (60), naming the last answer and URL.

- **`GET /api/DesktopIntegration/sales` now takes the whole filter surface, and can count it.**

  It filtered on one warehouse, one consolidation status and one channel, sorted on nothing, and
  counted nothing. It now also takes the repeatable `warehouses`, `consolidationStatuses`,
  `fiscalizationStatuses`, `paymentMethods` and `sourceSystems` — the many-value forms of those
  filters, combined with the singular ones rather than replacing them, so every existing caller is
  unchanged — plus `minTotal`/`maxTotal` (inclusive), `paymentDifference` (`any`, `exact`, `under`,
  `over`, comparing what was tendered with what was rung up) and `sort` (`newest`, `oldest`,
  `total-desc`, `total-asc`, `customer`). `search` now matches the customer's code and name as well.

  `includeFacets=true` — off by default, because it is five grouped counts a polling till has no use
  for — adds `facets`: for each of those five groups, every value present and how many sales would
  match if it alone were selected. Each group is counted with **its own** selection lifted and every
  other filter still applied, so a chip built on it says what pressing it would give. It also adds
  `unfilteredCount`, what the period holds before any of the request's own filters narrowed it.

  Naming a channel still turns off the default scope that hides the online van receipt carriers, and
  a shop-scoped caller naming any warehouse but their own is still refused rather than narrowed —
  including when the set they send contains one they may read. The `/desktop-sales` console is
  rebuilt on all of it: a search, chip groups carrying their counts, an amount window, a tender
  comparison, a row of pills naming what is set, a sort and a rows-per-page control.

- **A shop-till sale that fails to fiscalise is now recovered, automatically and on request.**

  A `KefalosShopTill` sale fiscalises inline, and one failed attempt used to be final: the fiscalisation
  sweep read vending (and, under REVMax, offline van) sales only, and the posting job takes fiscalised
  sales only, so the sale was never retried and never invoiced. The sweep now also takes a till sale
  that is `Failed`, or still `Pending` ten minutes after it was rung up (a request that died). Every
  such retry asks the device for an existing receipt under the sale's invoice number before sending
  anything, so a receipt an earlier attempt did file is adopted, QR and verification code included.

  New `POST /api/DesktopIntegration/sales/{externalReference}/fiscalise` retries one sale now, ignoring
  the attempt budget and lookback. Refused (400) for a sale already fiscalised or skipped, a source this
  system does not fiscalise, a till sale whose own request may still be in flight, and — under the
  platform only — a sale marked for reconciliation. `GET /api/DesktopIntegration/sales` rows gain
  `fiscalError`, `fiscalizationAttempts`, `fiscaliseRefusal` and `canRetryFiscalisation`. The desktop
  sales drawer shows the device's error and a **Retry fiscalisation** button.

- **Desktop fiscal credits: fiscal-only credits on posted sales, and credits filed elsewhere count.**

  `POST /api/DesktopIntegration/sales/{reference}/credit-notes` with `postToSap: false` was refused once
  the sale was in SAP. It is now accepted when the request also sends `saleInSap: true` (what the form
  showed), and saves `sapStatus` `FiscalOnly`: ZIMRA gets the credit, SAP gets no memo and no units go
  back on the ledger. Without `saleInSap: true` it is still refused, so a form read before the sale
  posted cannot silently skip the memo.

  Both `prepare` and the create call now subtract credits ZIMRA already holds against the receipt
  under the customer's SAP credit memo numbers (`source.externalCreditedAmount`,
  `source.externalCredits`), and `prepare` answers `remainingAmount`. A credit worth more is refused.
  **For a sale in SAP, a SAP or REVMax lookup that cannot answer now refuses the credit** where it
  previously went ahead; a sale with no SAP invoice is not checked.

- **Desktop fiscal credits now raise their SAP credit memo by themselves.**

  `POST /api/DesktopIntegration/sales/{reference}/credit-notes` filed the ZIMRA credit and left the
  back office to reconcile by hand. It no longer does: once ZIMRA accepts the credit, the SAP credit
  memo follows automatically — at once if the sale is already in SAP, otherwise the moment that sale
  posts, which for a till sale is that evening. A sweep behind it retries anything SAP refused.

  Every saved credit therefore carries two new fields. `sapStatus` is `Deferred` (the sale has not
  posted yet — the ordinary case at a counter), `Posted`, `Failed`, `NotRequired` (the sale was
  excluded from posting) or `ManualInSap`; `sapError` says why when there is a reason. The existing
  `status` is unchanged and still means the fiscal half alone, and existing clients can ignore both
  new fields. **Nothing is raised in SAP against a credit whose `status` is not `Fiscalised`.**

  Two cases stay a person's job and now say so explicitly rather than being silently pending: a sale
  that reached SAP inside a consolidated invoice has no invoice of its own to credit, and a credited
  receipt line that cannot be tied back to an invoice line is refused rather than guessed at. Both
  report `ManualInSap` with the reason.

  The credited units are also returned to the shared stock ledger now, as soon as ZIMRA accepts the
  credit rather than when SAP sees it — they never left the ledger through SAP, so a shop that took a
  return in the morning is no longer refused sales for it all afternoon. Cash refunds remain a counter
  action and are unaffected.

  Migration `20260912020300_AddDesktopCreditNoteSapPosting` backfills existing credits as `Deferred`,
  so any raised before this deploy get their memo rather than being stranded.

- **`GET /api/DesktopIntegration/sales/analysis`** (Admin, Manager, Cashier, ApiUser).

  A period's till takings broken down by how they were paid — and by day, hour, shop, source,
  operator and best-selling item — with one section per currency, since tills sell in both USD and
  ZWG. It backs the new `/reports/desktop-sales` page and its Excel export. The shop till now asks the
  cashier for Cash, Swipe or EcoCash and sends it as `paymentMethod`, with the EcoCash confirmation as
  `paymentReference`; until now every till sale was sent as cash whatever the customer paid with, so
  earlier sales in this report are cash by that assumption rather than by record.

  Scoped exactly as `GET /sales` is: an account assigned to a shop is narrowed to it, and naming
  another shop's warehouse is refused. Logged as `ViewDesktopSales`. Tenders are grouped by their
  canonical names, so rows stored in a till's own casing or under the legacy `transfer`/`paynow`
  values fold into one line each rather than splitting; a sale with no tender recorded is its own
  `Not recorded` line and is never counted as cash.

- **`POST /api/DesktopIntegration/sales/{externalReference}/post` and
  `POST /api/DesktopIntegration/sales/post-batch`** (Admin, Manager, Cashier, ApiUser).

  A held till, vending or van sale can now be sent to SAP on request, singly or as a chosen set,
  instead of only by the background pass. The pass gives up after a few attempts and a sale it has
  parked is invisible to every later pass, so until now a sale SAP had refused — usually for
  something an operator could fix in a minute — could not be sent at all without editing the
  database. The attempt cap is therefore deliberately not applied here; nothing else is relaxed.

  The batch answers `200` with a row per sale rather than a single status, because each sale becomes
  its own SAP document and there is nothing to roll back. Rows carry an `outcome` of `Posted`,
  `AlreadyInSap`, `InProgress`, `Failed` or `NotPostable`.

  Both are safe to send twice, and re-sending a batch that outlived a timeout is the intended
  remedy. See the behaviour change below for why.

- **`GET /api/DesktopIntegration/transfer-listener/status` and
  `POST /api/DesktopIntegration/transfer-listener/check-now`** (Admin, Manager).

  Until now TransferEventListener called this API and this API never called back, so a listener
  that had stopped reading SAP was indistinguishable from an afternoon with no transfers in it —
  while every transfer made in the meantime was missing from the day's snapshot and a till was
  refusing stock the warehouse held. `status` answers `200` with `reachable: false` when the
  listener is down rather than failing, because that is the answer worth reading. `check-now` is a
  write on the listener: it advances its poll window and delivers webhooks for anything new.

  Both are surfaced at `/transfer-listener` in the Web app.

- **A `transfer-listener` check on `/health/dependencies`.** Anything monitoring that endpoint
  will see a new entry, and will see the whole endpoint report `Degraded` or `Unhealthy` in
  situations that previously reported healthy — because they always were these situations and
  nothing was looking. `Degraded` covers a poll that is merely late, since the listener re-reads
  the same window next cycle; `Unhealthy` covers a listener that is unreachable or not polling,
  and webhook deliveries that failed and are never retried.

  It reports one condition that had been true all along: warehouses in `DailyStock:MonitoredWarehouses`
  that the listener does not watch. `KEFBYS` was one — the Bulawayo shop was snapshotted at 07:00
  and never adjusted again while stock moved through it all day, because the two warehouse lists are
  maintained independently. **That is fixed in the listener** (it now watches KEFBYS), so the two
  lists match and the check reports healthy; the comparison stays because nothing else would catch
  the next omission.

  This check requires the listener to be running a build that has `GET /api/Transfer/health`
  (added in the TransferEventListener repository at the same time). Against an older listener the
  probe gets a `404` and reports `Unhealthy`, so deploy the listener first.

### Changed

- **A van's count (`POST /api/vansales/stock/position`) no longer becomes the van's opening stock.**

  The route still answers `accepted`, so handsets mark the day filed and stop resending, but writes
  nothing: a van's `DailyStockSnapshot` now comes only from the 07:00 read from SAP. A count that
  arrived first used to win, filed under the account's first warehouse with nothing checking it was
  the van the handset's ledger belonged to — on 2026-09-29 VAN004 opened on VAN005's stock (YOG020 30,
  YOG023 10 where SAP held none), and Local stock showed it all day because vans are left out of the
  hourly correction. Before 07:00 a van now has no snapshot for the day, so `GET /api/vansales/stock/position`
  answers `counted: false` until the read runs, and the SAP-outage stock check for online van sales has
  no figure to check against in that window.

- **`GET /api/DesktopIntegration/sales/analysis` now counts online van sales.** With no
  `sourceSystem` it used to leave out `KefalosVanSalesOnline`, on the grounds that those sales are
  counted as their SAP invoices — but this report reads no SAP invoices and no reservations, so an
  online van sale appeared nowhere in it and the Desktop Sales Analysis showed only the vans' offline
  sales. The receipt row is now counted once, under the source "Van sales (online)". Takings, counts,
  the source, shop, partner, hour and item breakdowns all rise by those sales. `business=vans` and
  `business=shops` (the business review) are unchanged, and so is the sales list's default scope.

- **The Stock Write-offs item picker lists every active item, from the Web's own catalogue.**

  `/stock-write-offs` used to fill its item picker with the items holding stock in the chosen
  warehouse, read from SAP through `GET /api/product/warehouse/{code}/paged` a hundred rows at a
  time, every time a warehouse was chosen. It now reads the Web's `CachedProducts` table once per
  visit and offers every active item, whatever the warehouse holds. What an operator sees: the
  picker is ready at once, an item with no stock in the warehouse can be picked, and it is then the
  batch picker ("No batch here holds stock") or the post itself ("does not hold enough stock in
  SAP") that says so. The per-item batch read and the stock check at post time are unchanged.

- **A till sale whose SAP post got no clear answer is no longer looked up every minute.**

  When a post leaves for SAP and the reply is lost, the sale is held for
  `DesktopSalePosting:UnresolvedPostGraceMinutes` (default 15) so it is not invoiced twice. The
  minute-by-minute pass used to load every held sale and ask SAP whether it held the invoice — a
  scan of every invoice for one UDF, fifteen times per hold, for an answer the hold said could not
  be trusted yet. The pass now leaves held sales out until the hold ends and asks once. What an
  operator sees: a post that did land but whose reply was lost is adopted when the hold ends rather
  than a minute or two later, and `/desktop-sales` shows it as held until then. Pressing Post to
  SAP still asks straight away. Held sales also no longer fill the batch: after an outage
  twenty-five of them could be the whole batch, and nothing behind them posted until they cleared.

- **The Web's warehouse stock cache reads a warehouse in one request and keeps it for fifteen minutes.**

  `WarehouseStockCacheService` walked `GET /api/stock/warehouse/{code}/paged` a hundred rows at a
  time, and each page cost SAP a fresh execution of the warehouse's stock query; a warehouse of four
  thousand items was forty executions per sweep, re-armed every five minutes for every warehouse
  somebody had open. It now reads `GET /api/stock/warehouse/{code}` once and serves the rows for
  fifteen minutes. Stock figures on the dashboard, the product page and the transfer pickers can
  therefore be up to fifteen minutes old; the posts that must be exact validate against SAP
  themselves. A read that fails is now recorded as a failure rather than as an empty warehouse.

- **A van sales SAP credit memo names the shop, not the van.**

  `GET /api/van-sales/credit-notes` returned a memo's own `CardCode`/`CardName` as its customer, which is
  the van's posting account shared by every shop on the round. Those rows now carry the route customer
  of the invoice the memo reverses, falling back to the memo's card when the invoice has none.

- **A card swipe now settles as bank transfer money, against a configured G/L account.**

  `SAP:SwipeCreditCardCode` was the only route a swipe could take, and it could never be set: the
  company database has no credit card records at all. So every card sale since the daily payment went
  live was invoiced and then left open — 15 of them on 2026-09-15 alone, 596.83 that the cash desk had
  already counted and banked, which is why the system's settlement kept coming up short of the count.

  Set **`SAP:SwipeTransferAccount`** to the G/L account card takings are banked into and swipes settle
  as transfer money on the day's payment, which is what the money actually does: the acquirer pays the
  bank. It takes precedence over `SAP:SwipeCreditCardCode`, which still works for anyone carrying card
  money on a card account. With neither set, a swipe is still invoiced and left `Unmapped`, and the
  reason now names both settings.

  Waiting sales settle themselves: the daily payment looks back seven days, so swipes left `Unmapped`
  within that window join the next pass once the account is configured.

  **Setting it:** the deploy owns the value. Set the repo variable `SAP_SWIPE_TRANSFER_ACCOUNT` (or pass
  `-SapSwipeTransferAccount <G/L account>` to `Update-Production.ps1`) once, and every later deploy
  carries it forward from the live slot the way the SMTP password is carried — a blue/green slot's
  web.config arrives from the package without it, so a hand-edited value on the server would be lost at
  the next cutover. A deploy that finds it configured nowhere says so in its log.

  **One limit worth knowing:** SAP carries one transfer account per payment. On a day whose takings
  include both card and mobile wallet money, the account is left off and SAP's default applies to the
  whole transfer sum — posting wallet takings into the card settlement account would be an error only a
  hand reconciliation could find. The daily payment logs a warning naming the payment when that happens.
- **A node running an older build than the rest of the cluster no longer runs background jobs.**

  Quartz hands each trigger to whichever clustered node takes it first, so a node nobody deploys to
  keeps doing its share of the work with the code it last received. On 2026-09-15 that settled 45
  till sales with an incoming payment each, weeks after the per-sale payment was replaced by the one
  daily payment per customer, because `DEV-TEST-SERVER` was still a cluster member on a 2026-09-12
  build.

  Each API process now records the build it runs in `ClusterNodes` and refreshes it every minute. If
  a node that is heart-beating holds a newer build, this node vetoes every job fire and logs why,
  while continuing to serve HTTP normally. Builds that no deploy published — every developer build —
  neither block nor are blocked. A rollback needs nothing switched off: once the newer node stops, its
  registration goes stale within five minutes (immediately on a clean shutdown) and the older build
  resumes.

  **For operators:** a node that is quietly doing no background work is now a supported state, and the
  reason is in its log and in `ClusterNodes.VetoReason`. If jobs stop running everywhere, check that
  the newest-stamped node is actually running. The stamp comes from `Update-Production.ps1`, so a
  deploy made any other way leaves a node unstamped and ungated.

- **A vending vendor is no longer a route customer. `/api/route-customers` reads take `scope`.**

  Route customers are the vans' shops — a van drives a round and the shops on it are its customers. A
  vending vendor sells from a cart out of a depot and is on no round at all: it has a depot, not a
  route. The two share one table, and every read of it used to answer with both, so the route customer
  list carried vendors grouped under their depots as if the depot were a route, and the van sales
  report counted vending takings while its own copy said "van sales only".

  `GET /api/route-customers`, `/sales-summary` and `/product-mix` now take `scope`: `route` (the
  **default**) is the vans' shops alone, `vending` the depots' vendors alone, `all` both. A vendor is
  decided the same way the vending overview decides it — a row under a business partner a `CartVendor`
  account sells on. **A caller that lists route customers without a scope no longer sees vendors**;
  pass `scope=vending` or `scope=all` to get them back. `scope` narrows and never widens: naming a
  depot in `assignedBusinessPartnerCode` under `scope=route` answers with nothing. The single-customer
  reads and every write are unchanged and take no scope, so vending still creates, edits and removes
  its vendors through this base route. The till's own vendor list
  (`GET /api/DesktopIntegration/.../vendors`) is unaffected.

  In the Web, a vendor's sales moved from `/route-customers/{id}/sales` to
  `/vending/vendors/{id}/sales`, under the Depots & vendors crumb; the old page no longer puts a
  depot in a breadcrumb labelled with a route.

- **Vendors at a vending depot must be coded VMB, VMP or VMM and three digits.**

  `POST /api/route-customers` under a business partner a `CartVendor` account sells on now holds the
  code to the depot's warehouse prefix — `VMB` for KEFBYC, `VMP` for KEFGRC, `VMM` for CORMACH — such as
  `VMB001`. A blank code used to be made from the vendor's name (`TENDAI`); it now takes the prefix's
  next number. Any other code is refused with `400 Vending.VendorCodeDoesNotFitDepot`, and a code held
  at another depot with `409 Vending.VendorCodeTaken`. A depot on a warehouse with no prefix (CORMACH2,
  say) refuses new vendors with `Vending.DepotCannotNumberVendors` until its cashiers are moved to one
  that has. `PUT /api/route-customers/{id}` checks the rule only when the code or depot changes, so
  existing vendors under older codes keep working and can still be edited. Van routes are unaffected.

  New alongside it: `POST /api/vending/vendors/import`, the bulk upload behind the Depots & vendors
  page, and `vendorCodePrefix`, `nextVendorCode` and `vendorCodeProblem` on each depot in
  `GET /api/vending/overview`.

- **Reading the van sales portal is now written to the audit trail.** Every write on `/api/van-sales`
  was already audited; none of the reads were, so a supervisor could pull any rep's takings, coverage
  or compliance for any period and nothing recorded who looked. All nine reads — the five reports,
  `routes`, `route-stops`, `visits` and `visits/report` — now write a row prefixed `VanSalesPortal`,
  with the query string, because the parameters are what say whose figures were read. No request or
  response changes.

- **The van sales customer app's sign-ins are now written to the audit trail.** Staff sign-ins have
  always written `Login` and `LoginFailed`; the customer app wrote nothing. An account that can place
  orders in a shop's name could be signed into, refused, sent codes on demand or handed a fresh token,
  and only the application log knew.

  All five `/api/van-sales-customer/auth` endpoints now write one row each, keyed on the account with
  the phone masked, plus `POST /api/van-sales-customer/devices`. Two rows are worth knowing about
  specifically: `VanSalesCustomerOtpRequest` records whether a code was *actually* sent, which the
  response deliberately does not say; and a failed `VanSalesCustomerSessionRefresh` with the error
  `Refresh token replay` is a rotated refresh token coming back — the strongest compromise signal
  the system produces.

  Also newly audited: handset assignment and offline-signing leases on `/api/fiscal-devices` (a forced
  handover over unsynced receipts is recorded as a failure), and push `register`, `unregister` and
  `send`. No request or response changes.

- **Every `/api/DesktopIntegration` write is now written to the audit trail.** The surface had no
  audit at all: 70 endpoints, of which only the transfer request and the by-hand SAP post recorded
  anything. A till could sell, invoice, cancel or retry a queued invoice, or consolidate the day's
  takings into SAP and leave nothing behind but the documents themselves.

  Nothing about the requests or responses changes. What changes is what an operator sees on
  `/audit-trail` and `/user-activity`: a row per desktop write, action prefixed `Desktop`, plus a
  fuller row from the handler for the sale, the two invoice paths, the queue cancel and retry, and
  the consolidation. Reads are deliberately left out — a till polls stock and queue state
  continuously — except `GET /sales` and `GET /end-of-day/report`, which show a shop's takings and
  are logged as `ViewDesktopSales` and `ViewDesktopEndOfDayReport`.

  The nightly `EndOfDayConsolidationJob` run is audited too, and its row carries no username,
  because no user raised it. Van sales is unaffected: `/api/vansales` audits reads as well as
  writes, as it always has.

- **Posting a desktop sale to SAP now takes a durable claim on the sale.** Every route that puts a
  till, vending or van sale in SAP — the two background passes, the exception centre's retry and the
  new manual and bulk levers — now acquires a cross-instance claim keyed on the sale's own external
  reference before anything reaches SAP.

  The existing guards made a *sequence* of attempts safe: ask SAP for `U_Van_saleorder` first, mark
  `PostIssuedAtUtc` before sending, adopt whatever is found. None of them says anything about two
  attempts overlapping, and both would pass their checks before either wrote anything. That was
  survivable while the only writer was one background pass; it stops being survivable now that a
  person can press Post while that pass is running, which at a pass a minute is roughly whenever it
  is pressed.

  Operators will see one new outcome: a post refused because another is already in flight. Nothing
  is written to the sale in that case and no attempt is spent — whoever holds the claim finishes,
  and the console shows the result on its next poll. A completed claim is remembered for
  `SecuritySettings:IdempotencyKeyExpirationMinutes` (an hour by default) and replays the invoice
  that was created; every failure gives the claim straight back, so a refused sale stays retryable.

- **`GET /api/DesktopIntegration/sales` reports where each sale got to on its way to SAP.** New
  fields: `sapDocEntry`, `sapDocNum`, `postedAt`, `postingAttempts`, `lastPostingError`,
  `paymentStatus`, `paymentSapDocNum`, plus `postRefusal` (null when the sale may be posted) and the
  derived `canPostToSap`. Existing fields are unchanged, so a client that ignores these is
  unaffected.

  `sapDocNum` and `postedAt` stay null for a sale the **end-of-day run** closed rather than the
  per-sale posting job: that run folds a customer's sales into one consolidated invoice and stamps
  the document number on the consolidation, so `consolidationId` is what names the invoice in that
  case. A reader that treats a null `sapDocNum` as "never reached SAP" will be wrong for exactly
  those rows.

- **`CreditNoteDto` carries `fiscalQrCode`.** The fiscal transaction row has always held the ZIMRA
  verification QR for a credit note's receipt; the projector had nowhere to put it, so credit note
  responses could say a receipt existed but never showed it. Invoices already carried theirs.

### Fixed

- **A till, vending or van sale's invoice PDF printed with no fiscal block at all.** No QR, no
  verification code, no fiscal day and no device — on a tax invoice whose customer is holding the
  receipt. It was intermittent by document rather than by day, so it read as the PDF design losing
  its fiscal block, and the design was rebuilt three times over it.

  The receipt is signed under the sale's own external reference, hours before SAP assigns a DocNum,
  while both places the PDF looked — the `DesktopFiscalTransactions` projection and the fiscal
  device read-back — are keyed on the DocNum. Neither could ever answer for a one-invoice-per-sale
  document, and the PDF drops the block silently when it has nothing to print.

  `GET /api/Invoice/{docEntry}/pdf` and `GET /api/DesktopIntegration/invoices/{docEntry}/pdf` now read the
  receipt off the sale row when a DocNum lookup finds nothing, so the block prints from the database
  and no longer depends on the device being reachable. An invoice recorded as fiscalised that still
  resolves no receipt is logged as a warning naming the document, instead of quietly printing
  without one. Re-downloading an affected invoice now yields its fiscal block; nothing needs
  reissuing.

- **A van sale that went through the invoice queue never became a SAP invoice.** That is every sales
  order a handset converted with `POST /vansales/order/convert-to-invoice`, which is always queued, and
  every online van sale made while SAP was unavailable. `InvoicePostingJob` fiscalised the entry and
  left it `Fiscalized`; the end-of-day consolidation posts every other such entry but has refused van
  sales since 2026-08-19, and nothing else picked them up. The handset had been told the conversion was
  accepted, the receipt was lodged with ZIMRA, and SAP held nothing.

  The same job now posts them, one invoice per sale, by confirming the reservation each was queued
  with — so the invoice carries the sale's own `U_Van_saleorder` and appears under **Van Sales
  Invoices**. It is never fiscalised again, and the invoice list reports it as fiscalised.

  A converted sale is invoiced against its sales order (`BaseType` 17), which is what the order link
  added the same day was for — that link lived only in the consolidation, which never sees a van sale.
  The rules are the consolidation's: only what the order still has open is linked, the sale's reserved
  batches are split with the line, a cancelled, closed or other customer's order is not linked, and an
  invoice SAP refuses while linked is posted once more without the link. A sale converted before its
  order reached SAP waits up to an hour for it, then posts unlinked.

  **Operators:** the first run after deploy works through the backlog, five sales per run. Each
  invoice is dated the day its sale was queued, not the day it posts, so back-dated A/R invoices will
  appear for dates since 2026-08-19. A sale whose posting period is closed, or whose batches have since
  been sold, is refused by SAP and lands in **Exception Center** as needing review rather than being
  retried. Such an entry is already fiscalised; Retry on it now asks the fiscal device before signing,
  and adopts the receipt it finds.

- **`DailyStock:MonitoredWarehouses` was binding to every warehouse twice**, so the 07:00 stock
  snapshot job walked each monitored warehouse twice and made double the SAP reads it needed —
  against a pool of six concurrent SAP requests where stock reads already hang for minutes.

  The cause is a shape, not a typo: the ASP.NET Core configuration binder **appends** to a collection
  that already holds items rather than replacing it, for `List<T>` and `T[]` alike. A settings
  property declared with a collection initializer *and* supplied in appsettings.json therefore holds
  both copies. The same shape was in `OpenWA:WebhookEvents` and `OpenWA:HealthEndpointPaths` (no
  symptom — their readers already deduplicate) and in TransferEventListener's
  `SapSettings.FallbackScanItemGroups`. All four now declare `= []` and take their values from
  configuration alone.

  **Operators:** these lists no longer have a code-level default, so configuration is the only source.
  `DailyStock:MonitoredWarehouses` is now validated at startup — the API **refuses to start** if it is
  missing or empty, rather than silently snapshotting no warehouses and leaving every till refusing
  every sale. A duplicated entry fails startup too. Nothing changes for a correctly configured
  environment; `appsettings.json` already carries all four lists.

  `scripts/find_double_bound_options.py` finds this shape in any repo, and
  `OptionsCollectionBindingTests` fails the build if a new settings class introduces it.

### Changed

- **The morning stock snapshot falls back to TransferEventListener** when this API's own non-batch
  stock read fails, controlled by `TransferEventListener:UseForUnbatchedStockFallback` (on by
  default). The listener holds its own Service Layer session, so it can answer while all six of
  this process's SAP slots are held by a hung read. A snapshot that previously shipped with only
  batch-managed rows may now be complete; either way the snapshot's `LastError` records which read
  answered, including when the reading came from the listener's degraded item scan and may be
  short.

### Deprecated

- **`POST /api/RateLimit/unblock/{clientId}` still works; prefer
  `POST /api/RateLimit/reset/{clientId}`.**

  They are now one action with two routes rather than two implementations, so they cannot answer
  differently: same `200 {"message": …}`, same `404` for a client id nothing has counted. Existing
  callers need do nothing. New callers should use `reset`.

  Nothing in this repository calls `unblock` — no Web page, no service, only the catalogue entries
  describing it — and it was briefly deleted during development on that basis. It was restored
  because the versioning policy in [API.md](API.md#api-versioning) keeps version `1.0` endpoints
  working for clients that already call them, and an admin tool or script outside this repository
  could be one of those. No caller was ever affected: the deletion did not reach a deploy.

### Changed

- **The daily stock snapshot now runs.** `DailyStock:EnableAutoStockFetch` was `false`, so the
  Quartz job that builds each morning's snapshot was never registered and no snapshot was ever
  written. `GET /api/DesktopIntegration/stock/{warehouseCode}/local` answered
  `404 DesktopSales.SnapshotNotFound` for every monitored warehouse, all day, every day.

  It answers with the warehouse's stock once the fetch has run, and still answers `404` before
  that — the snapshot is built at 07:00 CAT, so an early-morning caller sees the same 404 as
  before and should keep whatever fallback it has. A client that read that 404 as “this
  warehouse is empty” rather than “today's figures are not ready yet” will start seeing stock
  where it saw none.

  A till validating a sale against the snapshot was validating against nothing, so quantities that
  were refused or waved through on an empty snapshot will now be checked against real stock. SAP
  is read once per monitored warehouse each morning, which is load that was not there yesterday.

- **`POST /api/RateLimit/reset/{clientId}` now lifts the client's block**, not just its request
  counter. It previously left `isBlocked` and `blockExpiresAt` untouched, so resetting a blocked
  client left it blocked — the one state anybody resets a client in. Anyone who was calling `reset`
  and then `unblock` to work around it can drop the second call.

  `totalBlockedCount` is still left alone by design: it is the client's history, and it is what says
  a client needs a conversation rather than another reset.

- **`PUT /api/RateLimit/config` now changes the rate limits that are actually applied.** It
  previously answered `200 … updated successfully` and changed nothing: the values were written to a
  scoped service and discarded with the request, and the limiter that returns `429` never read them.
  Limits are now stored and picked up by every instance within about 10 seconds, with no restart.

  Operationally this means a value sent to that endpoint **will now take effect**, where before it
  was inert. Two consequences worth knowing:

  - Out-of-range values are refused with `400 RateLimit.InvalidConfiguration` rather than accepted.
    A permit limit below 1 or a zero-length window would make the limiter throw on every request.
  - Changing a limit gives every client a fresh window, so limits are briefly more generous
    immediately after a change.

  `isEnabled`, `whitelistedIPs` and `whitelistedApiKeys` also do something now, having previously
  been accepted and ignored. Note that `isEnabled: false` does not switch rate limiting off — it
  stops partitioning unauthenticated callers per IP, which puts the whole internet in one shared
  bucket. See the Rate Limit Management section of [API.md](API.md) before using it.
