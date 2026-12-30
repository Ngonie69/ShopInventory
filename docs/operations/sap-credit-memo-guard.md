# SAP credit memo guard

Stops an A/R credit memo from being added in SAP B1, from any client, when ZIMRA would refuse it. The
main case is a credit memo worth more than is left on the invoice it credits.

Files: [`scripts/sap-credit-memo-guard/`](../../scripts/sap-credit-memo-guard/)

| File | What it does |
|---|---|
| `01-KEF_CREDIT_MEMO_CHECK.sql` | Creates the check as its own procedure. Read-only. Does nothing on its own. |
| `02-TransactionNotification-call.sql` | The block to paste into `SBO_SP_TransactionNotification`. This switches the guard on. |
| `03-Replay-KEF_CREDIT_MEMO_CHECK.sql` | Read-only. Lists the past credit memos the check would have refused. |
| `Test-CreditMemoGuard.ps1` | Adds two test drafts in a TEST company through the Service Layer: one must be refused, one accepted. Deletes them afterwards. |

## Why

The fiscal console refused two credit notes on 9 Nov 2026 with `RCPT035`: the credit
notes against an invoice may not add up to more than the invoice.

Both were keyed in the B1 client by copying a crate line from the invoice and then typing more crate
lines by hand:

| Credit note | Copied from the invoice | Typed by hand | Total | Left on the invoice |
|---|---|---|---|---|
| A | 22 × CRA002 from the invoice | 5 × CRA002 | 311.85 | 265.65 |
| B | 4 × CRA002 from the invoice | 3 + 3 × CRA002 | 115.50 | 46.20 (34.65 already credited) |

SAP stops a **copied** line going past the invoice's open quantity. A **typed** line isn't linked to
anything, and a credit memo with nothing copied is linked only by the number in Customer Ref. No. So
SAP lets the credit memo go past the invoice. Nothing in B1 blocks it.

Measured on `KEFALOS_USD_NEW2` on 10 Nov 2026, over the 2,813 credit memos dated from 1 Oct (not
cancelled), resolving each one's invoice the way the platform did then: copied lines first. The rule is
now Customer Ref. No. first (see below), so a replay today will not give exactly these counts. Memos
copied from one invoice but naming another of the customer's invoices are now weighed against the
named one.

| Credit memos | Count | Guard |
|---|---|---|
| Copied from one invoice, within it (incl. 335 with typed crate lines) | 2,206 | allowed |
| Copied from one invoice, **over what was left on it** | **143** | refused, 70003 |
| Nothing copied, Customer Ref. No. is the customer's invoice, within it | 420 | allowed |
| Nothing copied, **over the invoice in Customer Ref. No.** | **9** | refused, 70003 |
| Nothing copied, Customer Ref. No. is **another customer's** invoice | 18 | refused, 70004 |
| Nothing copied, Customer Ref. No. **blank or not a number** | 16 | refused, 70004 |
| Nothing copied, Customer Ref. No. is **no invoice at all** | 1 | refused, 70004 |
| Copied from more than one invoice, or in another currency | 0 | refused, 70001 / 70002 |

That is 187 refusals in six weeks (6.6%), and every one is a credit note the fiscal platform would
refuse anyway. Of the 143 over-credits, most had typed crate lines. The rest had every line copied,
but earlier credit memos had already used up most of the invoice. Four SAP users raised
nearly all the copied over-credits, and two others most of the Customer Ref. No. problems.
Earlier credits dated before 1 Oct were not counted, so the refusals against older invoices are, if
anything, under-counted.

## What it refuses

It checks a credit memo when it is **added** (object 14) and a credit memo **draft** when it is added
or changed (object 112). The draft check is what stops the wash bay when they send a draft for approval,
not hours later when it is added.

### Which invoice a credit memo is against

The same rule the fiscal platform uses to file it (`SapCreditNoteLinkResolver` in the Fiscalisation
repo, since 20 Nov 2026), and ShopInventory uses to weigh and fiscalise an approved draft
(`SapCreditNoteOriginalInvoice`). The three must agree. If they don't, the guard checks one invoice and
the credit note is filed against another.

1. **Customer Ref. No. (`NumAtCard`) first.** When it is the number of exactly one A/R invoice of the
   same customer that is not cancelled, that is the invoice, whatever the lines were copied from. Users
   type the invoice they are correcting there, and copy lines from whichever invoice had them.
2. **Otherwise, lines copied from one A/R invoice:** that invoice.
3. **Otherwise refused:** copied from several invoices (70001), or nothing copied and Customer Ref. No.
   naming none of the customer's invoices (70004).

