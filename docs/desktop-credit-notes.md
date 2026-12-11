# Desktop fiscal credit notes

From **Shop & Vending Sales**, open a fiscalised sale and choose **Credit notes**. The form reads the original
receipt from the device that filed it, shows quantities remaining after saved credits, and accepts quantities, a reason and an
optional note. The reason is picked from SAP's own return-reason list, because it becomes each memo
line's return reason and SAP refuses a value the list does not define; free text is offered only when
that list cannot be read. The note is printed on the credit receipt after the reason.

**Who may credit.** An administrator, and a cart vendor for the sales of its own cart (the API keeps it
to its own warehouse). A cashier reads Shop & Vending Sales, Vending Sales and Van Invoices and credits
none of them (2026-11-30). A manager credits none either. Neither is offered **Credit notes**. Where a
sale already carries credits, they get **View credit notes**, which opens the dialog without its form.
The API refuses both on every credit write. `DesktopCreditNotesController`'s writes admit
`Admin,ApiUser,CartVendor`, the Web's copy is `UserRoles.DesktopSaleCreditRoles`, and
`CashierDesktopSaleCreditAccessTests` pins the two.
Posting and fiscalising those sales stay with the cashier.

**A shop till asks instead (2026-12-11).** A till signed in as a TillOperator, or as a Cashier, reads a
sale's credits and its form (`GET .../credit-notes` and `.../prepare`) and may **ask** for a credit, but
not raise one. The request is the same form — lines, reason, note — sent to
`POST .../credit-notes/requests`, and an administrator approves or declines it on Shop & Vending
Credits (see [Till requests](#till-requests-waiting-for-approval)). The till can only ask about its own
shop's sales: a TillOperator or Cashier bound to a shop is held to that shop's warehouse and is refused
anything else with 403, and a TillOperator bound to no shop is refused outright. A Cashier bound to no
shop reads every warehouse, as it always has, so it can ask about any sale; the request still waits for
an administrator. The asking and the deciding are on `DesktopCreditRequestsController`, so the credit
writes on `DesktopCreditNotesController` still admit no till role, and `TillCreditRequestAccessTests`
pins that beside `CashierDesktopSaleCreditAccessTests`.

The form has two actions:

- **Fiscalise only** — always offered, and what it means depends on the sale:
  - *Not in SAP yet:* the credit is filed on the platform and the SAP credit memo follows on its own once
    the sale posts (see below).
  - *Already in SAP:* the credit is filed on the platform and **nothing else happens** — no credit memo,
    no units back on the stock ledger, ever. It is for fiscal corrections, where ZIMRA holds a receipt
    it should not and SAP is already right: a sale fiscalised twice, whose second receipt needs
    reversing, is the case it was added for. The credit shows *SAP: not raised — fiscalised only*.
- **Fiscalise and post to SAP** — once the sale is in SAP. The credit is filed on the platform and the
  credit memo is raised against the invoice in the same request.

REVMax filed till sales before the switch on 2026-09-30. Its code was removed on 2026-12-08 and this API
never asks it anything, so a sale only REVMax filed cannot be credited here: see the next section.

## Which device files the credit

A credit can only be filed against its original on the device chain the original sits on, so it goes
where the sale was filed (`DesktopCreditFiscalRouter`):

- **The fiscalisation platform**, for every sale filed since the switch on 2026-09-30. The platform is
  asked first, under the sale's pre-SAP invoice number (`SI-` prefix for a numeric reference). If it
  cannot be asked, the form says so and nothing else is tried.
- **Nowhere else.** When the platform says plainly that it holds nothing, the sale was filed by REVMax
  (retired) or not at all, and it is refused with "raise the credit note in SAP". A plan saved before
  2026-12-08 for a credit on REVMax is refused with "REVMax must be enabled for desktop credit notes."

The platform's lookup returns a receipt's header (device, fiscal day, global number, FDMS receipt id,
currency, total) but not its lines. `PlatformDesktopCreditGateway` rebuilds the lines from the sale
through the same mapping that filed them — prices, tax ids and rates, HS codes — and accepts them only
if their rounded line totals add up to the archived receipt total to the cent, which is how the platform
computes it. If they do not (a tax rate or mapping changed since the sale was filed, say), the form is
refused and the credit has to be raised in SAP. A line sold at no charge is listed as not offered.

On the platform:

- The credit is filed with `/api/receipts/submit` under its `DCN-` number, with `creditDebitNote`
  naming the original's FDMS receipt id, device, day and global number. The platform assigns the date.
- The credit takes the sale's partner's document type (48 mm receipt or A4 invoice).
- The platform is the authority on what the receipt can still take, SAP credit memos included. Credits
  filed elsewhere are not listed on the form; a credit that would overrun is refused by the platform,
  nothing is filed, and the credit is released to be created again.
- A refusal the platform answered with releases the credit. A 5xx other than `FdmsRequestNotSent`, a
  409, a reply with no problem document or a lost connection leaves it reserved for **Check fiscal
  status**, which asks the platform for the `DCN-` number and never resubmits.

The API checks the choice against the sale, and against what the form showed: a form read before the
sale posted cannot post to SAP, and its Fiscalise only is refused rather than silently becoming the
"nothing else happens" kind; **Refresh** re-reads the state. Either action persists the credit
before submitting it, and a later SAP invoice number does not replace the original fiscal reference.

## Credits already filed against the receipt

ZIMRA refuses credits that take a receipt past its total, and it counts every credit — not only the
ones this dialog saved. So before offering and again before filing, the API works out what the
receipt can still take: its total, less every credit saved here that the device did not refuse. The
form shows *Receipt total* and *Still creditable*, and refuses a credit worth more than what is left; a
receipt with nothing left offers no quantities at all.

Credits filed elsewhere (the SAP credit-note screen, the vendor's SAP add-on) are not read here: the
platform counts them, SAP credit memos included, and refuses a credit that would overrun (RCPT035) with
nothing filed, which releases the credit to be created again. Until 2026-12-08 a credit on REVMax read the
customer's SAP credit memos and asked REVMax about each, because REVMax could not list them itself.

The form uses the original receipt's prices, discounts and tax IDs/rates. The original device, global
receipt number and the fiscal day recorded when the sale was filed are retained. A missing or
mismatched original reference stops preparation and requires reconciliation of that original receipt.

A receipt line is offered for credit when it carries a quantity, a positive value and a tax id. The
device's own `receiptLineNo` identifies the line when the receipt numbers them uniquely, and the
line's position does when it does not, so a receipt that repeats or omits those numbers is still
creditable. Receipts filed before 2026-09-12 do repeat them: the device stores a line number below 1
as 1, and invoices went out numbered from SAP's `LineNum`, which starts at 0 — receipt 216877
(GRC-FAC-20260911-286EEC7389FD) holds its three lines as 1, 1, 2. New receipts are numbered from 1.

A line the device recorded as something other than a sale - FDMS's other line type is `Discount` -
or one with no quantity, no value or no tax id is listed as not offered, with its reason, instead of
stopping the credit; the credit total is still capped at the original receipt's
total, so leaving a line out cannot credit more than the receipt carried. Preparation is refused
only when no line can be credited, and the refusal names every line and its reason.

Each credit has a permanent `DCN-` number, an immutable payload and a unique request key. A retry with
different quantities under the same key is refused. Submitted or uncertain credits reserve their
quantities and amount. **Check fiscal status** only reads the platform; it never resubmits. A note saved before
submission can be continued with **Continue fiscalisation**. An uncertain submission that is not found
remains reserved for investigation rather than being treated as permission to file again.

The saved result distinguishes fiscalisation from back-office processing, and reports both. A credit
does **not** refund cash — that stays a counter action — but the SAP credit memo and the stock return
now follow on their own.

## The SAP credit memo

Raised automatically, and only ever after ZIMRA has accepted the credit. When the sale is already in
SAP the memo appears within seconds; when it is not — the ordinary case at a till, where a sale posts
hours after it is rung up — the credit shows **follows once this sale posts**, and the posting pass
raises the memo the moment the invoice exists. A sweep behind that catches what the pass cannot: a
sale adopted rather than posted, a process that died between the two, and any memo SAP refused.

The memo is based on the invoice line by line. It credits only the lines and quantities the credit
names, and carries the credit's `DCN-` number in two places. `NumAtCard` lets a retry find a memo
whose reply was lost rather than raising a second. `U_Van_saleorder` lets the fiscalisation platform
link the credit it filed to this memo, so Credit Note Tracking shows the memo's DocNum.

The memo is **posted on the invoice's date**: its `DocDate` is the day SAP holds the invoice under,
so a return keyed a day or more later still lands in the trading day of the sale it reverses. Only
the posting date moves — the document date (`TaxDate`) and the due date are the day the memo is
raised, and the fiscal credit keeps the date the platform gave it. The same rule applies when one of
these invoices is credited or cancelled from the Invoices page (`CreditMemoPostingDate`). A posting
period locked in SAP refuses the memo; it stays failed, with SAP's message, until the period is open
and someone presses **Retry SAP** — it is never re-dated to today.

Basing a line on the invoice does **not** make SAP take its batches: a batch-managed line that names
none is refused ("Cannot add row without complete selection of batch/serial numbers") and the whole
memo with it. So the poster reads the invoice from SAP and copies the batches onto each line
(`CreditMemoBatchSelection`), taking them in the order SAP lists them after replaying the credits
already posted against the same sale. An invoice it cannot read is a failed attempt, retried; an
invoice whose line names another item, or whose batches cannot cover the return, is handed to a
person.

Two cases are still a person's job, and say so rather than guessing. A sale that reached SAP inside an
end-of-day **consolidated invoice** has no invoice of its own to credit — a standalone memo would have
to choose batches with nothing to take them from — and a credited receipt line that cannot be tied
back to an invoice line is refused outright, because a memo built on a guessed line credits the wrong
item and moves the wrong stock. Both show **raise by hand against the consolidated invoice** with the
reason beside them. The fiscal credit is filed either way; it is the half nothing else can do.

The credited units go back on the shared stock ledger as soon as ZIMRA accepts the credit, not when
SAP does — they never left the ledger through SAP, since the sale deducted them locally when it was
rung up, and holding them until the evening would have a shop refusing sales for goods on its own
counter. They are returned once, tracked on the credit's own row.

Once the memo exists it reads as fiscalised wherever credit notes are listed, because the receipt was
filed under the `DCN-` number rather than the SAP one. Do not fiscalise it again under its SAP number.

### A credit on a sale paid several ways

A split sale (part cash, part EcoCash) is credited exactly as any other: the fiscal credit note carries
one `Credit` payment, never the sale's payment list, which the platform refuses on a credit or debit
note. What a credit does not record is which tender the refund left the till as, so wherever a split
sale's credit is set against its tenders it is shared in proportion to what each paid. The reports
net it by tender that way, and the 17:00 incoming payment, finding the invoice owes less than the
sale's payments, reduces the cash and transfer sums of its line in the same proportion
(`DailyIncomingPaymentBuilder.CapTo`), so SAP and the reports agree. A sale paid one way keeps its old
rule: its one tender takes the whole reduction.

## Till requests: waiting for approval

A request is a credit like any other, saved as `PendingApproval` instead of `Prepared`:

- **It holds its lines.** It is planned, checked and reserved exactly as a credit is, inside the same
  serializable transaction, so the form offers only what is left and nobody can credit the held units
  twice. The receipt total less every saved credit still caps it.
- **It is not a credit yet.** Nothing is filed with ZIMRA, `continue` and `reconcile` leave it alone,
  and nothing that counts credits counts it — the sales lists, the SAP poster and sweep, the van
  credit lists, and the stock ledger all read `Fiscalised` only. Its `sapStatus` is `Deferred` and
  means nothing until it is approved.
- **It replays.** The till sends a permanent `requestKey` (a Guid in `N` form). The same key with the
  same body answers the saved request, as it stands, and never issues it — even after approval, when
  it answers the issued credit. The same key with a different body is 409. A request's key cannot be
  replayed through `POST .../credit-notes`, which would issue it, nor a credit's through the request
  route.

The office sees each one on Shop & Vending Credits under **Waiting for approval**, which counts the
requests in the shop and source picked, whatever the period, ZIMRA and SAP filters say. An
administrator:

- **Approves** it, with an optional note. It becomes `Prepared` and is issued in the same request, as
  **Continue** would issue it, so it is then `Fiscalised` (or, if the device refuses or does not answer,
  `Rejected` or `ReconciliationRequired`, handled as any other credit). The SAP memo follows as for any
  credit, and the till hears `DesktopCreditIssued` once ZIMRA has it.
- **Declines** it, with a reason (required, at most 500 characters). It becomes `Declined`, which holds
  nothing, like `Rejected`: the lines are creditable again. The till hears `DesktopCreditDeclined`.

The decision is a single guarded write from `PendingApproval`, so two administrators deciding at once
cannot both win: the second is told who decided it first (409). The credit keeps who asked
(`CreatedBy`, `RequestedByName`) and who decided, when and why (`DecidedByUserId`, `DecidedByName`,
`DecidedAtUtc`, `DecisionNote`), and the audit log records the request, the approval and the decline.
Only an administrator decides; a manager does not, as with every other credit write.

API: `POST /api/DesktopIntegration/sales/{reference}/credit-notes/requests` (TillOperator, Cashier),
`POST /api/DesktopIntegration/credit-notes/{id}/approve` and `.../decline` (Admin), and
`GET /api/DesktopIntegration/credit-notes?status=PendingApproval`, whose answer carries
`pendingApprovalCount`.

## Deployment

Deploy ShopInventory API and Web together, including migrations `20260911132801_AddDesktopCreditNotes`
and `20260912020300_AddDesktopCreditNoteSapPosting`. The second adds the back-office columns and
backfills every existing credit as `Deferred`, so credits saved before it are picked up and posted
rather than stranded.
The migration creates a separate durable credit table and prevents deletion of a referenced sale.
The platform API key needs `receipt.submit` (it already does, for till sales). The new endpoints use the existing authenticated API access and
warehouse scope checks.

Migration `20261211064001_AddDesktopCreditNoteTillRequests` adds the request and decision columns,
all nullable; existing credits are left as they are.

Migration metadata can be generated or checked without loading operational credentials by passing
`-- --metadata-only` to the EF tool. This mode is for metadata commands, not database updates.

Tests use SQLite and stubbed platform responses. No live fiscal receipt is issued during verification.

## Finding and chasing credits: `/desktop-credit-notes`

Every credit raised against a till or vending sale is listed on one page (Tills & Vending →
Shop & Vending Credits), with its ZIMRA state and its SAP state side by side. `/credit-notes` reads SAP,
so a credit ZIMRA holds and SAP does not — the one somebody has to act on — never appears there.

A van sale's credits are not on this page. They are on Van Sales → Credit Notes (`/van-sales/credit-notes`),
whose drawer offers the same **Retry SAP** and **Mark raised**, on the same terms.

- The figures count **Refused by SAP** and **Raise by hand** whatever the table is filtered to.
- **Retry SAP** (Admin, Manager) sends a refused memo again at once and resets its attempt count, so
  the sweep resumes too. It is the way back for a credit that exhausted its six attempts while the
  cause was being fixed; it never raises a second memo, because the poster looks for one under the
  credit's own `DCN-` number first.
- **Mark raised** (Admin, Manager), in the drawer of a **Raise by hand** credit, records the memo a
  person raised in the SAP client. SAP is checked first: the memo must exist, not be cancelled, be for
  the sale's customer, and not already belong to another credit. The credit then reads as Posted.
- The sale number opens the same credit dialog the sale pages use.

**Stock on a Raise by hand credit.** The units go back on the ledger when ZIMRA accepts the credit,
as for any other credit, and they stay there until the credit is marked raised. The hourly
reconciliation and the morning fetch add them back on top of SAP's figure until then, because SAP is
short by them. Before this, both left these credits out, and the returned units disappeared from the
till at the next pass. So mark each one once its memo is in SAP. A memo raised but never marked
leaves the ledger reading high, for up to `DailyStock:UnpostedSaleLookbackDays` (30).

API: `GET /api/DesktopIntegration/credit-notes`, `POST /api/DesktopIntegration/credit-notes/{id}/retry-sap`,
`POST /api/DesktopIntegration/credit-notes/{id}/mark-raised`.

## The till is told

When a credit first becomes Fiscalised, `HubDesktopCreditTillNotifier` pushes `DesktopCreditIssued` to
`warehouse:{CODE}` on the notification hub — the sale's warehouse, the same group and connection the
till already uses for `InvoiceCancelled`. The KefShop till shows it as a modal "Credit note issued"
alert. Sent once: a reconcile or replay of a credit already filed does not alert again, and a refused
or unconfirmed credit never does. A till that is closed or offline at that moment misses it; SignalR
keeps no backlog.

When the office declines a till's request, the same notifier pushes `DesktopCreditDeclined` to the
same group, once, with `creditNoteId`, `creditNoteNumber`, `saleReference`, `saleNumber`,
`warehouseCode`, `amount`, `currency`, `reason`, `note` (the office's reason for declining),
`declinedByName` and `declinedAtUtc`. An approved request is announced by `DesktopCreditIssued`, like
any credit. A till that missed either finds the outcome on `GET .../credit-notes`, whose rows carry
`status`, `decidedByName`, `decidedAtUtc` and `decisionNote`.
