# Text fonts and icon fonts — vendored

Served from here rather than from Google Fonts and jsDelivr. A stylesheet on another host holds back
the first paint, and Blazor's own script with it, until that host answers. With the internet link down
that was 21 seconds of blank page on every browser without a saved copy, although the site itself was
reachable. The Content-Security-Policy in `SecurityMiddleware` no longer allows any other host for
styles or fonts, so a CDN link added to a page is blocked.

| Folder | What | Source | Licence |
|---|---|---|---|
| `lib/fonts` | DM Sans v17, Inter v21, Roboto v51, Space Grotesk v22 | Google Fonts, the `latin` and `latin-ext` files | OFL 1.1, `OFL-*.txt` |
| `lib/bootstrap-icons` | Bootstrap Icons 1.11.1 | npm `bootstrap-icons@1.11.1` | MIT, `LICENSE` |
| `lib/phosphor` | Phosphor 2.1.1, regular and fill | npm `@phosphor-icons/web@2.1.1` | MIT, `LICENSE` |

The only change to the icon stylesheets is that each `@font-face` names the woff2 file alone; the
older formats are not shipped. `fonts.css` is Google's own stylesheet with the addresses changed.

**Replacing a font needs a new address.** `FontCacheMiddleware` tells browsers to keep these files for
a year without asking again. The text fonts carry their version in the file name, and the icon fonts in
the query string of their stylesheet's `url()`. Change that when the file changes, or people keep the
old one.

`MobileOrderDocumentBuilder.DocumentStyles` names the Inter files too, for the printed documents.