So a credit note copied from 820986 with 820933 in Customer Ref. No. is checked, and fiscalised,
against 820933 when that is one of the customer's invoices, and against 820986 when it is not.

| Code | Refused when | Message the user sees in B1 |
|---|---|---|
| 70001 | Customer Ref. No. names no invoice of the customer, and lines are copied from more than one invoice | `KEF: this credit note copies from 2 invoices. ZIMRA takes one invoice per credit note: raise a separate credit note for each invoice.` |
| 70002 | the currency differs from the invoice's | `KEF: this credit note is in ZiG but invoice 100234 is in USD. A credit note must be in its invoice's currency.` |
| 70003 | the total is over what is left on the invoice | `KEF: 311.85 is more than is left on invoice 100234: 265.65 invoiced, 0.00 already credited, 265.65 left. Reduce the credit note.` When an earlier credit note is for the same amount, the message ends by naming it instead: `Credit note 100567 is for the same amount: if this replaces it, cancel it first.` Otherwise it names the latest one. |
| 70004 | nothing is copied, and Customer Ref. No. is not exactly one invoice of this customer | `KEF: nothing is copied from an invoice, and Customer Ref. No. 'CRATES' is not an invoice of C00123. Use Copy From, or put the invoice number in Customer Ref. No.` (or, when the customer has two invoices with that number: `… Create the credit note with Copy From on the invoice instead.`) |

"Already credited" is the total of every credit memo added before this one that the platform would file
against the same invoice, each one's invoice picked by the same rule, not counting cancelled ones. A
memo copied from this invoice that names another of the customer's invoices in Customer Ref. No. counts
against that other invoice, not this one. Amounts are in the invoice's currency and compared to the cent.

**Not refused:**
- **Typed lines next to copied ones.** They are allowed, and their amount counts toward the total.
  Crates can still be credited this way as long as the invoice has room.
- **Updates to a credit memo already added**, so remarks can still be edited on old ones.
- **Credits ShopInventory has already filed with ZIMRA** (Customer Ref. No. starting `DCN-`). It files the
  credit first and posts the memo to SAP afterwards, so refusing the memo would leave a credit at ZIMRA
  that SAP never gets. They still count against the invoice for the next credit memo.

When a user is refused, the fix is to lower the quantity, or split the credit across the invoices the
goods came from. A credit note copied from each invoice in turn is always accepted while that invoice
has room.

**Replacing a credit note: cancel the old one first**, then raise the new one. The other way round, the old
one still counts and the new one is refused. That is what the message is asking for when it names a credit
note for the same amount. In December 2026 an invoice was credited in full a second time this way, because
the credit note being replaced was still live, and nothing in SAP stopped it. The user would have seen:
`KEF: 500.00 is more than is left on invoice 100234: 500.00 invoiced, 500.00 already credited, 0.00 left. Credit note 100567 is for the same amount: if this replaces it, cancel it first.`

ShopInventory's approval add goes through the same procedure: adding a draft from
`/credit-note-approvals` is a credit memo add in SAP. `AddApprovedCreditNoteHandler` already passes
SAP's refusal text through as `SapRejected`, so the page should show the `KEF:` sentence. Not yet seen.
Check it on TEST_3 after step 4.

## Installing

Do this in `KEFALOS_TEST_3` first, then `KEFALOS_USD_NEW2`. It needs a HANA user that may create
procedures in the company schema (the B1 DB user or SYSTEM), using HANA Studio, DBeaver or `hdbsql`.

1. **Back up the current `SBO_SP_TransactionNotification`.** Save its definition to a file:
   ```sql
   SELECT DEFINITION FROM PROCEDURES
    WHERE SCHEMA_NAME = 'KEFALOS_TEST_3' AND PROCEDURE_NAME = 'SBO_SP_TransactionNotification';
   ```
2. `SET SCHEMA "KEFALOS_TEST_3";` then run `01-KEF_CREDIT_MEMO_CHECK.sql`.
3. Run `03-Replay-KEF_CREDIT_MEMO_CHECK.sql`. It only reads. On production, first fill in and run the two
   commented `CALL`s with the DocEntries of credit notes A and B: both must answer 70003 with the
   265.65 / 46.20 figures above. The 10 Nov replay found about 187 rows from 1 Oct
   (152 × 70003, 35 × 70004) under the old copied-lines-first rule. Customer Ref. No. first moves some
   memos to another invoice, so expect a somewhat different count. A large gap (half, or double) means
   something is wrong: stop and find out why before step 4.
   A replay on 30 Dec 2026, over an export of the year's memos, refused 301 of the 6,390 dated from 1 Oct as
   70003, 42 of them in December. It could not count 70004 fully, because the export lacks some invoices.
   On TEST_3, leave the two `CALL`s out.
4. **Switch it on.** Open the procedure, paste the block from `02-TransactionNotification-call.sql`
   just before its final `select :error, :error_message FROM dummy;`, and re-create the procedure.
   Leave everything else in it unchanged.
5. **Prove it.** Run this from a machine that reaches the Service Layer:
   ```powershell
   .\scripts\sap-credit-memo-guard\Test-CreditMemoGuard.ps1 -ServiceLayerUrl https://10.10.10.6:50000/b1s/v1 -CompanyDB KEFALOS_TEST_3 -UserName manager
   ```
   It tries six drafts: three that must be refused (copied plus typed over the invoice, nothing copied
   but over the invoice named in Customer Ref. No., and nothing copied with a reference that is no
   invoice) and three that must go through, one of them over the invoice but marked `DCN-` as a credit
   ShopInventory has already filed. When the customer has a smaller invoice it can use, it tries
   a seventh: one unit copied from the test invoice (within it) with the smaller invoice in Customer Ref.
   No. It must be refused, because it is weighed against the invoice Customer Ref. No. names. Before
   step 4 the refusals report `FAIL … HTTP 201`, because SAP accepts them. Seen on 10 Nov 2026: 1.56 and
   1.15 drafts against a 0.41 invoice. After step 4 every case must report `PASS`. It deletes every draft
   it added, and refuses to run against a company without `TEST` in the name.
6. In the B1 client on TEST_3, copy a line from an invoice into a credit memo, type in an extra line
   worth more than the invoice, and press Add. B1 must show the `KEF:` message. Then, still on TEST_3:
   - Add a credit note for a whole invoice, then a second one with the invoice's number in Customer Ref. No.
     and the same amount. The second must be refused, naming the first.
   - Cancel the first. SAP must allow it. Add the second again: it must now go through.
   - Send a credit note within its invoice for approval, approve it and add it. All three must work.
   - Send another for approval, then use up the invoice with a separate credit note, and **reject** the
     waiting one. If SAP refuses the rejection with a `KEF:` message, stop: users would be unable to clear
     such a draft, so take `U` out of the object 112 test in `01` first.
7. Repeat steps 1 to 4 on `KEFALOS_USD_NEW2`, then tell the wash bay and accounts users what the
   message means.

## Switching it off

Delete the block between `-- KEF credit memo guard` and `-- end KEF credit memo guard` from
`SBO_SP_TransactionNotification` and re-create it. Or restore the definition saved in step 1.
`KEF_CREDIT_MEMO_CHECK` can stay; nothing calls it once the block is gone.

## Not covered here

- **A repeat that still fits.** A return keyed twice against an invoice with room for both is accepted. The
  guard weighs totals, and two equal returns can be genuine.
- **Changing Customer Ref. No. on a credit memo already added.** Only adding is checked. The fiscal console
  weighs the memo again when it is printed.
- **Invoices posted again in September 2026** under a new number. Credits against the old number are not
  counted; the console does count them.
- The **187 past credit memos** the guard would have refused are already in SAP. Each one that reaches
  the fiscal console will be refused the same way. They need an accounts decision: cancel and re-key
  them within the invoice (or against the right customer's invoice), or write them off in the console.
  The replay script's list is the worklist.
- **A draft that goes over while it waits.** The guard checks a draft when it is raised. If another
  credit memo is added against the same invoice before the draft is approved, the draft is now over,
  and is refused only at the add (by ShopInventory first, then by this guard's object-14 check).
  The approval drawer in ShopInventory shows what is left on the invoice, so the wash bay sees it
  before approving.
- **Credits SAP does not hold.** The guard counts SAP credit memos only. For an invoice REVMax filed,
  ZIMRA also holds the credits REVMax filed itself, and some have no SAP memo behind them (the fiscal
  console's Legacy originals page shows them under "Credited"). HANA cannot ask the fiscal console, so
  the guard can let such a draft through. ShopInventory's approval drawer and add check do count them:
  they ask the console's `GET /api/receipts/credit-standing` (the preflight's own figure) and add the
  SAP memos it has not fiscalised yet. The console also reads the total ZIMRA's page shows credited, so a
  REVMax credit with no document anywhere counts too. That part may be the same SAP memos, so the larger
  of the two is counted, never both. The console's preflight refuses anything still over before ZIMRA
  sees it.
