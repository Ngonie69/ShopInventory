# Approvals inbox

`/approvals`, first link under Dashboard for Admin, StockController, DepotController, WashBay and ShopStock.
Everything waiting on the signed-in person, from eleven queues, oldest first. Each queue also has its own page;
the inbox calls the same commands, so a change to one of those commands is in scope here too.

## What it reads

One source class per queue in `ShopInventory.Web/Features/Approvals/Sources/`. Each is read on its own: with SAP
away, the credit notes, held transfers and transfer requests are named in a banner and the rest still works.
A count ends in `+` when something could not be read, and is `–` when nothing could.

## Driving it

- Rows are `.apv-row`; the open request is `.apv-pane`; its buttons are in `.apv-foot`.
- Scope a click on "Approve" to `.apv-foot button`: the "Approved, not added" tab starts with the same word.
- Wait for `.apv-read-at` to say `Updated at` before reading counts. No request opens by itself until every
  source has answered.
- On a phone (under 960 px) the list and the request take turns; `.apv.is-open` is the request.

## Proof

- Turn down with no reason: `Enter a reason before turning this down.`, and nothing is sent.
- Approve: `.apv-notice` carries the server's message, the row leaves, the next request opens and
  "Decided today" goes up by one.
- A write-off or a till credit asks a second time before it approves.
- A market breakage can be turned down but has no Approve button: it is confirmed by counting it.
- A till write-off SAP refused stays in the list with the reason, and can be approved again.
