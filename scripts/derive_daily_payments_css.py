"""Derive daily-payments.css from shops.css.

/reports/desktop-sales/payments is the same kind of page as /shops: a header,
a filter bar, a segmented control, a table with chips, and a modal holding a
form of pickers. shops.css already dresses every one of those, on the shared
nocturne-tokens.css palette and in both themes, so none of it is written again
by eye. This copies it whole and renames the `shop` prefix to `dpy`, so the two
sheets stay independent, then appends what this page has and /shops does not:
the run-status strip, the attention cards, the totals, the ledger grouped by
day and run, the account cards, and the right-hand drawers.

The copy is whole rather than filtered (derive_shops_css.py filters): shops.css
is small, it carries its own @media and @keyframes blocks, and a filter that
does not understand nesting is how a narrow-screen rule once escaped its media
query. A rule this page never matches costs a few bytes; a rule that escapes its
query costs a layout.

Run from the repo root. Deterministic: re-running reproduces the file exactly.
Edit this script, never the generated sheet.
"""

import pathlib
import re

CSS = pathlib.Path("ShopInventory.Web/wwwroot/css")
SRC = CSS / "shops.css"
DST = CSS / "daily-payments.css"

HEADER = """/* ==========================================================================
   Daily incoming payments — Nocturne

   /reports/desktop-sales/payments: the one incoming payment each business
   partner gets per day for its till, vending and van invoices, the invoices
   each one settles, and the G/L accounts each partner's payment posts to.
   `dpy-` is not shared with any other sheet.

   GENERATED FILE. Do not hand-edit: regenerate with

       python scripts/derive_daily_payments_css.py

   run from the repo root. Everything above the page footer is shops.css with
   its prefix renamed, so it follows that sheet's palette and both themes
   through nocturne-tokens.css and has no `.dark-theme` block of its own.
   ========================================================================== */

"""

