# Factory transfers

Production releasing stock to dispatch, and dispatch returning it, through the holding warehouse FSRW.
The sender's post moves the stock into FSRW at once; somebody holding the destination warehouse counts
it and accepts, part-accepts or rejects it, which moves it out again. Every action is limited to the
warehouses on the account.

## Sub-features

- Queue under three tabs: Waiting for me (`view=awaiting`), Open, All; search by number, sender,
  warehouse or item
- Send drawer: From (`NocturneSelect`, the account's production or dispatch warehouses), To (fixed when
  there is one, a select for a dispatch return to a two-warehouse department), reason, products from a
  `NocturnePicker` over the source warehouse's stock
- Open drawer: lines with the batches SAP moved, a count stepper per line, Accept / Accept *n* of *m*
  (a short count needs a note), Reject (needs a note), Recall (sender only), Retry, Cancel send

- Printing (`FactoryTransferDocumentBuilder`): the open drawer's footer has "Print draft" until the
  transfer is settled (stamped DRAFT, carrying the counts typed so far) and "Print" after; the send
  drawer has "Print draft" once every line has a quantity, a loading or release sheet before anything
  is posted. Nothing is sent to the API by printing.

- Depot trucks: a DistributionOfficer picks "Load a truck for a depot" in From, a depot in To, then
  truck registration and driver (both required). An open depot order fills the lines from the dispatch
  warehouse holding most of each item. The DepotController for that depot accepts it; short lines go
  back to each line's own dispatch warehouse. A depot can also return stock from its centre or shop.

- Washbay: the WashBay role holds WASHBAY here. "WASHBAY · Washbay issue" sends crates and buckets to a
  production or dispatch warehouse or WAREH; "<warehouse> · Washbay receipt" takes them in from
  production, dispatch, RETURNS or Cheeseman at the washbay's count. Both post in one step and land
  settled (Accepted), so the page shows them under All. The picker lists CRA… and BUC… items only.

## How to get to it (user POV)

Sign in as a `ProductionOfficer` or `DispatchOfficer` and you land on `/factory-transfers`; Admin finds
it under Inventory. Both factory roles need warehouses on the account (Users → edit → Assigned
Warehouses). The dispatch manager holds `factory.transfers.accept_any` on the account. A
DistributionOfficer lands here too; a DepotController keeps its dashboard and finds the link under Inventory.

## Driving it with cdp.py

The real API posts both legs to SAP, so drive the Web against a stub API (see the
`stub-api-drives-web-without-login` memory). The stub needs `api/auth/login`, `api/auth/me`, the eight
`api/factory-transfers` routes and `api/stock/warehouse/{wh}` for the picker. Use one browser per user:
there is no `/logout` route.

```python
c.click("button.fxt-btn-primary")             # New transfer
c.eval("document.querySelector('.fxt-form .nsel-btn').click()")   # From
# pick ".nsel-item" by text, then ".npick-btn" and ".npick-item" by item name
c.type_into("input[aria-label='Quantity of YOG500']", "20")
c.type_into("#fxt-reason", "End of shift 2 release")
c.click(".ops-drawer-foot .fxt-dconfirm")
```

**Proof it worked:** the snackbar names the new `FT-` number, the row reads "waiting for DISPYOG" for
the sender and "yours to count" for the receiver, and the stub's `/__requests` log shows the send body
(source, destination, reason, a `clientRequestId`) and then the decision body with the counted
quantities. After a short accept the drawer reads Part-accepted.

**Proving a print:** swap the print function for a recorder before clicking —
`window.__printed=[]; window.printReportHtml = h => window.__printed.push(h)` — then assert on the HTML
the button produced. Headless never shows a print dialog. Use made-up warehouse codes in the stub
(e.g. `VRFYPRO`) so the stock rows its sync caches in `CachedWarehouseStocks` / `CacheSyncInfo`
(`WarehouseStock_<wh>`) can be deleted exactly afterwards. Stub + driver:
`artifacts/verify/20261106-144910-factory-transfer-print/` (19 checks).

## Gotchas

- `Value="x"` on a string component parameter is the literal text "x" — bind with `Value="@x"`. The
  first build of this page had both pickers bound to their own field names.
- The API's half (scope, routes, two legs, lost-reply adoption) is proven by `FactoryTransferTests`,
  not by this page; a stub cannot show it.
- Depot flow: `scratchpad/verify/drive_depot.py` in the session that built it. The stub also needs
  `api/factory-transfers/depot-orders` and stock for DISPYOG and DISPICE. Its stock sync writes into
  `CachedWarehouseStocks`, so delete the stub rows afterwards.
- Washbay flow: `drive_washbay.py` and `washbay_stub.py` (26 checks; copies kept with the run's evidence under
  `artifacts/verify/`, 2026-12-17). The stub needs a WashBay user, `api/stock/warehouse/{wh}/paged` (the
  picker's first sync reads the paged route, not the whole-warehouse one), and every send needs a reason or
  its button stays disabled. Stock rows land in `CachedWarehouseStocks` and `CacheSyncInfo`: note what is
  there for the warehouses first and put it back afterwards.
- A washbay move is one leg, settled as it posts: the row reads "posted by", the drawer and print show one
  "SAP transfer" and no Held in, SAP in or Accepted by.