FOOTER = """


/* ── This page ───────────────────────────────────────────────────────────
   What /shops does not have. Every colour resolves through the --dpy-*
   aliases above, so both themes follow from nocturne-tokens.css.

   Built from the "Daily Incoming Payments redesign" canvas: a run-status
   strip, the payments that need a person, totals, a ledger grouped by day
   and run, and a right-hand drawer for one payment or one partner's
   accounts. The drawers sit outside `.dpy` on `.dpy-overlay`, so every rule
   they use is written for that root too.
   ────────────────────────────────────────────────────────────────────────── */

.dpy,
.dpy-overlay {
    --dpy-warn-bg: var(--noct-warn-bg);
    --dpy-warn-edge: var(--noct-warn-edge);
    --dpy-warn-ink: var(--noct-warn-ink);
    --dpy-shadow-lg: var(--noct-shadow-lg);
}

/* ── Shared bits the drawers need too ──────────────────────────────────── */

.dpy-overlay .dpy-chip {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    padding: 2px 9px;
    border-radius: 999px;
    font-size: 0.71rem;
    font-weight: 600;
    letter-spacing: 0.02em;
    white-space: nowrap;
}

.dpy-overlay .dpy-chip-good {
    background: rgba(var(--dpy-fam-good-rgb), .13);
    color: var(--dpy-fam-good);
}

.dpy-overlay .dpy-chip-bad {
    background: rgba(var(--dpy-fam-bad-rgb), .13);
    color: var(--dpy-fam-bad);
}

.dpy-overlay .dpy-chip-neutral {
    background: rgba(var(--dpy-fam-neutral-rgb), .12);
    color: var(--dpy-fam-neutral);
}

.dpy .dpy-chip-warn,
.dpy-overlay .dpy-chip-warn {
    color: var(--dpy-fam-warn);
    background: rgba(var(--dpy-fam-warn-rgb), .12);
}

.dpy-overlay .dpy-num {
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
}

.dpy-overlay .dpy-primary {
    font-weight: 500;
}

.dpy .dpy-mono,
.dpy-overlay .dpy-mono {
    font-family: var(--dpy-mono);
    font-size: 12.5px;
}

.dpy .dpy-acct,
.dpy-overlay .dpy-acct {
    font-family: var(--dpy-mono);
    font-size: 12px;
    color: var(--dpy-ink-2);
}

.dpy .dpy-sub,
.dpy-overlay .dpy-sub {
    display: block;
    font-size: 12px;
    color: var(--dpy-mute);
}

.dpy .dpy-faint,
.dpy-overlay .dpy-faint {
    color: var(--dpy-faint);
}

.dpy .dpy-strong {
    font-weight: 600;
}

.dpy .dpy-mail-ok {
    color: var(--dpy-fam-good);
}

.dpy .dpy-mail-bad {
    color: var(--dpy-fam-bad);
}

/* A status dot: posting on or paused, an email sent or failed. */
.dpy .dpy-dot,
.dpy-overlay .dpy-dot {
    display: inline-block;
    flex: none;
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: var(--dpy-fam-neutral);
}

.dpy .dpy-dot.is-good,
.dpy-overlay .dpy-dot.is-good {
    background: var(--dpy-fam-good);
}

.dpy .dpy-dot.is-warn,
.dpy-overlay .dpy-dot.is-warn {
    background: var(--dpy-fam-warn);
}

.dpy .dpy-dot.is-bad,
.dpy-overlay .dpy-dot.is-bad {
    background: var(--dpy-fam-bad);
}

/* The cash and electronic keys. Cash is the accent and electronic the info
   blue, which differ in lightness as well as hue in both schemes. */
.dpy .dpy-key,
.dpy-overlay .dpy-key {
    display: inline-block;
    flex: none;
    width: 8px;
    height: 8px;
    margin-right: 7px;
    border-radius: 2px;
    vertical-align: 1px;
}

.dpy .dpy-key-cash,
.dpy-overlay .dpy-key-cash {
    background: var(--dpy-accent);
}

.dpy .dpy-key-el,
.dpy-overlay .dpy-key-el {
    background: var(--dpy-fam-info);
}

.dpy-overlay .dpy-key-mixed {
    background: linear-gradient(90deg, var(--dpy-accent) 50%, var(--dpy-fam-info) 50%);
}

.dpy .dpy-split,
.dpy-overlay .dpy-split {
    display: flex;
    height: 6px;
    border-radius: 3px;
    overflow: hidden;
    background: var(--dpy-field-bg);
}

.dpy-overlay .dpy-split-lg {
    height: 8px;
    border-radius: 4px;
}

.dpy .dpy-split-cash,
.dpy-overlay .dpy-split-cash {
    background: var(--dpy-accent);
}

.dpy .dpy-split-el,
.dpy-overlay .dpy-split-el {
    flex: 1;
    background: var(--dpy-fam-info);
}

/* Tones for the attention icons and the drawer's problem box. */
.dpy .dpy-tone-bad,
.dpy-overlay .dpy-tone-bad {
    --dpy-tone: var(--dpy-fam-bad);
    --dpy-tone-rgb: var(--dpy-fam-bad-rgb);
}

.dpy .dpy-tone-warn,
.dpy-overlay .dpy-tone-warn {
    --dpy-tone: var(--dpy-fam-warn);
    --dpy-tone-rgb: var(--dpy-fam-warn-rgb);
}

.dpy .dpy-tone-info,
.dpy-overlay .dpy-tone-info {
    --dpy-tone: var(--dpy-fam-info);
    --dpy-tone-rgb: var(--dpy-fam-info-rgb);
}

.dpy .dpy-tone-neutral,
.dpy-overlay .dpy-tone-neutral {
    --dpy-tone: var(--dpy-fam-neutral);
    --dpy-tone-rgb: var(--dpy-fam-neutral-rgb);
}

/* ── Per-partner switch: whether a partner gets its daily payment ───────
   Built like Settings' switch, on this sheet's tokens: divider-bordered
   track, accent when on. The checkbox stays in the DOM for keyboard and
   screen readers; only its box is hidden. */

.dpy .dpy-switch {
    display: inline-flex;
    align-items: center;
    gap: var(--dpy-s2);
    cursor: pointer;
    font-size: 12.5px;
    color: var(--dpy-mute);
    user-select: none;
    white-space: nowrap;
}

.dpy .dpy-switch input {
    position: absolute;
    opacity: 0;
    width: 0;
    height: 0;
    pointer-events: none;
}

.dpy .dpy-switch-track {
    position: relative;
    width: 34px;
    height: 18px;
    flex: none;
    border-radius: 9px;
    border: 1px solid var(--dpy-divider);
    background: rgba(var(--dpy-fam-neutral-rgb), .12);
    transition: background .18s, border-color .18s;
}

.dpy .dpy-switch-track::after {
    content: '';
    position: absolute;
    top: 2px;
    left: 2px;
    width: 12px;
    height: 12px;
    border-radius: 50%;
    background: var(--dpy-mute-2);
    transition: transform .18s, background .18s;
}

.dpy .dpy-switch:hover .dpy-switch-track {
    border-color: var(--dpy-accent);
}

.dpy .dpy-switch input:checked + .dpy-switch-track {
    background: rgba(var(--dpy-accent-rgb), .28);
    border-color: var(--dpy-accent);
}

.dpy .dpy-switch input:checked + .dpy-switch-track::after {
    transform: translateX(16px);
    background: var(--dpy-accent);
}

.dpy .dpy-switch input:checked ~ .dpy-switch-text {
    color: var(--dpy-ink);
}

.dpy .dpy-switch input:focus-visible + .dpy-switch-track {
    outline: 2px solid var(--dpy-accent);
    outline-offset: 2px;
}

.dpy .dpy-switch input:disabled + .dpy-switch-track {
    opacity: .5;
}

.dpy .dpy-switch-text {
    min-width: 22px;
}

/* Turning a partner on starts paying its invoices that day, so it asks first. */
.dpy .dpy-switch-confirm {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: var(--dpy-s1);
    max-width: 210px;
    font-size: 12px;
    color: var(--dpy-mute);
    /* The table's cells do not wrap; the question may, so it never widens the column. */
    white-space: normal;
}

.dpy .dpy-switch-confirm-actions {
    display: flex;
    gap: var(--dpy-s1);
}

.dpy .dpy-switch-confirm .dpy-btn {
    padding: 3px 10px;
    font-size: 12px;
}

/* A link that switches tab rather than navigating: a button wearing the
   look of the link beside it. */
.dpy .dpy-link-btn {
    background: none;
    border: 0;
    padding: 0;
    font: inherit;
    cursor: pointer;
}

.dpy .dpy-run-meta .dpy-link-btn {
    color: var(--dpy-accent-text);
    text-decoration: underline;
}

/* ── Notices: posting paused, partners held for accounts ──────────────── */

.dpy .dpy-paused,
.dpy .dpy-held {
    display: flex;
    align-items: center;
    gap: var(--dpy-s4);
    padding: 13px 18px;
    border-radius: var(--dpy-r-lg);
    background: var(--dpy-warn-bg);
    border: 1px solid var(--dpy-warn-edge);
    color: var(--dpy-warn-ink);
}

.dpy .dpy-paused > i,
.dpy .dpy-held > i {
    font-size: 18px;
    flex: none;
}

.dpy .dpy-paused-text {
    display: flex;
    flex-direction: column;
    gap: 2px;
    /* Wide enough to hold its line: on a phone the link or buttons wrap below it instead. */
    flex: 1 1 240px;
    min-width: 0;
    font-size: 13px;
    text-wrap: pretty;
}

.dpy .dpy-paused-text strong {
    font-weight: 600;
    font-size: 14px;
}

.dpy .dpy-paused-link {
    color: var(--dpy-warn-ink);
    font-weight: 600;
    white-space: nowrap;
    text-decoration: underline;
}

.dpy .dpy-held-actions {
    display: flex;
    flex-wrap: wrap;
    gap: var(--dpy-s2);
}

.dpy .dpy-held .dpy-btn {
    color: var(--dpy-warn-ink);
    border-color: var(--dpy-warn-edge);
}

/* ── Run status ────────────────────────────────────────────────────────── */

.dpy .dpy-runs {
    display: grid;
    grid-template-columns: repeat(3, minmax(0, 1fr));
    border: 1px solid var(--dpy-rule);
    border-radius: var(--dpy-r-lg);
    background: var(--dpy-wash);
}

.dpy .dpy-run {
    display: flex;
    flex-direction: column;
    gap: 3px;
    padding: 14px 20px;
    min-width: 0;
}

.dpy .dpy-run + .dpy-run {
    border-left: 1px solid var(--dpy-rule);
}

.dpy .dpy-run-label {
    font-size: 12px;
    font-weight: 500;
    color: var(--dpy-mute-3);
}

.dpy .dpy-run-value {
    display: flex;
    align-items: center;
    gap: 8px;
    font-size: 15px;
    font-weight: 600;
    color: var(--dpy-ink);
}

.dpy .dpy-run-meta {
    font-size: 12px;
    color: var(--dpy-mute-2);
}

.dpy .dpy-run-meta a {
    margin-left: 6px;
    color: var(--dpy-accent-text);
}

/* ── Tabs ──────────────────────────────────────────────────────────────── */

.dpy .dpy-tabbar {
    display: flex;
    gap: 4px;
    border-bottom: 1px solid var(--dpy-rule);
}

.dpy .dpy-tab {
    display: inline-flex;
    align-items: center;
    height: 40px;
    margin-bottom: -1px;
    padding: 0 14px;
    border: 0;
    border-bottom: 2px solid transparent;
    background: transparent;
    font: 500 13.5px 'Inter', system-ui, sans-serif;
    color: var(--dpy-mute-2);
    cursor: pointer;
}

.dpy .dpy-tab:hover:not(.is-on) {
    color: var(--dpy-ink-2);
}

.dpy .dpy-tab.is-on {
    color: var(--dpy-ink);
    font-weight: 600;
    border-bottom-color: var(--dpy-accent);
}

.dpy .dpy-section-head {
    display: flex;
    align-items: baseline;
    flex-wrap: wrap;
    gap: 4px 10px;
}

.dpy .dpy-section-head h3 {
    font-size: 15px;
    font-weight: 600;
    color: var(--dpy-ink);
}

.dpy .dpy-section-head span {
    font-size: 12px;
    color: var(--dpy-mute-3);
}

/* ── Needs attention ───────────────────────────────────────────────────── */

.dpy .dpy-attn,
.dpy .dpy-lands {
    display: flex;
    flex-direction: column;
    gap: var(--dpy-s3);
}

.dpy .dpy-attn-grid {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(320px, 1fr));
    gap: var(--dpy-s4);
}

.dpy .dpy-attn-card {
    display: flex;
    align-items: center;
    gap: 12px;
    padding: 12px 14px;
    border: 1px solid var(--dpy-rule);
    border-radius: var(--dpy-r-lg);
    background: var(--dpy-surface);
}

.dpy .dpy-attn-icon {
    display: grid;
    place-items: center;
    flex: none;
    width: 32px;
    height: 32px;
    border-radius: var(--dpy-r-md);
    color: var(--dpy-tone);
    background: rgba(var(--dpy-tone-rgb), .14);
}

.dpy .dpy-attn-text {
    display: flex;
    flex-direction: column;
    gap: 1px;
    flex: 1;
    min-width: 0;
}

.dpy .dpy-attn-title {
    font-weight: 600;
    color: var(--dpy-ink);
}

.dpy .dpy-attn-meta {
    font-size: 12px;
    color: var(--dpy-mute-2);
}

.dpy .dpy-attn-card .dpy-btn {
    border-color: var(--dpy-field-edge);
    flex: none;
}

.dpy .dpy-attn-more {
    font-size: 12px;
    color: var(--dpy-mute-3);
}

/* ── Filters and totals ────────────────────────────────────────────────── */

.dpy .dpy-filter-bar {
    align-items: flex-end;
}

.dpy .dpy-filter-bar .ndf,
.dpy .dpy-filter-bar .nsel {
    min-width: 150px;
}

.dpy .dpy-filter-field {
    display: flex;
    flex-direction: column;
    gap: 4px;
    font-size: 11px;
    color: var(--dpy-mute);
    text-transform: uppercase;
    letter-spacing: .04em;
}

.dpy .dpy-filter-field .dpy-seg-btn {
    text-transform: none;
    letter-spacing: 0;
}

.dpy .dpy-result {
    padding-bottom: 9px;
}

.dpy .dpy-kpis {
    display: grid;
    grid-template-columns: 1.6fr repeat(4, minmax(0, 1fr));
    gap: var(--dpy-s4);
}

.dpy .dpy-kpi {
    display: flex;
    flex-direction: column;
    gap: 5px;
    padding: 14px 18px;
    border: 1px solid var(--dpy-rule);
    border-radius: var(--dpy-r-lg);
    background: var(--dpy-surface);
    min-width: 0;
}

.dpy .dpy-kpi-label {
    display: flex;
    align-items: baseline;
    font-size: 12px;
    font-weight: 500;
    color: var(--dpy-mute-3);
}

.dpy .dpy-kpi-value {
    font-size: 20px;
    font-weight: 600;
    font-variant-numeric: tabular-nums;
    color: var(--dpy-ink);
}

.dpy .dpy-kpi-lead .dpy-kpi-value {
    font-size: 26px;
    letter-spacing: -.01em;
}

.dpy .dpy-kpi-value.is-bad {
    color: var(--dpy-fam-bad);
}

.dpy .dpy-kpi-meta {
    font-size: 12px;
    color: var(--dpy-mute-2);
}

/* ── The ledger ────────────────────────────────────────────────────────── */

/* Dates, references, money and account codes never wrap: a wrapped day or amount reads as two
   values. Only the partner name may, and it gets enough room not to break mid-word. */
.dpy .dpy-table th,
.dpy .dpy-table td {
    white-space: nowrap;
}

.dpy .dpy-table td.dpy-wrap {
    white-space: normal;
    min-width: 180px;
    max-width: 280px;
}

.dpy .dpy-table .dpy-num {
    text-align: right;
    font-variant-numeric: tabular-nums;
}

.dpy .dpy-table td .dpy-chip-warn {
    margin-left: 6px;
}

.dpy .dpy-ledger tbody + tbody .dpy-day-row td {
    border-top: 1px solid var(--dpy-divider);
}

/* The ledger's columns are fixed, so a day's and a run's totals sit in the same columns as the
   payments beneath them, and every heading lines up with its figures. Money and counts align
   right; G/L codes and SAP numbers are identifiers and align left. The partner takes the rest,
   and the table scrolls sideways in its box rather than squeezing a column. */
.dpy .dpy-ledger {
    table-layout: fixed;
    min-width: 960px;
}

.dpy .dpy-ledger .dpy-col-money { width: 112px; }
.dpy .dpy-ledger .dpy-col-total { width: 112px; }
.dpy .dpy-ledger .dpy-col-gl { width: 136px; }
.dpy .dpy-ledger .dpy-col-sap { width: 112px; }
.dpy .dpy-ledger .dpy-col-count { width: 92px; }
.dpy .dpy-ledger .dpy-col-status { width: 128px; }
.dpy .dpy-ledger .dpy-col-mail { width: 44px; }

/* As specific as `.dpy .dpy-table thead th` and `tbody td` above, and later, so every row of the
   ledger, headings included, has the same 12px gutters. Unequal gutters put a figure off its heading. */
.dpy .dpy-ledger thead th,
.dpy .dpy-ledger tbody td {
    padding-left: 12px;
    padding-right: 12px;
}

.dpy .dpy-ledger td {
    overflow: hidden;
    text-overflow: ellipsis;
}

/* A long status ("Held: switched off") wraps inside its chip rather than being cut off. */
.dpy .dpy-ledger td .dpy-chip {
    white-space: normal;
}

.dpy .dpy-ledger td.dpy-wrap {
    min-width: 0;
    max-width: none;
}

.dpy .dpy-ledger .dpy-ident {
    font-variant-numeric: tabular-nums;
    color: var(--dpy-ink-2);
}

/* A day is one row of the same columns: the toggle in the first cell, its totals under the
   payments' totals. The whole row opens it; the button is there for the keyboard. */
.dpy .dpy-ledger .dpy-day-row {
    cursor: pointer;
}

.dpy .dpy-ledger .dpy-day-row td {
    padding-top: 14px;
    padding-bottom: 14px;
    color: var(--dpy-mute);
}

.dpy .dpy-ledger .dpy-day-row td.dpy-day-cell {
    padding: 0;
}

.dpy .dpy-ledger .dpy-day {
    padding: 0 12px;
}

.dpy .dpy-ledger .dpy-day-row:hover td {
    background: var(--dpy-hover);
}

.dpy .dpy-table .dpy-run-row:hover td {
    background: transparent;
}

.dpy .dpy-day {
    display: flex;
    align-items: center;
    gap: 12px;
    width: 100%;
    min-height: 52px;
    padding: 0 16px;
    border: 0;
    background: transparent;
    font: inherit;
    color: var(--dpy-ink);
    text-align: left;
    cursor: pointer;
}

.dpy .dpy-day-caret {
    width: 16px;
    color: var(--dpy-mute-3);
    transition: transform .15s ease;
}

.dpy .dpy-day-caret.is-open {
    transform: rotate(90deg);
}

.dpy .dpy-day-label {
    font-size: 15px;
    font-weight: 600;
}

.dpy .dpy-day-count {
    font-size: 13px;
    color: var(--dpy-mute-2);
    font-variant-numeric: tabular-nums;
}

.dpy .dpy-ledger .dpy-day-row td.dpy-day-total {
    font-weight: 600;
    color: var(--dpy-ink);
}

.dpy .dpy-day-posted {
    font-size: 12.5px;
    color: var(--dpy-mute-2);
}

.dpy .dpy-table .dpy-run-row td {
    padding: 7px 16px 7px 44px;
    font-size: 12px;
    color: var(--dpy-mute-3);
    background: var(--dpy-hover);
}

/* In the ledger a run row has the payments' columns too: only its label is indented. */
.dpy .dpy-ledger .dpy-run-row td {
    padding: 8px 12px;
    font-size: 12.5px;
    color: var(--dpy-mute);
}

/* The run label and the partner start where the day's label does: past the 12px gutter, the
   16px caret and its 12px gap. */
.dpy .dpy-ledger .dpy-run-row td:first-child {
    padding-left: 40px;
}

.dpy .dpy-run-row-label {
    margin-right: 10px;
    font-weight: 600;
    letter-spacing: .06em;
    text-transform: uppercase;
    color: var(--dpy-mute);
}

.dpy .dpy-ledger .dpy-pay-row {
    cursor: pointer;
}

.dpy .dpy-ledger .dpy-pay-row td:first-child {
    padding-left: 40px;
}

.dpy .dpy-table tr.is-selected td,
.dpy .dpy-table tr.is-selected:hover td {
    background: rgba(var(--dpy-accent-rgb), .12);
}

.dpy .dpy-pay-open {
    display: block;
    padding: 0;
    border: 0;
    background: none;
    font: inherit;
    color: inherit;
    text-align: left;
    cursor: pointer;
}

/* ── G/L accounts ──────────────────────────────────────────────────────── */

.dpy .dpy-lands-grid {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(220px, 1fr));
    gap: var(--dpy-s4);
}

.dpy .dpy-land {
    display: flex;
    flex-direction: column;
    gap: 10px;
    padding: 14px 16px;
    border: 1px solid var(--dpy-rule);
    border-radius: var(--dpy-r-lg);
    background: var(--dpy-surface);
}

.dpy .dpy-land-head {
    display: flex;
    flex-direction: column;
    gap: 1px;
}

.dpy .dpy-land-code {
    font-family: var(--dpy-mono);
    font-size: 16px;
    font-weight: 600;
    color: var(--dpy-ink);
}

.dpy .dpy-land-name {
    font-size: 12px;
    color: var(--dpy-mute-2);
}

.dpy .dpy-land-group {
    display: flex;
    flex-direction: column;
    gap: 6px;
}

.dpy .dpy-land-kind {
    display: flex;
    align-items: center;
    font-size: 11px;
    font-weight: 500;
    color: var(--dpy-mute-3);
}

.dpy .dpy-land-codes {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
}

.dpy .dpy-land-chip {
    padding: 2px 6px;
    border-radius: 5px;
    font-family: var(--dpy-mono);
    font-size: 11px;
}

.dpy .dpy-land-chip.is-cash {
    color: var(--dpy-accent-text);
    background: rgba(var(--dpy-accent-rgb), .12);
}

.dpy .dpy-land-chip.is-el {
    color: var(--dpy-fam-info);
    background: rgba(var(--dpy-fam-info-rgb), .14);
}

.dpy .dpy-land-note {
    padding-top: 8px;
    border-top: 1px solid var(--dpy-rule);
    font-size: 11.5px;
    color: var(--dpy-mute-3);
    text-wrap: pretty;
}

/* ── The drawer: one payment, or one partner's accounts ────────────────── */

.dpy-overlay.dpy-overlay-drawer {
    align-items: stretch;
    justify-content: flex-end;
    padding: 0;
    overflow: hidden;
}

.dpy-overlay .dpy-drawer {
    display: flex;
    flex-direction: column;
    width: min(540px, 100%);
    height: 100%;
    min-height: 0;
    background: var(--dpy-surface);
    box-shadow: var(--dpy-shadow-lg);
    animation: dpy-slide .2s ease;
}

.dpy-overlay .dpy-drawer-head {
    display: flex;
    flex-direction: column;
    gap: 8px;
    padding: 20px 26px 18px;
    border-bottom: 1px solid var(--dpy-rule);
}

.dpy-overlay .dpy-drawer-top {
    display: flex;
    align-items: center;
    gap: 10px;
}

.dpy-overlay .dpy-ref {
    padding: 3px 8px;
    border-radius: 6px;
    background: var(--dpy-field-bg);
    font-family: var(--dpy-mono);
    font-size: 12px;
    color: var(--dpy-mute-2);
}

.dpy-overlay .dpy-drawer-kicker {
    font-size: 12px;
    font-weight: 500;
    color: var(--dpy-mute-3);
}

.dpy-overlay .dpy-drawer-title {
    font-size: 21px;
    font-weight: 600;
    letter-spacing: -.01em;
    color: var(--dpy-ink);
}

.dpy-overlay .dpy-drawer-sub {
    font-size: 13px;
    color: var(--dpy-mute-2);
}

.dpy-overlay .dpy-drawer-status {
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: 10px;
    font-size: 13px;
    color: var(--dpy-mute-2);
}

.dpy-overlay .dpy-drawer-body {
    display: flex;
    flex-direction: column;
    gap: 22px;
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    padding: 20px 26px 28px;
}

.dpy-overlay .dpy-drawer-section {
    display: flex;
    flex-direction: column;
    gap: 10px;
}

.dpy-overlay .dpy-drawer-section-head {
    display: flex;
    align-items: baseline;
    justify-content: space-between;
    gap: 12px;
}

.dpy-overlay .dpy-drawer-section-head h3 {
    font-size: 12px;
    font-weight: 600;
    letter-spacing: .06em;
    text-transform: uppercase;
    color: var(--dpy-mute);
}

.dpy-overlay .dpy-drawer-total {
    font-size: 21px;
    font-weight: 600;
    font-variant-numeric: tabular-nums;
    color: var(--dpy-ink);
}

.dpy-overlay .dpy-posts {
    display: grid;
    grid-template-columns: 16px minmax(0, 1fr) auto;
    gap: 12px 6px;
    align-items: start;
    font-size: 13.5px;
}

.dpy-overlay .dpy-posts .dpy-key {
    margin-top: 6px;
}

.dpy-overlay .dpy-posts-what {
    font-weight: 500;
    color: var(--dpy-ink);
}

.dpy-overlay .dpy-posts-what .dpy-sub {
    font-weight: 400;
}

.dpy-overlay .dpy-lines-wrap {
    border: 1px solid var(--dpy-rule);
    border-radius: var(--dpy-r-md);
    overflow: hidden;
}

.dpy-overlay .dpy-lines {
    width: 100%;
    border-collapse: collapse;
    table-layout: fixed;
    font-size: 13px;
}

.dpy-overlay .dpy-lines th {
    padding: 8px 10px;
    font-size: 11px;
    font-weight: 500;
    text-align: left;
    color: var(--dpy-mute-3);
    background: var(--dpy-hover);
}

.dpy-overlay .dpy-lines td {
    padding: 8px 10px;
    border-top: 1px solid var(--dpy-rule);
    color: var(--dpy-ink-2);
    white-space: nowrap;
}

.dpy-overlay .dpy-lines th:nth-child(1) {
    width: 84px;
}

.dpy-overlay .dpy-lines th:nth-child(2) {
    width: 84px;
}

.dpy-overlay .dpy-lines th:nth-child(4) {
    width: 96px;
}

.dpy-overlay .dpy-lines th:nth-child(5) {
    width: 88px;
}

.dpy-overlay .dpy-lines .dpy-num {
    text-align: right;
}

.dpy-overlay .dpy-line-sale {
    overflow: hidden;
    text-overflow: ellipsis;
    color: var(--dpy-mute-2);
}

.dpy-overlay .dpy-recipients {
    display: flex;
    flex-direction: column;
    gap: 6px;
    margin: 0;
    padding: 0;
    list-style: none;
    font-size: 13px;
    color: var(--dpy-ink-2);
}

.dpy-overlay .dpy-recipients li {
    display: flex;
    align-items: center;
    gap: 10px;
}

.dpy-overlay .dpy-link {
    padding: 0;
    border: 0;
    background: none;
    font: inherit;
    color: var(--dpy-accent-text);
    text-decoration: underline;
    cursor: pointer;
}

.dpy-overlay .dpy-problem {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 6px;
    padding: 12px 14px;
    border-radius: var(--dpy-r-md);
    border: 1px solid rgba(var(--dpy-tone-rgb), .38);
    background: rgba(var(--dpy-tone-rgb), .08);
    font-size: 13px;
    color: var(--dpy-mute);
    text-wrap: pretty;
    overflow-wrap: anywhere;
}

.dpy-overlay .dpy-problem strong {
    font-weight: 600;
    color: var(--dpy-tone);
}

.dpy-overlay .dpy-problem .dpy-btn {
    margin-top: 4px;
}

.dpy-overlay .dpy-drawer-foot {
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 14px 26px;
    border-top: 1px solid var(--dpy-rule);
}

.dpy-overlay .dpy-drawer-foot .dpy-form-hint {
    flex: 1;
}

/* ── The account editor ────────────────────────────────────────────────── */

.dpy-overlay .dpy-form-label {
    font-size: 10.5px;
    letter-spacing: .1em;
    text-transform: uppercase;
    color: var(--dpy-mute-3);
}

.dpy-overlay .dpy-form-field > label {
    display: flex;
    align-items: center;
}

/* The "same as cash" box sits in the field beside its label, and must not
   take the field label's small capitals. */
.dpy-overlay .dpy-form-field > label.dpy-check {
    font-size: 13px;
    letter-spacing: 0;
    text-transform: none;
    color: var(--dpy-ink);
    min-height: 32px;
}

.dpy-overlay .dpy-run-pick {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: 8px;
}

/* MudBlazor's global `button` centres its contents both ways; a card reads from the left. */
.dpy-overlay .dpy-run-card {
    display: flex;
    flex-direction: column;
    align-items: stretch;
    justify-content: flex-start;
    gap: 2px;
    padding: 11px 13px;
    border: 1px solid var(--dpy-field-edge);
    border-radius: var(--dpy-r-md);
    background: transparent;
    font: inherit;
    color: var(--dpy-ink);
    text-align: left;
    cursor: pointer;
}

.dpy-overlay .dpy-run-card:hover:not(.is-on) {
    background: var(--dpy-hover);
}

.dpy-overlay .dpy-run-card.is-on {
    border-color: var(--dpy-accent);
    background: rgba(var(--dpy-accent-rgb), .12);
}

.dpy-overlay .dpy-run-card-title {
    font-weight: 600;
}

.dpy-overlay .dpy-run-card-hint {
    font-size: 12px;
    color: var(--dpy-mute-2);
}

.dpy-overlay .dpy-emails {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
    min-height: 42px;
    padding: 5px 6px;
    border: 1px solid var(--dpy-field-edge);
    border-radius: var(--dpy-r-md);
    background: var(--dpy-field-bg);
}

.dpy-overlay .dpy-emails:focus-within {
    border-color: var(--dpy-field-edge-hi);
}

.dpy-overlay .dpy-email-chip {
    display: inline-flex;
    align-items: center;
    gap: 2px;
    padding: 3px 3px 3px 9px;
    border-radius: 6px;
    font-size: 13px;
    color: var(--dpy-accent-text);
    background: rgba(var(--dpy-accent-rgb), .14);
}

.dpy-overlay .dpy-email-chip button {
    display: grid;
    place-items: center;
    width: 22px;
    height: 22px;
    padding: 0;
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: inherit;
    cursor: pointer;
}

.dpy-overlay .dpy-email-chip button:hover {
    background: rgba(var(--dpy-accent-rgb), .2);
}

/* The box around it is the field, so the input itself is bare. Written at this
   specificity to beat app.css's dark `.dark-theme input` fill. */
.dpy-overlay .dpy-emails .dpy-email-input {
    flex: 1;
    min-width: 160px;
    height: 30px;
    padding: 0 6px;
    border: 0;
    outline: none;
    background: transparent;
    font: inherit;
    font-size: 13.5px;
    color: var(--dpy-ink);
}

.dpy-overlay .dpy-check-card {
    align-items: flex-start;
    padding: 13px 14px;
    border: 1px solid var(--dpy-rule);
    border-radius: var(--dpy-r-md);
}

/* app.css strips `.dark-theme input` to appearance:none, which leaves a native
   checkbox 0px wide in dark: it vanishes. Written at a higher specificity to
   put the platform box back in both themes. */
.dpy-overlay .dpy-check input[type=checkbox] {
    flex: none;
    width: 16px;
    height: 16px;
    margin: 0;
    -webkit-appearance: auto;
    appearance: auto;
    accent-color: var(--dpy-box);
}

.dpy-overlay .dpy-check-card input[type=checkbox] {
    margin-top: 3px;
}

@keyframes dpy-slide {
    from {
        transform: translateX(24px);
        opacity: 0;
    }
}

@media (prefers-reduced-motion: reduce) {
    .dpy-overlay .dpy-drawer,
    .dpy .dpy-day-caret {
        animation: none;
        transition: none;
    }
}

@media (max-width: 1100px) {
    .dpy .dpy-kpis {
        grid-template-columns: repeat(2, minmax(0, 1fr));
    }

    .dpy .dpy-kpi-lead {
        grid-column: 1 / -1;
    }
}

@media (max-width: 800px) {
    .dpy .dpy-runs {
        grid-template-columns: minmax(0, 1fr);
    }

    .dpy .dpy-run + .dpy-run {
        border-left: 0;
        border-top: 1px solid var(--dpy-rule);
    }

    .dpy .dpy-paused,
    .dpy .dpy-held {
        flex-wrap: wrap;
    }

    .dpy .dpy-attn-grid {
        grid-template-columns: minmax(0, 1fr);
    }

    .dpy-overlay .dpy-drawer-head,
    .dpy-overlay .dpy-drawer-body,
    .dpy-overlay .dpy-drawer-foot {
        padding-inline: 18px;
    }
}

/* ── Phone ───────────────────────────────────────────────────────────────
   The shared pieces are in nocturne-mobile.css (nmb-, nfs-) and the shell's
   come with shops.css above; this is what only this page has.
   ────────────────────────────────────────────────────────────────────────── */
@media (max-width: 699.98px) {

    .dpy.nmb-page .dpy-refresh {
        width: 44px;
        padding: 0;
    }

    /* The three runs, one to a line: what it is, then when. */
    .dpy.nmb-page .dpy-run {
        display: grid;
        grid-template-columns: minmax(0, 1fr) auto;
        gap: 2px 12px;
        padding: 10px 14px;
    }

    .dpy.nmb-page .dpy-run-label {
        align-self: center;
        font-size: 14px;
    }

    .dpy.nmb-page .dpy-run-value {
        justify-self: end;
    }

    .dpy.nmb-page .dpy-run-meta {
        grid-column: 1 / -1;
        font-size: 13px;
    }

    .dpy.nmb-page .dpy-run-meta .dpy-link-btn {
        min-height: 32px;
        font-size: 13px;
    }

    .dpy.nmb-page .dpy-land-chip {
        font-size: 12px;
    }

    .dpy.nmb-page .dpy-tab {
        flex: 1;
        justify-content: center;
        height: 46px;
        font-size: 15px;
    }

    .dpy.nmb-page .dpy-paused,
    .dpy.nmb-page .dpy-held {
        gap: 10px;
        padding: 12px 14px;
    }

    .dpy.nmb-page .dpy-paused-link {
        min-height: 44px;
    }

    .dpy.nmb-page .dpy-section-head h3 {
        font-size: 16px;
    }

    .dpy.nmb-page :is(.dpy-section-head span, .dpy-attn-meta, .dpy-attn-more, .dpy-kpi-label,
        .dpy-kpi-meta, .dpy-land-name, .dpy-land-kind, .dpy-land-note, .dpy-sub) {
        font-size: 13px;
    }

    .dpy.nmb-page .dpy-attn-grid {
        gap: 8px;
    }

    .dpy.nmb-page .dpy-attn-card {
        flex-wrap: wrap;
        padding: 12px 14px;
    }

    .dpy.nmb-page .dpy-attn-text {
        flex-basis: 200px;
    }

    .dpy.nmb-page .dpy-attn-card .dpy-btn {
        flex: 1 1 100%;
    }

    .dpy.nmb-page .dpy-filter-field {
        font-size: 13px;
        letter-spacing: 0;
        text-transform: none;
    }

    .dpy.nmb-page .nfs-body .dpy-filter-field :is(.ndf, .nsel) {
        min-width: 0;
    }

    .dpy.nmb-page > .dpy-result {
        padding: 0;
    }

    .dpy.nmb-page .dpy-kpis {
        gap: 8px;
    }

    .dpy.nmb-page .dpy-kpi {
        gap: 2px;
        padding: 10px 14px;
    }

    .dpy.nmb-page .dpy-kpi-value {
        font-size: 18px;
    }

    .dpy.nmb-page .dpy-kpi-lead .dpy-kpi-value {
        font-size: 24px;
    }

    /* The ledger: a day, the run inside it, then each payment as an entry. */
    .dpy .dpy-ledger.nmb-list {
        min-width: 0;
    }

    .dpy .dpy-ledger.nmb-list > colgroup {
        display: none;
    }

    .dpy table.dpy-ledger.nmb-list > tbody + tbody {
        border-top: 1px solid var(--dpy-divider);
    }

    .dpy table.dpy-table.nmb-list.nmb-list.nmb-list > tbody > tr > td {
        white-space: normal;
        max-width: none;
    }

    .dpy table.dpy-table.nmb-list.nmb-list.nmb-list > tbody > tr > .nmb-figure {
        white-space: nowrap;
    }

    .dpy table.dpy-ledger.nmb-list.nmb-list > tbody > tr.dpy-day-row {
        grid-template-areas:
            "title figure"
            "state state";
        gap: 0 12px;
    }

    /* The desktop's columns step in under the day's caret; an entry starts at the edge. */
    .dpy table.dpy-ledger.nmb-list.nmb-list > tbody > tr > td,
    .dpy table.dpy-ledger.nmb-list.nmb-list > tbody > tr > td:first-child {
        padding: 0;
    }

    .dpy .dpy-ledger.nmb-list .dpy-chip-warn {
        margin-left: 0;
    }

    /* A dash under no heading says nothing. */
    .dpy .dpy-ledger.nmb-list .nmb-note .dpy-faint {
        display: none;
    }

    .dpy .dpy-ledger .dpy-day-row .dpy-day {
        min-height: 44px;
        justify-content: flex-start;
        margin: -10px 0;
        padding: 0;
        gap: 6px;
    }

    .dpy .dpy-ledger .dpy-day-row .nmb-state {
        padding-left: 22px;
    }

    .dpy .dpy-ledger .dpy-day-row .dpy-day-posted {
        font-size: 13px;
    }

    .dpy table.dpy-ledger.nmb-list.nmb-list > tbody > tr.dpy-run-row {
        grid-template-areas:
            "title figure"
            "ref ref";
        padding: 8px 14px;
        background: var(--dpy-hover);
    }

    .dpy table.dpy-ledger.nmb-list > tbody > tr.dpy-run-row > td {
        background: none;
    }

    .dpy table.dpy-ledger.nmb-list.nmb-list.nmb-list > tbody > tr.dpy-run-row > :is(.nmb-title, .nmb-figure) {
        font-size: 13px;
    }

    .dpy .dpy-ledger .dpy-pay-row .nmb-title .dpy-pay-open {
        font-weight: 600;
    }

    .dpy .dpy-ledger .dpy-pay-row .nmb-title .dpy-sub {
        font-weight: 400;
    }

    .dpy table.dpy-table.nmb-list > tbody > tr.is-selected {
        background: rgba(var(--dpy-accent-rgb), .12);
    }

    .dpy table.dpy-table.nmb-list > tbody > tr.is-selected > td {
        background: none;
    }

    /* The partners' accounts: the switch stays on the row, over the row's own target. */
    .dpy table.dpy-accounts.nmb-list > tbody > tr.dpy-run-row {
        padding: 10px 14px;
        background: var(--dpy-hover);
    }

    .dpy table.dpy-accounts.nmb-list > tbody > tr.dpy-run-row > td {
        padding: 0;
        background: none;
        font-size: 13px;
    }

    .dpy .dpy-accounts .nmb-title .dpy-sub {
        font-weight: 400;
    }

    .dpy .dpy-accounts .dpy-acct-pays {
        z-index: 1;
    }

    .dpy .dpy-accounts .dpy-switch {
        min-height: 44px;
        margin: -8px 0;
        font-size: 14px;
    }

    .dpy .dpy-accounts .dpy-switch-track {
        width: 44px;
        height: 24px;
        border-radius: 12px;
    }

    .dpy .dpy-accounts .dpy-switch-track::after {
        width: 18px;
        height: 18px;
    }

    .dpy .dpy-accounts .dpy-switch input:checked + .dpy-switch-track::after {
        transform: translateX(20px);
    }

    /* Asking first: the question and its two buttons take the row's whole width. */
    .dpy table.dpy-accounts.nmb-figures.nmb-list > tbody > tr:has(.dpy-switch-confirm) > .dpy-acct-pays.dpy-acct-pays {
        grid-area: 2 / 1 / auto / -1;
        text-align: left;
        white-space: normal;
        font-weight: 400;
    }

    .dpy table.dpy-accounts.nmb-figures.nmb-list > tbody > tr:has(.dpy-switch-confirm) > .nmb-title.nmb-title {
        grid-column: 1 / -1;
    }

    .dpy .dpy-switch-confirm {
        max-width: none;
        gap: 10px;
        font-size: 14px;
    }

    .dpy .dpy-switch-confirm-actions {
        width: 100%;
        gap: 8px;
    }

    .dpy .dpy-switch-confirm .dpy-btn {
        flex: 1;
        font-size: 15px;
    }

    .dpy table.dpy-accounts.nmb-list.nmb-list.nmb-list > tbody > tr > .dpy-acct-mail.dpy-acct-mail {
        grid-column: 1 / -1;
        min-width: 0;
        overflow-wrap: anywhere;
    }

    /* ── The drawers ── */

    .dpy-overlay.nmb-overlay .dpy-drawer-head {
        gap: 6px;
        padding: 4px 16px 14px;
    }

    .dpy-overlay.nmb-overlay .dpy-drawer-top {
        margin-right: -12px;
    }

    .dpy-overlay.nmb-overlay h2.dpy-drawer-title {
        font-size: 20px !important;
        line-height: 1.3;
    }

    .dpy-overlay.nmb-overlay .dpy-drawer-body {
        padding: 16px 16px calc(24px + env(safe-area-inset-bottom));
        overscroll-behavior: contain;
    }

    .dpy-overlay.nmb-overlay .dpy-drawer-section-head h3 {
        font-size: 14px;
        letter-spacing: 0;
        text-transform: none;
    }

    .dpy-overlay.nmb-overlay :is(.dpy-sub, .dpy-ref, .dpy-chip, .dpy-problem) {
        font-size: 13px;
    }

    .dpy-overlay.nmb-overlay .dpy-posts {
        font-size: 15px;
    }

    .dpy-overlay.nmb-overlay .dpy-link {
        min-height: 40px;
    }

    .dpy-overlay.nmb-overlay .dpy-lines .nmb-state {
        overflow-wrap: anywhere;
        white-space: normal;
    }

    .dpy-overlay.nmb-overlay .dpy-form-grid {
        gap: 16px;
    }

    .dpy-overlay.nmb-overlay .dpy-form-label {
        font-size: 13px;
        letter-spacing: 0;
        text-transform: none;
    }

    .dpy-overlay.nmb-overlay .dpy-form-field > label.dpy-check {
        min-height: 44px;
        font-size: 15px;
        text-transform: none;
        color: var(--dpy-ink);
    }

    .dpy-overlay.nmb-overlay .dpy-check {
        display: flex;
        align-items: center;
        gap: 10px;
    }

    .dpy-overlay.nmb-overlay .dpy-check-card {
        align-items: flex-start;
    }

    .dpy-overlay.nmb-overlay .dpy-check input[type=checkbox] {
        width: 22px;
        height: 22px;
    }

    .dpy-overlay.nmb-overlay .dpy-run-pick {
        grid-template-columns: minmax(0, 1fr);
    }

    .dpy-overlay.nmb-overlay .dpy-run-card-hint {
        font-size: 13px;
    }

    .dpy-overlay.nmb-overlay .dpy-email-chip {
        max-width: 100%;
        font-size: 14px;
        overflow-wrap: anywhere;
    }

    .dpy-overlay.nmb-overlay .dpy-email-chip button {
        width: 40px;
        height: 40px;
        margin: -4px 0;
    }

    .dpy-overlay.nmb-overlay .dpy-emails .dpy-email-input {
        height: 40px;
        min-height: 40px;
        font-size: 16px;
    }
}
"""


def main() -> None:
    text = SRC.read_text(encoding="utf-8")

    # Drop the source's prose; its header describes /shops, not this page.
    text = re.sub(r"/\*.*?\*/\s*", "", text, flags=re.S)

    # Class names, custom properties and keyframe names: `.shop`, `.shop-x`,
    # `--shop-x`, `shop-fade`. A word boundary on both sides so nothing that
    # merely contains the letters is touched.
    renamed = re.sub(r"(?<![A-Za-z0-9_])shop(?=[-\s{,:.)\[>+~]|$)", "dpy", text)

    sheet = HEADER + renamed.strip() + "\n" + FOOTER
    DST.write_text(sheet, encoding="utf-8", newline="\n")

    left = re.findall(r"[.-]shop\b|--shop-", renamed)
    if left:
        raise SystemExit(f"unrenamed: {sorted(set(left))}")

    body = re.sub(r"/\*.*?\*/", "", sheet, flags=re.S)
    have = set(re.findall(r"(--[a-z0-9-]+)\s*:", body))
    want = set(re.findall(r"var\((--dpy-[a-z0-9-]+)", body))
    dangling = sorted(want - have)
    if dangling:
        raise SystemExit(f"dangling tokens: {dangling}")

    print(f"wrote {DST} ({len(sheet.splitlines())} lines)")


if __name__ == "__main__":
    main()
